using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// An in-memory inverted index over one item type (all movies, or all series), and the
/// similarity scoring that runs on it. Immutable once built, so it can be shared across requests.
/// </summary>
public sealed class FeatureIndex
{
    private static readonly Dimension[] _dimensions = Enum.GetValues<Dimension>();

    private static readonly Dimension[] _peopleDimensions =
    [
        Dimension.Director, Dimension.Writer, Dimension.Creator, Dimension.Producer,
        Dimension.Composer, Dimension.Actor, Dimension.OtherCrew
    ];

    private readonly ItemFeatures[] _items;
    private readonly Dictionary<Guid, int> _byId;
    private readonly Dictionary<string, int> _byKey;
    private readonly Dictionary<string, List<Posting>>[] _postings;
    private readonly Dictionary<string, List<int>> _people;
    private readonly Credit[][] _credits;
    private readonly Dictionary<string, List<int>> _byExternalId;
    private readonly int[] _title;
    private readonly List<int>[] _titleCopies;
    private readonly CharacterIndex _characters;
    private readonly double[]?[] _norms;

    // The importance of every indexed tag that isn't 1, for the last "Tag importance" list seen.
    private TagScaleCache? _tagScales;

    private FeatureIndex(
        ItemFeatures[] items,
        Dictionary<Guid, int> byId,
        Dictionary<string, int> byKey,
        Dictionary<string, List<Posting>>[] postings,
        Dictionary<string, List<int>> people,
        Credit[][] credits,
        Dictionary<string, List<int>> byExternalId,
        int[] title,
        List<int>[] titleCopies,
        CharacterIndex characters)
    {
        _items = items;
        _byId = byId;
        _byKey = byKey;
        _postings = postings;
        _people = people;
        _credits = credits;
        _byExternalId = byExternalId;
        _title = title;
        _titleCopies = titleCopies;
        _characters = characters;

        // Each title's squared length in every set-scored dimension: the sum of its values'
        // squared weights. It's the candidate's side of the cosine in ScoreSet.
        _norms = new double[]?[postings.Length];
        foreach (var dimension in _dimensions.Where(IsSet))
        {
            var norms = new double[items.Length];
            foreach (var list in postings[(int)dimension].Values)
            {
                var w = Weight(list.Count);
                foreach (var posting in list)
                {
                    norms[posting.Item] += w * w;
                }
            }

            _norms[(int)dimension] = norms;
        }
    }

    /// <summary>Gets every indexed item.</summary>
    public IReadOnlyList<ItemFeatures> Items => _items;

    /// <summary>Finds an indexed item.</summary>
    /// <param name="id">The item's id.</param>
    /// <returns>The item, or null when it isn't indexed.</returns>
    public ItemFeatures? Find(Guid id) => _byId.TryGetValue(id, out var i) ? _items[i] : null;

    /// <summary>Gets the ids of every item with an external id, such as "imdb:tt0133093".</summary>
    /// <param name="externalId">The provider and id, separated by a colon. Case doesn't matter.</param>
    /// <returns>The matching items' ids, or none.</returns>
    public IReadOnlyList<Guid> FindByExternalId(string externalId)
        => _byExternalId.TryGetValue(externalId.Trim().ToLowerInvariant(), out var matches)
            ? [.. matches.Select(i => _items[i].Id)]
            : [];

    /// <summary>
    /// The id that stands for an item's title. When copies count as one title, every copy gives
    /// the same id. An item outside the index stands for itself.
    /// </summary>
    /// <param name="id">The item's id.</param>
    /// <param name="mergeDuplicates">Whether copies count as one title.</param>
    /// <returns>The id to compare titles by.</returns>
    public Guid TitleId(Guid id, bool mergeDuplicates)
        => mergeDuplicates && _byId.TryGetValue(id, out var i) ? _items[_title[i]].Id : id;

    /// <summary>Gets an index with no items.</summary>
    public static FeatureIndex Empty { get; } = Build([]);

    /// <summary>Gets the number of distinct titles indexed.</summary>
    public int Count => _items.Length;

    /// <summary>
    /// Builds an index. Versions of one title (same presentation key) collapse to a single entry,
    /// preferring the primary version.
    /// </summary>
    /// <param name="items">The items.</param>
    /// <returns>The index.</returns>
    public static FeatureIndex Build(IEnumerable<ItemFeatures> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var chosen = new List<ItemFeatures>();
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = KeyOf(item);
            if (byKey.TryGetValue(key, out var at))
            {
                if (chosen[at].IsAlternateVersion && !item.IsAlternateVersion)
                {
                    chosen[at] = item;
                }

                continue;
            }

            byKey[key] = chosen.Count;
            chosen.Add(item);
        }

        var postings = new Dictionary<string, List<Posting>>[_dimensions.Length];
        for (var d = 0; d < postings.Length; d++)
        {
            postings[d] = new Dictionary<string, List<Posting>>(StringComparer.Ordinal);
        }

