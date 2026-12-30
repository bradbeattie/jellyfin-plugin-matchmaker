using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Keeps one <see cref="FeatureIndex"/> per item type, built from the library on first use and
/// rebuilt in the background after library changes.
/// </summary>
public sealed class LibraryFeatureIndex : IDisposable
{
    /// <summary>The minimum time between rebuilds, so a library scan doesn't trigger hundreds.</summary>
    private static readonly TimeSpan _minRebuildInterval = TimeSpan.FromMinutes(1);

    private const int PeopleBatchSize = 500;

    private readonly ILibraryManager _libraryManager;
    private readonly PlotService _plot;
    private readonly ILogger<LibraryFeatureIndex> _logger;
    // Which of your own collections each item is in, by collection name. Read with the index and
    // reused for live lookups, so a request never has to load every collection.
    private volatile IReadOnlyDictionary<Guid, List<string>> _collections = new Dictionary<Guid, List<string>>();

    private readonly Dictionary<BaseItemKind, Slot> _slots = new()
    {
        [BaseItemKind.Movie] = new Slot(),
        [BaseItemKind.Series] = new Slot()
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryFeatureIndex"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="plot">The Meilisearch plot service, kept in step after each build.</param>
    /// <param name="logger">The logger.</param>
    public LibraryFeatureIndex(ILibraryManager libraryManager, PlotService plot, ILogger<LibraryFeatureIndex> logger)
    {
        _libraryManager = libraryManager;
        _plot = plot;
        _logger = logger;

        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        _libraryManager.ItemRemoved += OnItemChanged;
        Plugin.SyncSettingsChanged += OnSyncSettingsChanged;
    }

    /// <summary>
    /// Gets the index for an item type. The first call builds it; later calls return the current
    /// index at once and, if the library changed, start a rebuild in the background.
    /// </summary>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The index.</returns>
    public async Task<FeatureIndex> GetAsync(BaseItemKind kind, CancellationToken cancellationToken)
    {
        var slot = _slots[kind];
        var current = slot.Index;

        // Character names take up much of the index, so they're only kept while character
        // matching is on. Switching it either way rebuilds the index in the background.
        if (current is not null && slot.WithCharacters != WantCharacters())
        {
            slot.Dirty = true;
        }

        if (current is null)
        {
            await slot.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (slot.Index is null)
                {
                    slot.Dirty = false;
                    (slot.Index, slot.WithCharacters) = await Task.Run(() => Build(kind), cancellationToken).ConfigureAwait(false);
                    slot.BuiltAt = DateTime.UtcNow;
                }

                return slot.Index;
            }
            finally
            {
                slot.Lock.Release();
            }
        }

        if (slot.Dirty && DateTime.UtcNow - slot.BuiltAt >= _minRebuildInterval && slot.Lock.Wait(0))
        {
            slot.Dirty = false;
            _ = Task.Run(() =>
            {
                try
                {
                    (slot.Index, slot.WithCharacters) = Build(kind);
                }
                catch (Exception ex)
                {
                    slot.Dirty = true;
                    _logger.LogError(ex, "Matchmaker: rebuilding the {Kind} index failed; keeping the previous one", kind);
                }
                finally
                {
                    slot.BuiltAt = DateTime.UtcNow;
                    slot.Lock.Release();
                }
            });
        }

        return current;
    }

    /// <summary>Sends every movie and series to the plot index now (only what changed is sent).</summary>
    /// <param name="config">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A summary of what was sent.</returns>
    public async Task<string> SyncPlotAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var parts = new List<string>();
        foreach (var kind in new[] { BaseItemKind.Movie, BaseItemKind.Series })
        {
            var documents = PlotDocuments(kind, ReadItems(kind), config);
            parts.AddRange(await _plot.SyncEnabledAsync(kind, documents, config, cancellationToken).ConfigureAwait(false));
        }

