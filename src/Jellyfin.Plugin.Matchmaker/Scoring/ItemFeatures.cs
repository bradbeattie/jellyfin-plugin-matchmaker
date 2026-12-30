using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// The comparable properties of one library item, independent of Jellyfin's entity types.
/// </summary>
public sealed class ItemFeatures
{
    private static readonly IReadOnlyList<string> _none = Array.Empty<string>();

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemFeatures"/> class.
    /// </summary>
    /// <param name="id">The item id.</param>
    /// <param name="name">The display name, used in score explanations.</param>
    public ItemFeatures(Guid id, string name)
    {
        Id = id;
        Name = name;
    }

    /// <summary>Gets the item id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the display name.</summary>
    public string Name { get; }

    /// <summary>
    /// Gets or sets the key Jellyfin uses to group versions of the same title. Titles with the
    /// same key are treated as one.
    /// </summary>
    public string? PresentationKey { get; set; }

    /// <summary>
    /// Gets or sets external ids such as "imdb:tt1234567" or "tmdb:12345". Items sharing any of
    /// them are duplicates of one title (the same film in two libraries, say).
    /// </summary>
    public IReadOnlyList<string> ExternalIds { get; set; } = _none;

    /// <summary>Gets or sets a value indicating whether this is a secondary version of another item.</summary>
    public bool IsAlternateVersion { get; set; }

    /// <summary>Gets or sets the production year.</summary>
    public int? Year { get; set; }

    /// <summary>
    /// Gets or sets the release date (Jellyfin's premiere date). Orders the titles of a TMDb
    /// collection; null when unknown.
    /// </summary>
    public DateTime? ReleaseDate { get; set; }

    /// <summary>
    /// Gets or sets the parental rating score (roughly the minimum age: G = 0, PG-13 = 13, R = 17).
    /// Null when unrated.
    /// </summary>
    public int? Rating { get; set; }

    /// <summary>Gets or sets the named characters, with the billing of the actor playing each.</summary>
    public IReadOnlyList<CharacterCredit> Characters { get; set; } = Array.Empty<CharacterCredit>();

    /// <summary>
    /// Gets or sets the characters that the top-billed actors play, as credited. Kept even when
    /// <see cref="Characters"/> isn't.
    /// </summary>
    public IReadOnlyList<string> Leads { get; set; } = _none;

    /// <summary>Gets the shared-value dimensions. Actor values are in billing order.</summary>
    public Dictionary<Dimension, IReadOnlyList<string>> Values { get; } = [];

    /// <summary>Gets the values for one dimension, or an empty list.</summary>
    /// <param name="dimension">The dimension.</param>
    /// <returns>The values.</returns>
    public IReadOnlyList<string> Get(Dimension dimension)
        => Values.TryGetValue(dimension, out var values) ? values : _none;

    /// <summary>Sets the values for one dimension (fluent, for building and tests).</summary>
    /// <param name="dimension">The dimension.</param>
    /// <param name="values">The values.</param>
    /// <returns>This instance.</returns>
    public ItemFeatures With(Dimension dimension, params string[] values)
    {
        Values[dimension] = values;
        return this;
    }
}