        var byId = new Dictionary<Guid, int>(chosen.Count);
        var people = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var peopleKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var credits = new Credit[chosen.Count][];
        var byExternalId = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < chosen.Count; i++)
        {
            byId[chosen[i].Id] = i;
            foreach (var dimension in _dimensions)
            {
                foreach (var (rank, key, _) in Normalize(chosen[i].Get(dimension)))
                {

                    var map = postings[(int)dimension];
                    if (!map.TryGetValue(key, out var list))
                    {
                        list = [];
                        map[key] = list;
                    }

                    list.Add(new Posting(i, rank));
                }
            }

            foreach (var externalId in ExternalIdsOf(chosen[i]))
            {
                if (!byExternalId.TryGetValue(externalId, out var copies))
                {
                    copies = [];
                    byExternalId[externalId] = copies;
                }

                copies.Add(i);
            }

            // Every credit, whatever the role, for the shared-people bonus. Each credit points at
            // the one copy of the person's name held as the key, rather than keeping its own.
            credits[i] = [.. CreditsOf(chosen[i]).Select(c => c with { Key = Canonical(peopleKeys, c.Key) })];
            foreach (var key in credits[i].Select(c => c.Key).Distinct(StringComparer.Ordinal))
            {
                if (!people.TryGetValue(key, out var titles))
                {
                    titles = [];
                    people[key] = titles;
                }

                titles.Add(i);
            }
        }

                // Group duplicates into titles: items sharing any external id are copies of one title,
        // and so are chains of them (A and B share an IMDb id, B and C a TMDb id).
        var parent = Enumerable.Range(0, chosen.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        foreach (var copies in byExternalId.Values)
        {
            for (var c = 1; c < copies.Count; c++)
            {
                parent[Find(copies[c])] = Find(copies[0]);
            }
        }

        var title = new int[chosen.Count];
        var titleCopies = new List<int>[chosen.Count];
        for (var i = 0; i < chosen.Count; i++)
        {
            title[i] = Find(i);
            (titleCopies[title[i]] ??= []).Add(i);
        }

        var characters = CharacterIndex.Build(chosen.Select(c => c.Characters).ToList());

        return new FeatureIndex([.. chosen], byId, byKey, postings, people, credits, byExternalId, title, titleCopies, characters);
    }

    /// <summary>
    /// Scores every indexed title against <paramref name="source"/> and returns the best ones.
    /// </summary>
    /// <param name="source">The title being viewed. It doesn't need to be in the index.</param>
    /// <param name="request">Filters, the watched set and the limit.</param>
    /// <param name="weights">The scoring parameters.</param>
    /// <returns>The highest-scoring titles, best first.</returns>
    public IReadOnlyList<ScoredItem> Score(ItemFeatures source, ScoreRequest request, SimilarityWeights weights)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(weights);

        if (_items.Length == 0 || request.Limit <= 0)
        {
            return [];
        }

        // The source never counts as similar to itself: not the item, not another version of it,
        // and not a duplicate (another item with the same IMDb, TMDb or TVDb id).
        var merge = weights.MergeDuplicates;
        var self = new HashSet<int>();
        if (merge)
        {
            foreach (var externalId in ExternalIdsOf(source))
            {
                if (_byExternalId.TryGetValue(externalId, out var matches))
                {
                    foreach (var match in matches)
                    {
                        self.UnionWith(CopiesOf(match));
                    }
                }
            }
        }

        if (_byId.TryGetValue(source.Id, out var si))
        {
            self.UnionWith(Copies(si, merge));
        }

        if (_byKey.TryGetValue(KeyOf(source), out var ki))
        {
            self.UnionWith(Copies(ki, merge));
        }

        // Titles another provider has already shown, including their duplicates.
        var excluded = new HashSet<int>();
        foreach (var id in request.Exclude ?? (IEnumerable<Guid>)Array.Empty<Guid>())
        {
            if (_byId.TryGetValue(id, out var ei))
            {
                excluded.UnionWith(Copies(ei, merge));
            }
        }
        var acc = new Accumulator(_items.Length, request.Explain);
        if (request.Explain && request.ExplainOnly is { } explainOnly)
        {
            acc.ExplainOnly(explainOnly.Where(_byId.ContainsKey).Select(id => _byId[id]));
        }


        // Hand-made sets, resolved through external ids. Members earn the set bonus and show
        // whatever they score.
        var setGroups = new Dictionary<int, List<string>>();
        foreach (var (externalId, group) in request.SetMembers ?? [])
        {
            if (!_byExternalId.TryGetValue(externalId.Trim().ToLowerInvariant(), out var matches))
            {
                continue; // not in this library
            }

            foreach (var match in matches)
            {
                foreach (var i in Copies(match, merge))
                {
                    if (self.Contains(i))
                    {
                        continue;
                    }

                    if (!setGroups.TryGetValue(i, out var groups))
                    {
                        groups = [];
                        setGroups[i] = groups;
                    }

                    if (!groups.Contains(group))
                    {
                        groups.Add(group);
                    }

                    acc.Touch(i);
                }
            }
        }

        var halfAt = weights.ActorHalfPointBilling;

        // For the shared-people bonus: how many people (in any role) each title shares with the source.
        Dictionary<string, double>? sourcePeople = null;
        var sourcePeopleTotal = 0.0;
        int[]? sharedPeople = null;
        if (weights.SharedPeople > 0)
        {
            sourcePeople = Importance(CreditsOf(source), weights);
            sourcePeopleTotal = sourcePeople.Values.Sum();
            sharedPeople = new int[_items.Length];
            foreach (var person in sourcePeople.Keys)
            {
                if (!_people.TryGetValue(person, out var items))
                {
                    continue;
                }

                foreach (var i in items)
                {
                    if (!self.Contains(i) && ++sharedPeople[i] == SimilarityWeights.MinSharedPeople)
                    {
                        acc.Touch(i);
                    }
                }
            }
        }

        // Characters, by BM25 over their names.
        var characterShares = weights.Characters > 0
            ? _characters.Score(source.Characters, halfAt, self)
            : [];
        foreach (var document in characterShares.Keys)
        {
            acc.Touch(document);
        }

        // Plot and tag neighbours from Meilisearch.
        var plotShares = Neighbours(weights.Plot, request.Plot, self, acc);
        var tagShares = Neighbours(weights.SimilarTags, request.SimilarTags, self, acc);

        // Shared values. Genres, tags, studios, your collections, language and country compare
        // the two titles' whole lists; the TMDb collection and people earn points per shared value.
        foreach (var dimension in _dimensions)
        {
            var perMatch = weights.For(dimension);
            if (perMatch <= 0)
            {
                continue;
            }

            if (IsSet(dimension))
            {
                ScoreSet(dimension, perMatch, source, weights, self, acc);
                continue;
            }

            foreach (var (rank, key, display) in Normalize(source.Get(dimension)))
            {
                var sourceBilling = dimension == Dimension.Actor ? Billing(rank, halfAt) : 1;
                if (!_postings[(int)dimension].TryGetValue(key, out var list))
                {
                    continue;
                }

                foreach (var posting in list)
                {
                    if (self.Contains(posting.Item))
                    {
                        continue;
                    }

                    // Actors: billing counts in both titles, so two leads score most.
                    var factor = dimension == Dimension.Actor
                        ? sourceBilling * Billing(posting.Rank, halfAt)
                        : sourceBilling;

                    acc.Add(
                        posting.Item,
                        perMatch * factor,
                        acc.Explains(posting.Item) ? Describe(dimension, display, rank, posting.Rank) : null,
                        KindOf(dimension),
                        dimension == Dimension.Collection ? null : display);
                }
            }
        }

        // Year, rating and the watched penalty only adjust titles that share something;
        // being from the same year alone doesn't make two films similar.
        var results = new List<(ScoredItem Item, int Index)>();
        foreach (var i in acc.Touched)
        {
            var item = _items[i];
            if (excluded.Contains(i)
                || request.Exclude?.Contains(item.Id) == true
                || (request.IsAllowed is not null && !request.IsAllowed(item.Id)))
            {
                continue;
            }

            var score = acc.Scores[i];
            var reasons = acc.ReasonsFor(i);

            if (characterShares.TryGetValue(i, out var characterShare))
            {
                var points = weights.Characters * characterShare;
                score += points;
                if (reasons is not null)
                {
                    var names = _characters.Shared(source.Characters, i);
                    var listed = string.Join(", ", names.Take(3)) + (names.Count > 3 ? string.Create(CultureInfo.InvariantCulture, $" +{names.Count - 3} more") : string.Empty);
                    reasons.Add(new ScoreReason(
                        string.Create(CultureInfo.InvariantCulture, $"Characters: {listed} ({characterShare * 100:F0}% of the character set)"),
                        points,
                        ReasonKind.Characters,
                        listed));
                }
            }

            if (plotShares.TryGetValue(i, out var plotShare))
            {
                var points = weights.Plot * plotShare;
                score += points;
                reasons?.Add(new ScoreReason(
                    string.Create(CultureInfo.InvariantCulture, $"Meilisearch plot similarity ({plotShare * 100:F0}% of the way to identical)"),
                    points,
                    ReasonKind.Plot));
            }

            if (tagShares.TryGetValue(i, out var tagShare))
            {
                var points = weights.SimilarTags * tagShare;
                score += points;
                reasons?.Add(new ScoreReason(
                    string.Create(CultureInfo.InvariantCulture, $"Meilisearch tag similarity ({tagShare * 100:F0}% of the way to identical)"),
                    points,
                    ReasonKind.SimilarTags));
            }

            if (sharedPeople is not null && sharedPeople[i] >= SimilarityWeights.MinSharedPeople)
            {
                var points = SharedPeoplePoints(sourcePeople!, sourcePeopleTotal, _credits[i], weights, out var count, out var overlap);
                if (points > 0)
                {
                    score += points;
                    reasons?.Add(new ScoreReason(
                        string.Create(CultureInfo.InvariantCulture, $"Shared people: {count}, {overlap * 100:F0}% of the smaller credit list by importance"),
                        points,
                        ReasonKind.SharedPeople,
                        string.Create(CultureInfo.InvariantCulture, $"{count} people")));
                }
            }

            if (weights.Year > 0 && source.Year is int sourceYear && item.Year is int year)
            {
                var gap = Math.Abs(sourceYear - year);
                var points = weights.Year * (1 - ((double)gap / weights.YearRange));
                if (points > 0)
                {
                    score += points;
                    reasons?.Add(new ScoreReason(
                        gap == 0
                            ? string.Create(CultureInfo.InvariantCulture, $"Year released: same ({year})")
                            : string.Create(CultureInfo.InvariantCulture, $"Year released: {year} ({gap} {(gap == 1 ? "year" : "years")} apart)"),
                        points,
                        ReasonKind.Year));
                }
            }

            if (weights.Rating > 0 && source.Rating is int sourceRating && item.Rating is int rating)
            {
                // Ratings for young children (G is 0, TV-Y7 is 7) are raised to a floor, so the
                // gap between an all-ages title and a 7+ title isn't exaggerated.
                var gap = Math.Abs(Math.Max(sourceRating, weights.RatingFloor) - Math.Max(rating, weights.RatingFloor));
                var points = weights.Rating * (1 - ((double)gap / weights.RatingRange));
                if (points > 0)
                {
                    score += points;
                    reasons?.Add(new ScoreReason(
                        gap == 0 ? "Parental rating: same" : string.Create(CultureInfo.InvariantCulture, $"Parental rating: {gap} {(gap == 1 ? "year" : "years")} apart"),
                        points,
                        ReasonKind.Rating));
                }
            }

            // Titles a set relates get a flat bonus, once however many sets relate them. It comes
            // before the watched penalty, so a watched set member loses its share like anything else.
            setGroups.TryGetValue(i, out var inSets);
            if (inSets is not null && weights.SetBonus > 0)
            {
                score += weights.SetBonus;
                reasons?.Add(new ScoreReason("Manual match: " + string.Join(", ", inSets), weights.SetBonus, ReasonKind.Set));
            }

            // Watching any copy of a title counts as watching it.
            var watched = request.Played is { } played && Copies(i, merge).Any(c => played.Contains(_items[c].Id));
            if (watched && weights.WatchedPenalty > 0)
            {
                var lost = score * weights.WatchedPenalty;
                score -= lost;
                reasons?.Add(new ScoreReason("Already watched", -lost, ReasonKind.Watched));
            }

            // Set members always show; everything else has to earn its place.
            if (inSets is null && (score <= 0 || score < weights.MinimumScore))
            {
                continue;
            }

            if (inSets is not null && reasons is not null && weights.SetBonus <= 0)
            {
                reasons.Add(new ScoreReason("Manual match: " + string.Join(", ", inSets), 0, ReasonKind.Set));
            }

            // The set line leads, as it explains why the title is listed at all. The watched
            // penalty, which cuts the whole sum, comes last. Each group is alphabetical, so every breakdown reads in
            // the same order and a line is easy to find.
            var ordered = reasons?
                .OrderBy(r => r.Kind == ReasonKind.Set ? 0 : r.Kind == ReasonKind.Watched ? 2 : 1)
                .ThenBy(r => r.Reason, StringComparer.OrdinalIgnoreCase)
                .ToList();
            results.Add((new ScoredItem(item.Id, item.Name, score, watched, ordered, inSets), i));
        }

        // Best first. One copy per title: the first (highest-scoring, accessible) copy wins.
        var shown = new List<ScoredItem>();
        var shownTitles = new HashSet<int>();
        var ranked = results
            .OrderByDescending(r => r.Item.Score)
            .ThenBy(r => r.Index)
            .ToList();

        // With a collection limit, the other titles of the source's TMDb collection keep the
        // places they earned, up to the limit, but those places go to the next title by release
        // date, then the first, then the previous. Set members are left alone.
        var next = weights.CollectionLimit is not null ? NextInCollection(source, ranked) : null;
        var collectionTitles = new HashSet<int>();
        var collectionShown = 0;
        var sourceCollections = Normalize(source.Get(Dimension.Collection)).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var otherShown = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (scored, i) in ranked)
        {
            if (shown.Count >= request.Limit)
            {
                break;
            }

            if (next is not null && next.Members.Contains(i))
            {
                // Copies of one title take one place between them.
                if (!collectionTitles.Add(merge ? _title[i] : i) || collectionShown >= weights.CollectionLimit)
                {
                    continue;
                }

                while (next.Order.TryDequeue(out var candidate))
                {
                    if (shownTitles.Add(merge ? _title[candidate.Index] : candidate.Index))
                    {
                        shown.Add(WithCollectionOrder(candidate.Item, candidate.Role, ReleaseOf(_items[candidate.Index])));
                        collectionShown++;
                        break;
                    }
                }

                continue;
            }

            // Another franchise shows only its best few titles, so it can't fill the list.
            List<string>? otherCollections = null;
            if (weights.OtherCollectionLimit is int otherLimit && scored.Sets is null)
            {
                otherCollections = [.. Normalize(_items[i].Get(Dimension.Collection)).Select(v => v.Key).Where(k => !sourceCollections.Contains(k))];
                if (otherCollections.Any(k => otherShown.GetValueOrDefault(k) >= otherLimit))
                {
                    continue;
                }
            }

            if (shownTitles.Add(merge ? _title[i] : i))
            {
                shown.Add(scored);
                foreach (var key in otherCollections ?? [])
                {
                    otherShown[key] = otherShown.GetValueOrDefault(key) + 1;
                }
            }
        }

        return shown;
    }

    /// <summary>
    /// The scored titles that share the source's TMDb collection, outside any set, and the ones a
    /// collection limit shows, in order: the next by release date, the first, then the previous.
    /// A title with no release date or year is never one of them.
    /// </summary>
    /// <param name="source">The title being viewed.</param>
    /// <param name="ranked">The scored titles, best first.</param>
    /// <returns>The titles, or null when the source is in no TMDb collection.</returns>
    private CollectionQueue? NextInCollection(ItemFeatures source, List<(ScoredItem Item, int Index)> ranked)
    {
        var collections = Normalize(source.Get(Dimension.Collection)).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        if (collections.Count == 0)
        {
            return null;
        }

        var mates = ranked
            .Where(r => r.Item.Sets is null && Normalize(_items[r.Index].Get(Dimension.Collection)).Any(v => collections.Contains(v.Key)))
            .ToList();

        // By release date; among copies or titles released together, the best-scoring first.
        var dated = mates
            .Select(r => (r.Item, r.Index, Date: ReleaseOf(_items[r.Index])))
            .Where(r => r.Date is not null)
            .OrderBy(r => r.Date)
            .ToList();

        var from = ReleaseOf(source);
        var picks = new List<(ScoredItem Item, int Index, string Role)>();
        if (from is not null && dated.FirstOrDefault(r => r.Date >= from) is { Item: not null } after)
        {
            picks.Add((after.Item, after.Index, "the next"));
        }

        if (dated.Count > 0)
        {
            picks.Add((dated[0].Item, dated[0].Index, "the first"));
        }

        if (from is not null && dated.LastOrDefault(r => r.Date < from) is { Item: not null } before)
        {
            // The latest title released before the source, best-scoring copy first.
            var previous = dated.First(r => r.Date == before.Date);
            picks.Add((previous.Item, previous.Index, "the previous"));
        }

        return new CollectionQueue([.. mates.Select(r => r.Index)], new Queue<(ScoredItem, int, string)>(picks));
    }

    /// <summary>The release date, or the first of January of the year when only the year is known.</summary>
    private static DateTime? ReleaseOf(ItemFeatures item)
        => item.ReleaseDate?.Date ?? (item.Year is int year and >= 1 and <= 9999 ? new DateTime(year, 1, 1) : null);

    /// <summary>Notes, in an explained result, why a collection title is shown where it is.</summary>
    private static ScoredItem WithCollectionOrder(ScoredItem item, string role, DateTime? released)
    {
        if (item.Reasons is null)
        {
            return item;
        }

        var reason = new ScoreReason(
            string.Create(CultureInfo.InvariantCulture, $"Collection limit: {role} in the TMDb collection (released {released:yyyy-MM-dd})"),
            0,
            ReasonKind.CollectionOrder);
        return item with { Reasons = [reason, .. item.Reasons] };
    }

    /// <summary>The source's TMDb collection titles, and the order a collection limit shows them in.</summary>
    private sealed record CollectionQueue(HashSet<int> Members, Queue<(ScoredItem Item, int Index, string Role)> Order);

    /// <summary>
    /// A value's weight: its inverse document frequency, ln((titles + 1) / titles with it). Rare
    /// values weigh most. The + 1 keeps a value every title has just above zero, so two titles
    /// whose lists match exactly always earn full points.
    /// </summary>
    /// <param name="documentFrequency">How many indexed titles have the value.</param>
    /// <returns>The weight, above 0.</returns>
    internal double Idf(int documentFrequency) => Math.Log((_items.Length + 1.0) / Math.Max(1, documentFrequency));

    /// <summary>
    /// A value's weight in a whole-list comparison: the square of its <see cref="Idf"/>, so rare
    /// values pull much harder than common ones. A value only one title has weighs nothing: it can
    /// never match, so it shouldn't count against its title either.
    /// </summary>
    /// <param name="documentFrequency">How many indexed titles have the value.</param>
    /// <returns>The weight, 0 or above.</returns>
    internal double Weight(int documentFrequency) => documentFrequency < 2 ? 0 : Idf(documentFrequency) * Idf(documentFrequency);

    /// <summary>
    /// Scores one dimension by comparing the two titles' whole lists: the cosine similarity of
    /// their values, each weighted by <see cref="Weight"/>. Matching lists earn the full weight; one
    /// shared rare value earns a good share; a shared common value, a little; and a title with
    /// many values gains nothing from having more chances to match, since its extra values
    /// lengthen its side of the cosine. The square root lifts partial matches, which raw cosine
    /// scores harshly (one shared rare value among eight would earn about a quarter).
    /// </summary>
    private void ScoreSet(Dimension dimension, double weight, ItemFeatures source, SimilarityWeights weights, HashSet<int> self, Accumulator acc)
    {
        var postings = _postings[(int)dimension];
        var importance = dimension == Dimension.Tag && !weights.TagImportance.IsEmpty ? weights.TagImportance : null;
        var supporting = IsSupporting(dimension);
        double sourceNorm = 0;
        var shared = new Dictionary<int, double>();
        var names = acc.Explaining ? new Dictionary<int, List<(double Weight, string Display)>>() : null;

        // A title added since the last index build isn't counted in its own values' frequencies.
        // Count it here, and give back to a candidate the weight of a value only the two of them
        // have, which the candidate's precomputed length left out.
        var indexed = _byId.ContainsKey(source.Id);
        Dictionary<int, double>? onlyTheTwo = null;
        foreach (var (_, key, display) in Normalize(source.Get(dimension)))
        {
            // The "Tag importance" list scales a tag's weight; 0 ignores it.
            var scale = importance?.For(key) ?? 1;
            if (scale == 0)
            {
                continue;
            }

            var list = postings.GetValueOrDefault(key);
            var w = scale * Weight((list?.Count ?? 0) + (indexed ? 0 : 1));
            sourceNorm += w * w;
            if (!indexed && list is { Count: 1 })
            {
                onlyTheTwo ??= [];
                onlyTheTwo[list[0].Item] = onlyTheTwo.GetValueOrDefault(list[0].Item) + (w * w);
            }

            foreach (var posting in list ?? [])
            {
                // Sharing a language or a country alone doesn't make two films similar, so
                // these only add to titles that already share something.
                if (self.Contains(posting.Item) || (supporting && !acc.IsTouched(posting.Item)))
                {
                    continue;
                }

                shared[posting.Item] = shared.GetValueOrDefault(posting.Item) + (w * w);
                if (names is not null && acc.Explains(posting.Item))
                {
                    if (!names.TryGetValue(posting.Item, out var displays))
                    {
                        displays = [];
                        names[posting.Item] = displays;
                    }

                    displays.Add((w, display));
                }
            }
        }

        if (shared.Count == 0 || sourceNorm <= 0)
        {
            return;
        }

        // The candidates' precomputed lengths count every tag at importance 1: rescale the
        // listed ones, which takes ignored tags out altogether.
        Dictionary<int, double>? rescaled = null;
        if (importance is not null)
        {
            rescaled = [];
            foreach (var (key, scale) in TagScales(importance))
            {
                var list = postings[key];

                var w = Weight(list.Count);
                foreach (var posting in list)
                {
                    if (shared.ContainsKey(posting.Item))
                    {
                        rescaled[posting.Item] = rescaled.GetValueOrDefault(posting.Item) + (((scale * scale) - 1) * w * w);
                    }
                }
            }
        }

        var norms = _norms[(int)dimension]!;
        foreach (var (item, overlap) in shared)
        {
            var candidateNorm = norms[item] + (rescaled?.GetValueOrDefault(item) ?? 0) + (onlyTheTwo?.GetValueOrDefault(item) ?? 0);
            if (candidateNorm <= 0)
            {
                continue;
            }

            var share = Math.Sqrt(Math.Min(1, overlap / Math.Sqrt(sourceNorm * candidateNorm)));
            var listed = names is not null && names.TryGetValue(item, out var mine) ? ListShared(dimension, mine) : null;
            acc.Add(item, weight * share, listed is null ? null : DescribeSet(dimension, share, listed), KindOf(dimension), listed);
        }
    }

    /// <summary>
    /// The importance of every indexed tag whose importance isn't 1. Patterns such as "* director"
    /// need every tag checked, so the answer is kept until the list changes.
    /// </summary>
    private Dictionary<string, double> TagScales(TagImportance importance)
    {
        var cached = _tagScales;
        if (cached is not null && cached.Signature == importance.Signature)
        {
            return cached.Scales;
        }

        var scales = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var key in _postings[(int)Dimension.Tag].Keys)
        {
            var scale = importance.For(key);
            if (scale != 1)
            {
                scales[key] = scale;
            }
        }

        _tagScales = new TagScaleCache(importance.Signature, scales);
        return scales;
    }

    private sealed record TagScaleCache(string Signature, Dictionary<string, double> Scales);

    /// <summary>
    /// The weight of one billing position: 1 for top billing, falling steadily so that billing
    /// <paramref name="halfAt"/> counts half, and never reaching zero
    /// (with 5: #2 0.8, #3 0.67, #5 0.5, #10 0.31, #15 0.22, #30 0.12, #100 0.04).
    /// </summary>
    /// <param name="rank">The zero-based billing position.</param>
    /// <param name="halfAt">The one-based billing that counts half; 0 counts everyone fully.</param>
    /// <returns>A multiplier between 0 and 1.</returns>
    internal static double Billing(int rank, int halfAt)
    {
        if (halfAt <= 0)
        {
            return 1;
        }

        // 1 / (1 + rank / k), with k chosen so billing halfAt (rank halfAt - 1) gives exactly 0.5.
        var k = Math.Max(1, halfAt - 1);
        return 1.0 / (1.0 + ((double)rank / k));
    }

    /// <summary>
    /// The shared-people bonus: how much of the smaller credit list (weighted by role importance)
    /// also appears in the other title, squared, times the bonus weight.
    /// </summary>
    private static double SharedPeoplePoints(
        Dictionary<string, double> sourcePeople,
        double sourceTotal,
        IEnumerable<Credit> candidateCredits,
        SimilarityWeights weights,
        out int count,
        out double overlap)
    {
        var candidatePeople = Importance(candidateCredits, weights);
        var shared = 0.0;
        count = 0;
        foreach (var (person, importance) in sourcePeople)
        {
            if (candidatePeople.TryGetValue(person, out var other))
            {
                // A person counts at their smaller role: the director of one film who has a
                // cameo in the other carries over only as much as the cameo.
                shared += Math.Min(importance, other);
                count++;
            }
        }

        overlap = 0;
        if (count < SimilarityWeights.MinSharedPeople)
        {
            return 0;
        }

        var smaller = Math.Min(sourceTotal, candidatePeople.Values.Sum());
        overlap = smaller > 0 ? Math.Min(1, shared / smaller) : 0;
        return weights.SharedPeople * overlap * overlap;
    }

    /// <summary>
    /// How much each person matters to a title: the sum of their roles' weights, with actors
    /// scaled by billing. A writer-director counts for both roles. People whose roles are all
    /// weighted 0 are left out.
    /// </summary>
    private static Dictionary<string, double> Importance(IEnumerable<Credit> credits, SimilarityWeights weights)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var credit in credits)
        {
            var value = weights.For(credit.Role)
                * (credit.Role == Dimension.Actor ? Billing(credit.Rank, weights.ActorHalfPointBilling) : 1);
            if (value > 0)
            {
                result[credit.Key] = result.GetValueOrDefault(credit.Key) + value;
            }
        }

        return result;
    }

    /// <summary>
    /// The share (0–1) of two titles' combined genres that only one of them has, each genre
    /// weighted by rarity, so a missing "Drama" matters less than Family against Horror.
    /// Zero when either title has no genres: that's missing metadata, not a difference.
    /// </summary>
    private Dictionary<int, double> Neighbours(double weight, IReadOnlyDictionary<Guid, double>? neighbours, HashSet<int> self, Accumulator acc)
    {
        var shares = new Dictionary<int, double>();
        if (weight <= 0 || neighbours is null)
        {
            return shares;
        }

        foreach (var (id, share) in neighbours)
        {
            if (share > 0 && _byId.TryGetValue(id, out var i) && !self.Contains(i))
            {
                shares[i] = share;
                acc.Touch(i);
            }
        }

        return shares;
    }

    /// <summary>Every indexed copy of the title an item belongs to, including the item.</summary>
    private List<int> CopiesOf(int item) => _titleCopies[_title[item]];

    private IEnumerable<int> Copies(int item, bool merge) => merge ? CopiesOf(item) : [item];

    private static string[] ExternalIdsOf(ItemFeatures item)
        => item.ExternalIds
            .Select(id => id?.Trim().ToLowerInvariant())
            .Where(id => !string.IsNullOrEmpty(id) && !id.EndsWith(':'))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<Credit> CreditsOf(ItemFeatures item)
    {
        foreach (var role in _peopleDimensions)
        {
            foreach (var (rank, key, _) in Normalize(item.Get(role)))
            {
                yield return new Credit(key, role, rank);
            }
        }
    }

    private static string Canonical(Dictionary<string, string> pool, string value)
    {
        if (pool.TryGetValue(value, out var existing))
        {
            return existing;
        }

        pool[value] = value;
        return value;
    }

    private static string KeyOf(ItemFeatures item)
        => string.IsNullOrEmpty(item.PresentationKey)
            ? item.Id.ToString("N", CultureInfo.InvariantCulture)
            : item.PresentationKey;

    // Trimmed, case-insensitive, first occurrence wins; rank counts only the values kept, so
    // billing positions agree between the index and a live source item.
    private static IEnumerable<(int Rank, string Key, string Display)> Normalize(IReadOnlyList<string> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rank = 0;
        foreach (var value in values)
        {
            var display = value?.Trim();
            if (string.IsNullOrEmpty(display))
            {
                continue;
            }

            var key = display.ToLowerInvariant();
            if (seen.Add(key))
            {
                yield return (rank++, key, display);
            }
        }
    }

    private static ReasonKind KindOf(Dimension dimension) => dimension switch
    {
        Dimension.Director => ReasonKind.Director,
        Dimension.Writer => ReasonKind.Writer,
        Dimension.Creator => ReasonKind.Creator,
        Dimension.Producer => ReasonKind.Producer,
        Dimension.Composer => ReasonKind.Composer,
        Dimension.OtherCrew => ReasonKind.OtherCrew,
        Dimension.Actor => ReasonKind.Actor,
        Dimension.Genre => ReasonKind.Genre,
        Dimension.Tag => ReasonKind.Tag,
        Dimension.Studio => ReasonKind.Studio,
        Dimension.Collection => ReasonKind.Collection,
        Dimension.MyCollection => ReasonKind.MyCollection,
        Dimension.Language => ReasonKind.Language,
        Dimension.Country => ReasonKind.Country,
        _ => ReasonKind.Other
    };

    /// <summary>
    /// Whether a dimension only adds to titles that already share something else. These come last
    /// in <see cref="Dimension"/>, so every other dimension has been scored by the time they are.
    /// </summary>
    /// <param name="dimension">The dimension.</param>
    /// <returns>True for language and country.</returns>
    internal static bool IsSupporting(Dimension dimension) => dimension is Dimension.Language or Dimension.Country;

    /// <summary>
    /// Whether a dimension is scored by comparing whole lists (see <see cref="ScoreSet"/>). A title
    /// has at most one TMDb collection, and people earn points one by one, weighted by billing.
    /// </summary>
    /// <param name="dimension">The dimension.</param>
    /// <returns>True for genres, tags, studios, your collections, language and country.</returns>
    internal static bool IsSet(Dimension dimension)
        => dimension is Dimension.Genre or Dimension.Tag or Dimension.Studio or Dimension.MyCollection or Dimension.Language or Dimension.Country;

    /// <summary>Whether a dimension is a role people are credited in.</summary>
    /// <param name="dimension">The dimension.</param>
    /// <returns>True for people.</returns>
    internal static bool IsPerson(Dimension dimension) => Array.IndexOf(_peopleDimensions, dimension) >= 0;

    private static string Describe(Dimension dimension, string display, int sourceRank, int candidateRank) => dimension switch
    {
        Dimension.Actor => string.Create(
            CultureInfo.InvariantCulture,
            $"Actor: {display} (billed #{sourceRank + 1} here, #{candidateRank + 1} there)"),
        Dimension.Collection => string.Create(CultureInfo.InvariantCulture, $"Same collection (TMDb {display})"),
        Dimension.OtherCrew => string.Create(CultureInfo.InvariantCulture, $"Crew: {display}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{dimension}: {display}")
    };

    /// <summary>One line for a set-scored dimension: how alike the lists are, and what they share.</summary>
    private static string DescribeSet(Dimension dimension, double share, string shared)
    {
        var label = dimension switch
        {
            Dimension.Genre => "Genres",
            Dimension.Tag => "Tags",
            Dimension.Studio => "Studios",
            Dimension.MyCollection => "Your collections",
            Dimension.Language => "Language",
            Dimension.Country => "Countries",
            _ => dimension.ToString()
        };
        return string.Create(CultureInfo.InvariantCulture, $"{label}: {share * 100:F0}% alike (shared: {shared})");
    }

    /// <summary>
    /// The first few shared values. Heaviest first: rarer values, and tags the "Tag importance"
    /// list or the mood setting makes count more.
    /// </summary>
    private static string ListShared(Dimension dimension, List<(double Weight, string Display)> values)
    {
        const int Shown = 5;
        var names = values
            .OrderByDescending(s => s.Weight)
            .ThenBy(s => s.Display, StringComparer.OrdinalIgnoreCase)
            .Select(s => dimension == Dimension.Language ? Languages.DisplayName(s.Display) : s.Display)
            .ToList();
        return string.Join(", ", names.Take(Shown))
            + (names.Count > Shown ? string.Create(CultureInfo.InvariantCulture, $" and {names.Count - Shown} more") : string.Empty);
    }

    private readonly record struct Posting(int Item, int Rank);

    private readonly record struct Credit(string Key, Dimension Role, int Rank);

    private sealed class Accumulator
    {
        private readonly bool[] _seen;
        private readonly Dictionary<int, List<ScoreReason>>? _reasons;
        private HashSet<int>? _explainOnly;

        public Accumulator(int size, bool explain)
        {
            Scores = new double[size];
            _seen = new bool[size];
            _reasons = explain ? [] : null;
        }

        public double[] Scores { get; }

        public List<int> Touched { get; } = [];

        /// <summary>Gets a value indicating whether any title gets a breakdown.</summary>
        public bool Explaining => _reasons is not null;

        /// <summary>Records breakdowns for just these titles.</summary>
        public void ExplainOnly(IEnumerable<int> items) => _explainOnly = [.. items];

        public bool Explains(int item) => _reasons is not null && _explainOnly?.Contains(item) != false;

        public bool IsTouched(int item) => _seen[item];

        public void Touch(int item)
        {
            if (!_seen[item])
            {
                _seen[item] = true;
                Touched.Add(item);
            }
        }

        public void Add(int item, double points, string? reason, ReasonKind kind = ReasonKind.Other, string? shared = null)
        {
            if (points <= 0)
            {
                return;
            }

            if (!_seen[item])
            {
                _seen[item] = true;
                Touched.Add(item);
            }

            Scores[item] += points;
            if (Explains(item))
            {
                if (!_reasons!.TryGetValue(item, out var list))
                {
                    list = [];
                    _reasons[item] = list;
                }

                list.Add(new ScoreReason(reason ?? string.Empty, points, kind, shared));
            }
        }

        public List<ScoreReason>? ReasonsFor(int item)
        {
            if (!Explains(item))
            {
                return null;
            }

            return _reasons!.TryGetValue(item, out var list) ? list : [];
        }
    }
}