        return string.Join("; ", parts);
    }

    /// <summary>Reads the comparable properties of one item straight from the library.</summary>
    /// <param name="item">The item.</param>
    /// <returns>Its features.</returns>
    public ItemFeatures GetFeatures(BaseItem item)
        => ReadFeatures([item], _collections, true)[0];

    /// <inheritdoc />
    public void Dispose()
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemUpdated -= OnItemChanged;
        _libraryManager.ItemRemoved -= OnItemChanged;
        Plugin.SyncSettingsChanged -= OnSyncSettingsChanged;
        foreach (var slot in _slots.Values)
        {
            slot.Lock.Dispose();
        }
    }

    // A changed model, index name or connection only reaches Meilisearch through a sync, so
    // saving one starts a sync rather than waiting for the next library change.
    private void OnSyncSettingsChanged(object? sender, EventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !(config.UsePlot || config.UseSimilarTags))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var summary = await SyncPlotAsync(config, CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation("Matchmaker: synced after a settings change ({Summary})", summary);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Matchmaker: the sync after a settings change failed: {Message}", ex.Message);
            }
        });
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        switch (e.Item)
        {
            case Movie:
                _slots[BaseItemKind.Movie].Dirty = true;
                break;
            case Series:
                _slots[BaseItemKind.Series].Dirty = true;
                break;
            case BoxSet:
                // A collection can hold both movies and series.
                foreach (var slot in _slots.Values)
                {
                    slot.Dirty = true;
                }

                break;
        }
    }

    private static bool WantCharacters() => Plugin.Instance?.Configuration.UseCharacters ?? true;

    private (FeatureIndex Index, bool WithCharacters) Build(BaseItemKind kind)
    {
        var stopwatch = Stopwatch.StartNew();
        var withCharacters = WantCharacters();

        var items = ReadItems(kind);

        var collections = ReadCollections();
        _collections = collections;
        var index = FeatureIndex.Build(ReadFeatures(items, collections, withCharacters));
        _plot.QueueSync(kind, PlotDocuments(kind, items, Plugin.Instance?.Configuration));
        _logger.LogInformation(
            "Matchmaker: indexed {Count} {Kind} item(s){Characters} in {Elapsed} ms",
            index.Count,
            kind,
            withCharacters ? string.Empty : " without characters",
            stopwatch.ElapsedMilliseconds);
        return (index, withCharacters);
    }

    /// <summary>
    /// Reads every collection with its members in one query (Jellyfin loads the member links
    /// with the collections). Collections with a TMDb id were made from TMDb and are already
    /// covered by the TMDb collection signal, so they're skipped.
    /// </summary>
    private Dictionary<Guid, List<string>> ReadCollections()
    {
        var byItem = new Dictionary<Guid, List<string>>();
        var collections = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.BoxSet],
            DtoOptions = LeanOptions()
        });

        foreach (var collection in collections.OfType<BoxSet>())
        {
            if (string.IsNullOrWhiteSpace(collection.Name) || collection.TryGetProviderId(MetadataProvider.Tmdb, out _))
            {
                continue;
            }

            foreach (var member in collection.LinkedChildren)
            {
                if (member.ItemId is { } id)
                {
                    if (!byItem.TryGetValue(id, out var names))
                    {
                        names = [];
                        byItem[id] = names;
                    }

                    names.Add(collection.Name);
                }
            }
        }

        return byItem;
    }

    /// <summary>
    /// The leanest item load that still includes provider ids. Jellyfin only loads IMDb, TMDb and
    /// TVDb ids when asked for them; without them, duplicate merging, the TMDb collection signal
    /// and telling TMDb-made collections apart from yours all silently do nothing.
    /// </summary>
    /// <returns>The options.</returns>
    internal static DtoOptions LeanOptions()
        => new(false) { EnableImages = false, Fields = [ItemFields.ProviderIds] };

    // No user: every library, no parental filtering. Per-user access is applied per request.
    private IReadOnlyList<BaseItem> ReadItems(BaseItemKind kind)
        => _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [kind],
            IsVirtualItem = false,
            DtoOptions = LeanOptions()
        });

    private static List<PlotDocument> PlotDocuments(BaseItemKind kind, IReadOnlyList<BaseItem> items, PluginConfiguration? config)
    {
        var excluded = TagText.Lookup(config);
        return items
            .Select(i => new PlotDocument(i.Id.ToString("N"), kind.ToString(), i.Tagline, i.Overview, TagText.Build(i.Tags, excluded)))
            .ToList();
    }

    private List<ItemFeatures> ReadFeatures(IReadOnlyList<BaseItem> items, IReadOnlyDictionary<Guid, List<string>> collections, bool withCharacters)
    {
        // Every credit, in billing order (the repository sorts by ListOrder), in one query per batch.
        var credits = new Dictionary<Guid, IReadOnlyList<PersonInfo>>();
        foreach (var batch in items.Select(i => i.Id).Chunk(PeopleBatchSize))
        {
            foreach (var (id, people) in _libraryManager.GetPeopleByItems(batch))
            {
                credits[id] = people;
            }
        }

        var result = new List<ItemFeatures>(items.Count);
        foreach (var item in items)
        {
            var features = new ItemFeatures(item.Id, item.Name ?? string.Empty)
            {
                PresentationKey = item.PresentationUniqueKey,
                IsAlternateVersion = item is Video { PrimaryVersionId: not null },
                Year = item.ProductionYear ?? item.PremiereDate?.Year,
                ReleaseDate = item.PremiereDate,
                Rating = item.InheritedParentalRatingValue
            };

            features.Values[Dimension.Genre] = item.Genres ?? [];
            features.Values[Dimension.Tag] = item.Tags ?? [];
            features.Values[Dimension.Studio] = item.Studios ?? [];
            features.Values[Dimension.Country] = item.ProductionLocations ?? [];
            if (Languages.Key(item.OriginalLanguage) is { } language)
            {
                features.Values[Dimension.Language] = [language];
            }
            features.ExternalIds = new[] { MetadataProvider.Imdb, MetadataProvider.Tmdb, MetadataProvider.Tvdb }
                .Select(p => item.TryGetProviderId(p, out var id) ? p.ToString() + ":" + id : null)
                .OfType<string>()
                .ToArray();

            if (collections.TryGetValue(item.Id, out var mine))
            {
                features.Values[Dimension.MyCollection] = mine;
            }

            if (item.TryGetProviderId(MetadataProvider.TmdbCollection, out var collection))
            {
                features.Values[Dimension.Collection] = [collection];
            }

            if (credits.TryGetValue(item.Id, out var people))
            {
                AddPeople(features, people, withCharacters);
            }

            result.Add(features);
        }

        return result;
    }

    /// <summary>Sorts credits into roles, and records each actor's character with their billing.</summary>
    private static void AddPeople(ItemFeatures features, IReadOnlyList<PersonInfo> people, bool withCharacters)
    {
        var byRole = new Dictionary<Dimension, List<string>>();
        var characters = new List<CharacterCredit>();
        var leads = new List<string>();
        var actorBilling = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var person in people)
        {
            var name = person.Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var role = RoleOf(person.Type);
            if (!byRole.TryGetValue(role, out var names))
            {
                names = [];
                byRole[role] = names;
            }

            names.Add(name);

            // Billing counts distinct actors, as the index does, so the two agree.
            if (role == Dimension.Actor)
            {
                if (!actorBilling.TryGetValue(name, out var billing))
                {
                    billing = actorBilling.Count;
                    actorBilling[name] = billing;
                }

                if (string.IsNullOrWhiteSpace(person.Role))
                {
                    continue;
                }

                if (withCharacters)
                {
                    characters.Add(new CharacterCredit(person.Role, billing));
                }

                if (billing < LeadCharacters.Count)
                {
                    // Some credits repeat the actor's own name instead of saying "Self".
                    leads.Add(string.Equals(person.Role.Trim(), name, StringComparison.OrdinalIgnoreCase) ? "Self" : person.Role);
                }
            }
        }

        foreach (var (role, names) in byRole)
        {
            features.Values[role] = names;
        }

        features.Characters = characters;
        features.Leads = leads;
    }

    private static Dimension RoleOf(PersonKind kind) => kind switch
    {
        PersonKind.Director => Dimension.Director,
        PersonKind.Writer => Dimension.Writer,
        PersonKind.Producer => Dimension.Producer,
        PersonKind.Composer => Dimension.Composer,
        PersonKind.Creator => Dimension.Creator,
        PersonKind.Actor or PersonKind.GuestStar => Dimension.Actor,
        _ => Dimension.OtherCrew
    };

    private sealed class Slot
    {
        private volatile FeatureIndex? _index;
        private volatile bool _dirty;
        private volatile bool _withCharacters;
        private long _builtAtTicks;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public FeatureIndex? Index
        {
            get => _index;
            set => _index = value;
        }

        public bool WithCharacters
        {
            get => _withCharacters;
            set => _withCharacters = value;
        }

        public bool Dirty
        {
            get => _dirty;
            set => _dirty = value;
        }

        public DateTime BuiltAt
        {
            get => new(Interlocked.Read(ref _builtAtTicks), DateTimeKind.Utc);
            set => Interlocked.Exchange(ref _builtAtTicks, value.Ticks);
        }
    }
}
