namespace Jellyfin.Plugin.CozyComments.Data;

/// <summary>Saved details of a commented item, used to show its comments after the item was removed from the library.</summary>
public sealed class KeptItem
{
    /// <summary>Gets or sets the Jellyfin item id.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the display name, including the year or episode number.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the item type (Movie, Series, Episode, Video).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Gets or sets the item the poster came from (the series for episodes).</summary>
    public Guid? PosterItemId { get; set; }

    /// <summary>Gets or sets what the saved poster was made from; it is only read again when this changes.</summary>
    public string? PosterSource { get; set; }

    /// <summary>Gets or sets the content hash of the saved poster (null = no poster).</summary>
    public string? PosterTag { get; set; }

    /// <summary>Gets or sets the libraries the item was in (decides who may still see the comments).</summary>
    public IReadOnlyList<Guid> LibraryIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets the age rating.</summary>
    public string? OfficialRating { get; set; }

    /// <summary>Gets or sets the custom age rating.</summary>
    public string? CustomRating { get; set; }

    /// <summary>Gets or sets the country the age rating belongs to.</summary>
    public string? CountryCode { get; set; }

    /// <summary>Gets or sets the tags, including inherited ones (users can have blocked or allowed tags).</summary>
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
}