/// <summary>What to score and how to filter it.</summary>
public sealed class ScoreRequest
{
    /// <summary>Gets or sets how many titles to return.</summary>
    public int Limit { get; set; } = 50;

    /// <summary>Gets or sets ids to leave out (already shown by another provider).</summary>
    public IReadOnlySet<Guid>? Exclude { get; set; }

    /// <summary>Gets or sets a filter for titles the user may see; null allows everything.</summary>
    public Func<Guid, bool>? IsAllowed { get; set; }

    /// <summary>Gets or sets the ids the user has watched.</summary>
    public IReadOnlySet<Guid>? Played { get; set; }

    /// <summary>
    /// Gets or sets plot neighbours from Meilisearch: each title's share (0–1) of the way to an
    /// identical description. Null when plot similarity is off or unavailable.
    /// </summary>
    public IReadOnlyDictionary<Guid, double>? Plot { get; set; }

    /// <summary>
    /// Gets or sets tag neighbours from Meilisearch, like <see cref="Plot"/> but for tags compared
    /// by meaning.
    /// </summary>
    public IReadOnlyDictionary<Guid, double>? SimilarTags { get; set; }

    /// <summary>Gets or sets a value indicating whether to record why each title scored.</summary>
    public bool Explain { get; set; }

    /// <summary>
    /// Gets or sets the titles that <see cref="Explain"/> covers; null covers every title. The
    /// others are still scored and ranked, but writing out thousands of breakdowns takes far
    /// longer than the scoring does.
    /// </summary>
    public IReadOnlySet<Guid>? ExplainOnly { get; set; }

