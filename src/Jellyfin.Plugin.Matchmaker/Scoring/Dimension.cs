namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// A set-valued property two titles can share. Each shared value adds that dimension's weight.
/// </summary>
public enum Dimension
{
    /// <summary>Genres.</summary>
    Genre,

    /// <summary>Tags (TMDb keywords, NFO tags).</summary>
    Tag,

    /// <summary>Studios (networks, for series).</summary>
    Studio,

    /// <summary>TMDb collection (franchise).</summary>
    Collection,

    /// <summary>Collections you made yourself in Jellyfin.</summary>
    MyCollection,

    /// <summary>Directors.</summary>
    Director,

    /// <summary>Writers.</summary>
    Writer,

    /// <summary>Producers.</summary>
    Producer,

    /// <summary>Composers.</summary>
    Composer,

    /// <summary>Series creators.</summary>
    Creator,

    /// <summary>Actors and guest stars, in billing order.</summary>
    Actor,

    /// <summary>Any other credited role (editor, narrator, and so on).</summary>
    OtherCrew,

    /// <summary>
    /// Original language, as a lower-case ISO 639-1 code where one is known. Adds points only to
    /// titles that already share something else.
    /// </summary>
    Language,

    /// <summary>
    /// Production countries. Adds points only to titles that already share something else.
    /// </summary>
    Country
}
