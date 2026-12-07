namespace Snacks.MediaServer.Data;

/// <summary>
///     A title the watch-history import (Plex, Jellyfin) marked watched for a profile. A later import or scheduled sync never
///     marks it again once the profile has un-watched it in Snacks, unless the source shows a watch after that: an un-watch in
///     Snacks is respected, everything else the import does only ever adds.
/// </summary>
public sealed class WatchImportMark
{
    /// <summary> The profile. </summary>
    public int PlayerUserId { get; set; }

    /// <summary> The movie or episode. </summary>
    public int CatalogItemId { get; set; }

    /// <summary> The source that marked it last (<c>plex</c>, <c>jellyfin</c>). </summary>
    public string Source { get; set; } = "";

    /// <summary> UTC time the import marked it watched. </summary>
    public DateTime MarkedAt { get; set; }
}