    /// <summary>
    /// Gets or sets the titles hand-made sets relate to the source, in the sets' order: each as an
    /// external id ("imdb:tt1234567", "tmdb:12345", "tvdb:123456") with the name of the set. Members
    /// in the library come before every scored title, whatever they score.
    /// </summary>
    public IReadOnlyList<(string ExternalId, string Group)>? SetMembers { get; set; }

}

/// <summary>One scored title.</summary>
/// <param name="Id">The item id.</param>
/// <param name="Name">The display name.</param>
/// <param name="Score">The final score.</param>
/// <param name="Watched">Whether the user has watched it.</param>
/// <param name="Reasons">The contributions, when explaining.</param>
/// <param name="Sets">The hand-made sets that relate it to the source; null when none do.</param>
public sealed record ScoredItem(Guid Id, string Name, double Score, bool Watched, IReadOnlyList<ScoreReason>? Reasons, IReadOnlyList<string>? Sets = null);

/// <summary>One contribution to a score.</summary>
/// <param name="Reason">What matched.</param>
/// <param name="Points">The points it added (negative for the penalties).</param>
/// <param name="Kind">Which factor it belongs to.</param>
/// <param name="Shared">Just the names of what matched, without the scoring detail; null when there are none.</param>
public sealed record ScoreReason(string Reason, double Points, ReasonKind Kind = ReasonKind.Other, string? Shared = null);

