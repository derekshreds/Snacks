namespace Snacks.MediaServer.WatchImport;

/// <summary> A media server watch history can be imported from (its connection is the transcoder's Settings → Connections). </summary>
public enum WatchSourceKind
{
    /// <summary> Plex Media Server. </summary>
    Plex,

    /// <summary> Jellyfin. </summary>
    Jellyfin,
}

/// <summary> Wire names of <see cref="WatchSourceKind"/>. </summary>
public static class WatchSources
{
    /// <summary> <c>plex</c> / <c>jellyfin</c>. </summary>
    /// <param name="kind"> A source. </param>
    public static string Wire(WatchSourceKind kind) => kind == WatchSourceKind.Plex ? "plex" : "jellyfin";

    /// <summary> The source a wire name names, or <see langword="null"/>. </summary>
    /// <param name="wire"> <c>plex</c> or <c>jellyfin</c> (any case). </param>
    public static WatchSourceKind? Parse(string? wire) => wire?.Trim().ToLowerInvariant() switch
    {
        "plex"     => WatchSourceKind.Plex,
        "jellyfin" => WatchSourceKind.Jellyfin,
        _          => null,
    };

    /// <summary> Display name. </summary>
    /// <param name="kind"> A source. </param>
    public static string Name(WatchSourceKind kind) => kind == WatchSourceKind.Plex ? "Plex" : "Jellyfin";
}

/// <summary> A user of a source server. </summary>
/// <param name="Id"> The source's id for the user (Plex account id, Jellyfin user id). </param>
/// <param name="Name"> Display name. </param>
/// <param name="Email"> Email, when the source has one. </param>
/// <param name="Owner"> The server owner / an administrator. </param>
/// <param name="Importable"> Whether their history can be read (Plex: the server gave a token for them). </param>
/// <param name="Note"> Why not, when not importable. </param>
public sealed record WatchSourceUser(string Id, string Name, string? Email, bool Owner, bool Importable, string? Note = null);

/// <summary> Movie or episode. </summary>
public enum SourceTitleKind
{
    /// <summary> A film. </summary>
    Movie,

    /// <summary> A TV episode. </summary>
    Episode,
}

/// <summary>
///     One title of a user's history on a source: watched, or in progress (a resume position), with what identifies it —
///     its file paths as the source sees them, and the provider ids (the episode's own, and its show's).
/// </summary>
public sealed record SourceTitle
{
    /// <summary> Movie or episode. </summary>
    public required SourceTitleKind Kind { get; init; }

    /// <summary> Title (an episode's own). </summary>
    public required string Title { get; init; }

    /// <summary> An episode's show. </summary>
    public string? ShowTitle { get; init; }

    /// <summary> Year. </summary>
    public int? Year { get; init; }

    /// <summary> An episode's season number. </summary>
    public int? Season { get; init; }

    /// <summary> An episode's number. </summary>
    public int? Episode { get; init; }

    /// <summary> File paths as the source sees them. </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary> TMDB id (an episode's own). </summary>
    public int? TmdbId { get; init; }

    /// <summary> IMDb id (<c>tt…</c>). </summary>
    public string? ImdbId { get; init; }

    /// <summary> TVDB id (an episode's own). </summary>
    public int? TvdbId { get; init; }

    /// <summary> An episode's show's TMDB id. </summary>
    public int? ShowTmdbId { get; init; }

    /// <summary> An episode's show's IMDb id. </summary>
    public string? ShowImdbId { get; init; }

    /// <summary> An episode's show's TVDB id. </summary>
    public int? ShowTvdbId { get; init; }

    /// <summary> Marked watched on the source. </summary>
    public bool Watched { get; init; }

    /// <summary> Plays the source counted. </summary>
    public int PlayCount { get; init; }

    /// <summary> When it was last watched there (UTC). </summary>
    public DateTime? LastPlayedAt { get; init; }

    /// <summary> Resume position there (seconds; 0 = none). </summary>
    public double PositionSeconds { get; init; }

    /// <summary> Runtime there (seconds). </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> How the title reads in a list (an episode with its show and number). </summary>
    public string Display => Kind == SourceTitleKind.Episode
        ? $"{ShowTitle ?? "?"} · S{Season ?? 0} E{Episode ?? 0} · {Title}"
        : Year is { } year ? $"{Title} ({year})" : Title;
}

/// <summary> What one read of a user's history on a source gave. </summary>
/// <param name="ServerId"> The source server's identity (Plex machine identifier, Jellyfin server id). </param>
/// <param name="Roots"> The source's video library folders, as it sees them (for path matching). </param>
/// <param name="Titles"> The user's watched and in-progress movies and episodes. </param>
public sealed record SourceHistory(string ServerId, IReadOnlyList<string> Roots, IReadOnlyList<SourceTitle> Titles);

/// <summary> A source title and the Snacks movies or episodes it matched (several: a multi-episode file). </summary>
/// <param name="Title"> The source title. </param>
/// <param name="ItemIds"> Catalog item ids (movies or episodes); empty when unmatched. </param>
/// <param name="FileId"> The Snacks version it matched by file, when it did. </param>
public sealed record MatchedTitle(SourceTitle Title, IReadOnlyList<int> ItemIds, int? FileId);

/// <summary> Unreadable source: the connection is missing, refused, or answered with something else. </summary>
public sealed class WatchSourceException : Exception
{
    /// <summary> Creates the exception (the message is shown to the administrator; it never carries a token). </summary>
    /// <param name="message"> What went wrong. </param>
    /// <param name="inner"> The cause. </param>
    public WatchSourceException(string message, Exception? inner = null) : base(message, inner) { }
}