/// <summary>
/// The factors behind a score, in the order the settings page lists them. Explanations are
/// sorted by their text, not by this, apart from the set line, which comes first, and the
/// penalties on the whole sum, which come last.
/// </summary>
public enum ReasonKind
{
    /// <summary>A hand-made set that relates the two titles.</summary>
    Set,

    /// <summary>A shared director.</summary>
    Director,

    /// <summary>A shared writer.</summary>
    Writer,

    /// <summary>A shared series creator.</summary>
    Creator,

    /// <summary>A shared producer.</summary>
    Producer,

    /// <summary>A shared composer.</summary>
    Composer,

    /// <summary>A shared person in another role.</summary>
    OtherCrew,

    /// <summary>A shared actor.</summary>
    Actor,

    /// <summary>The people-carried-over bonus.</summary>
    SharedPeople,

    /// <summary>Shared characters.</summary>
    Characters,

    /// <summary>Meilisearch plot similarity.</summary>
    Plot,

    /// <summary>Meilisearch tag similarity.</summary>
    SimilarTags,

    /// <summary>A shared genre.</summary>
    Genre,

    /// <summary>A shared tag.</summary>
    Tag,

    /// <summary>A shared studio or network.</summary>
    Studio,

    /// <summary>The same TMDb collection.</summary>
    Collection,

    /// <summary>A shared collection of yours.</summary>
    MyCollection,

    /// <summary>A title shown in its place by the TMDb collection limit.</summary>
    CollectionOrder,

    /// <summary>The same original language.</summary>
    Language,

    /// <summary>A shared production country.</summary>
    Country,

    /// <summary>Year released.</summary>
    Year,

    /// <summary>Parental rating.</summary>
    Rating,

    /// <summary>The watched penalty.</summary>
    Watched,

    /// <summary>Anything else.</summary>
    Other
}
