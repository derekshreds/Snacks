using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.Identity;

/// <summary>
///     Root <see cref="CatalogItem.IdentityKey"/> construction. Keys never embed a
///     database id, so they are reproducible from a path or tags alone; <see cref="CatalogItem.Id"/>
///     stays the identity and the key is only the mutable lookup used to find an existing root.
///     <para>
///     Forms (all lower-case ASCII; <c>{sha1}</c> = 40 lower-case hex of SHA-1 over the UTF-8 bytes
///     of the documented input, fields joined with <c>|</c>, a missing year written as the empty string):
///     </para>
///     <list type="table">
///         <item><term><c>movie:tmdb:{id}</c></term><description>TMDB-bound movie.</description></item>
///         <item><term><c>movie:local:{sha1(normalizedTitle|year)}</c></term><description>Unmatched movie.</description></item>
///         <item><term><c>…:part:{n}</c></term><description>Suffix on either movie form for one stacked part (cd1/part2 …): each part is its own item and must never collide with the other parts.</description></item>
///         <item><term><c>show:tmdb:{id}</c></term><description>TMDB-bound show.</description></item>
///         <item><term><c>show:local:{sha1(normalizedSeriesTitle|year)}</c></term><description>Unmatched show; title and year parsed from the series folder (or the file-name prefix when there is no series folder).</description></item>
///         <item><term><c>artist:mb:{mbid}</c></term><description>Artist with a MusicBrainz artist id.</description></item>
///         <item><term><c>artist:name:{sha1(normalizedName)}</c></term><description>Artist by name; "Various Artists" always uses this form (<see cref="VariousArtists"/>).</description></item>
///         <item><term><c>album:mb:{releaseId}</c></term><description>Album with a MusicBrainz release id.</description></item>
///         <item><term><c>album:{sha1(albumArtistKey|normalizedAlbum|year)}</c></term><description>Untagged album.</description></item>
///     </list>
///     <para>
///     Normalization is <see cref="TitleNormalizer.Normalize"/>. Changing it, or any hash input
///     above, changes persisted keys and therefore needs a deliberate re-key step.
///     </para>
/// </summary>
public static partial class IdentityKeys
{
    /// <summary> Display name of the compilation pseudo-artist. </summary>
    public const string VariousArtistsName = "Various Artists";

    /// <summary> MusicBrainz's special-purpose "Various Artists" artist id. </summary>
    public const string VariousArtistsMusicBrainzId = "89ad4ac3-39f7-470e-963a-56509c546377";

    // Declared before VariousArtists: static initializers run in textual order.
    private static readonly HashSet<string> VariousArtistNames = new(StringComparer.Ordinal)
    {
        "various artists", "various", "va", "v a", "various artist", "varios artistas", "verschiedene interpreten", "artistes divers",
    };

    /// <summary> Key of the single "Various Artists" artist (by name, whatever the tags say). </summary>
    public static string VariousArtists { get; } = ArtistName(VariousArtistsName);

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex MusicBrainzIdPattern();

    /******************************************************************
     *  Movies & shows
     ******************************************************************/

    /// <summary> <c>movie:tmdb:{id}</c>, plus <c>:part:{n}</c> for a stacked part. </summary>
    /// <param name="tmdbId"> TMDB movie id (&gt; 0). </param>
    /// <param name="part"> Stacked-part number, or <see langword="null"/>. </param>
    public static string MovieTmdb(int tmdbId, int? part = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tmdbId);
        return WithPart($"movie:tmdb:{tmdbId.ToString(CultureInfo.InvariantCulture)}", part);
    }

    /// <summary> <c>movie:local:{sha1(normalizedTitle|year)}</c>, plus <c>:part:{n}</c> for a stacked part. </summary>
    /// <param name="title"> Movie title (display form; normalized here). </param>
    /// <param name="year"> Release year, if known. </param>
    /// <param name="part"> Stacked-part number, or <see langword="null"/>. </param>
    public static string MovieLocal(string title, int? year, int? part = null)
        => WithPart("movie:local:" + Sha1(TitleNormalizer.Normalize(title), YearText(year)), part);

    /// <summary> <c>show:tmdb:{id}</c>. </summary>
    /// <param name="tmdbId"> TMDB TV id (&gt; 0). </param>
    public static string ShowTmdb(int tmdbId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tmdbId);
        return $"show:tmdb:{tmdbId.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary> <c>show:local:{sha1(normalizedSeriesTitle|year)}</c>. </summary>
    /// <param name="seriesTitle"> Series title as parsed from the series folder (normalized here). </param>
    /// <param name="year"> Series year from the folder name, if any. </param>
    public static string ShowLocal(string seriesTitle, int? year)
        => "show:local:" + Sha1(TitleNormalizer.Normalize(seriesTitle), YearText(year));

    /******************************************************************
     *  Music
     ******************************************************************/

    /// <summary> <c>artist:mb:{mbid}</c>; the Various Artists MBID maps to <see cref="VariousArtists"/>. </summary>
    /// <param name="musicBrainzArtistId"> MusicBrainz artist id (any case). </param>
    /// <exception cref="ArgumentException"> The id is not a MusicBrainz UUID. </exception>
    public static string ArtistMusicBrainz(string musicBrainzArtistId)
    {
        var id = NormalizeMusicBrainzId(musicBrainzArtistId)
                 ?? throw new ArgumentException("Not a MusicBrainz id.", nameof(musicBrainzArtistId));
        return id == VariousArtistsMusicBrainzId ? VariousArtists : "artist:mb:" + id;
    }

    /// <summary> <c>artist:name:{sha1(normalizedName)}</c>; any "Various Artists" spelling maps to <see cref="VariousArtists"/>. </summary>
    /// <param name="name"> Artist name as tagged. </param>
    public static string ArtistName(string name)
    {
        var normalized = TitleNormalizer.Normalize(name);
        if (VariousArtistNames.Contains(normalized)) normalized = "various artists";
        return "artist:name:" + Sha1(normalized);
    }

    /// <summary>
    ///     The artist key for a name and optional MusicBrainz id: <c>artist:mb:…</c> when the id is
    ///     valid, else <c>artist:name:…</c>.
    /// </summary>
    /// <param name="name"> Artist name. </param>
    /// <param name="musicBrainzArtistId"> MusicBrainz artist id, if tagged. </param>
    public static string Artist(string name, string? musicBrainzArtistId)
    {
        if (IsVariousArtists(name)) return VariousArtists;
        var id = NormalizeMusicBrainzId(musicBrainzArtistId);
        return id != null ? ArtistMusicBrainz(id) : ArtistName(name);
    }

    /// <summary> <c>album:mb:{releaseId}</c>. </summary>
    /// <param name="musicBrainzReleaseId"> MusicBrainz release ("album") id. </param>
    /// <exception cref="ArgumentException"> The id is not a MusicBrainz UUID. </exception>
    public static string AlbumMusicBrainz(string musicBrainzReleaseId)
    {
        var id = NormalizeMusicBrainzId(musicBrainzReleaseId)
                 ?? throw new ArgumentException("Not a MusicBrainz id.", nameof(musicBrainzReleaseId));
        return "album:mb:" + id;
    }

    /// <summary> <c>album:{sha1(albumArtistKey|normalizedAlbum|year)}</c>. </summary>
    /// <param name="albumArtistKey"> The album artist's key (<see cref="Artist"/>), used verbatim. </param>
    /// <param name="album"> Album title (normalized here). </param>
    /// <param name="year"> Album year, if known. </param>
    public static string AlbumLocal(string albumArtistKey, string album, int? year)
    {
        ArgumentException.ThrowIfNullOrEmpty(albumArtistKey);
        return "album:" + Sha1(albumArtistKey, TitleNormalizer.Normalize(album), YearText(year));
    }

    /// <summary> <see langword="true"/> for a "Various Artists" spelling (<c>Various Artists</c>, <c>VA</c>, <c>V.A.</c>, …). </summary>
    /// <param name="name"> Artist name. </param>
    public static bool IsVariousArtists(string? name)
        => !string.IsNullOrWhiteSpace(name) && VariousArtistNames.Contains(TitleNormalizer.Normalize(name));

    /// <summary> Lower-cased MusicBrainz UUID, or <see langword="null"/> when <paramref name="value"/> is not one. </summary>
    /// <param name="value"> Tag value (surrounding whitespace allowed). </param>
    public static string? NormalizeMusicBrainzId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var id = value.Trim().ToLowerInvariant();
        return MusicBrainzIdPattern().IsMatch(id) ? id : null;
    }

    /******************************************************************
     *  Parsing and re-keying (used by the catalog matcher's local → tmdb flip)
     ******************************************************************/

    /// <summary> Splits a root key into its parts; <see langword="false"/> for an unknown form. </summary>
    /// <param name="key"> A key produced by this class. </param>
    /// <param name="parsed"> The parts. </param>
    public static bool TryParse(string? key, out ParsedIdentityKey parsed)
    {
        parsed = default!;
        if (string.IsNullOrEmpty(key)) return false;
        var segments = key.Split(':');
        int? part = null;
        if (segments.Length >= 5 && segments[^2] == "part"
            && int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var partNumber) && partNumber > 0)
        {
            part = partNumber;
            segments = segments[..^2];
        }

        CatalogItemType type;
        switch (segments[0])
        {
            case "movie": type = CatalogItemType.Movie; break;
            case "show": type = CatalogItemType.Show; break;
            case "artist": type = CatalogItemType.Artist; break;
            case "album": type = CatalogItemType.Album; break;
            default: return false;
        }
        if (part != null && type != CatalogItemType.Movie) return false;

        if (type == CatalogItemType.Album && segments.Length == 2 && IsSha1(segments[1]))
        {
            parsed = new ParsedIdentityKey(type, IdentityKeyScheme.Local, segments[1], null);
            return true;
        }
        if (segments.Length != 3 || segments[2].Length == 0) return false;
        var scheme = (type, segments[1]) switch
        {
            (CatalogItemType.Movie or CatalogItemType.Show, "tmdb") => IdentityKeyScheme.Tmdb,
            (CatalogItemType.Movie or CatalogItemType.Show, "local") => IdentityKeyScheme.Local,
            (CatalogItemType.Artist or CatalogItemType.Album, "mb") => IdentityKeyScheme.MusicBrainz,
            (CatalogItemType.Artist, "name") => IdentityKeyScheme.Name,
            _ => (IdentityKeyScheme?)null,
        };
        if (scheme == null) return false;
        parsed = new ParsedIdentityKey(type, scheme.Value, segments[2], part);
        return true;
    }

    /// <summary>
    ///     The TMDB form of a movie/show key, keeping a stacked-part suffix:
    ///     <c>movie:local:…:part:2</c> + 603 → <c>movie:tmdb:603:part:2</c>.
    /// </summary>
    /// <param name="key"> Current movie or show key (local or tmdb). </param>
    /// <param name="tmdbId"> The TMDB id to bind. </param>
    /// <exception cref="ArgumentException"> <paramref name="key"/> is not a movie or show key. </exception>
    public static string WithTmdb(string key, int tmdbId)
    {
        if (!TryParse(key, out var parsed) || parsed.Type is not (CatalogItemType.Movie or CatalogItemType.Show))
            throw new ArgumentException($"Not a movie or show identity key: '{key}'.", nameof(key));
        return parsed.Type == CatalogItemType.Movie ? MovieTmdb(tmdbId, parsed.Part) : ShowTmdb(tmdbId);
    }

    /******************************************************************
     *  Hashing
     ******************************************************************/

    /// <summary> 40 lower-case hex of SHA-1 over the UTF-8 bytes of <paramref name="fields"/> joined with <c>|</c>. </summary>
    /// <param name="fields"> Hash input fields (already normalized). </param>
    public static string Sha1(params string[] fields)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join('|', fields)))).ToLowerInvariant();

    private static string YearText(int? year) => year?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static string WithPart(string key, int? part)
    {
        if (part == null) return key;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(part.Value);
        return key + ":part:" + part.Value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsSha1(string value) => value.Length == 40 && value.All(character => char.IsAsciiHexDigitLower(character) || char.IsAsciiDigit(character));
}

/// <summary> Namespace of an identity key's value. </summary>
public enum IdentityKeyScheme
{
    /// <summary> TMDB id (<c>movie:tmdb:…</c>, <c>show:tmdb:…</c>). </summary>
    Tmdb,

    /// <summary> Local hash (<c>movie:local:…</c>, <c>show:local:…</c>, <c>album:{sha1}</c>). </summary>
    Local,

    /// <summary> MusicBrainz id (<c>artist:mb:…</c>, <c>album:mb:…</c>). </summary>
    MusicBrainz,

    /// <summary> Name hash (<c>artist:name:…</c>). </summary>
    Name,
}

/// <summary> A parsed root identity key (<see cref="IdentityKeys.TryParse"/>). </summary>
/// <param name="Type"> Root item type (movie, show, artist, album). </param>
/// <param name="Scheme"> Where the value comes from. </param>
/// <param name="Value"> TMDB id, hash or MusicBrainz id, as written in the key. </param>
/// <param name="Part"> Stacked-part number for <c>…:part:{n}</c> movie keys. </param>
public sealed record ParsedIdentityKey(CatalogItemType Type, IdentityKeyScheme Scheme, string Value, int? Part)
{
    /// <summary> TMDB id when <see cref="Scheme"/> is <see cref="IdentityKeyScheme.Tmdb"/>. </summary>
    public int? TmdbId => Scheme == IdentityKeyScheme.Tmdb
                          && int.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}

/******************************************************************
 *  Child identities. Children
 *  never carry an IdentityKey: they are found under their parent.
 ******************************************************************/

/// <summary>
///     A season under its show: <c>UNIQUE(ParentId, Index) WHERE Type='season'</c>.
///     Season 0 holds specials and unnumbered episodes.
/// </summary>
/// <param name="Index"> Season number. </param>
public sealed record SeasonIdentity(int Index);

/// <summary>
///     An episode under its show: <c>UNIQUE(GrandparentId, ParentIndex, Index) WHERE Type='episode'</c>
///     with <c>ParentIndex = Season</c> and <c>Index = Number</c>. A multi-episode file maps to one
///     identity per covered number.
/// </summary>
/// <param name="Season"> Season number (0 for specials/unnumbered). </param>
/// <param name="Number">
///     Episode number, or <see langword="null"/> for an unnumbered special. SQLite treats NULL
///     indexes as distinct, so the writer must find unnumbered episodes by
///     (<see cref="Season"/>, <see cref="NormalizedTitle"/>) in code.
/// </param>
/// <param name="NormalizedTitle"> Key for unnumbered episodes (<see cref="TitleNormalizer.Normalize"/> of the episode title); <see langword="null"/> when numbered. </param>
public sealed record EpisodeIdentity(int Season, int? Number, string? NormalizedTitle);

/// <summary>
///     A track under its album: <c>UNIQUE(ParentId, ParentIndex, Index, NormalizedTitle) WHERE Type='track'</c>
///     with <c>ParentIndex = Disc</c>, <c>Index = Number</c>. Resolution order for the writer:
///     an existing track with the same <see cref="MusicBrainzRecordingId"/>, else
///     (<see cref="Disc"/>, <see cref="Number"/>, <see cref="NormalizedTitle"/>). A <c>[snacks]</c>
///     re-encode carries the same tags/file-name numbers, so it resolves to the same track (a version).
/// </summary>
/// <param name="Disc"> Disc number (1 when untagged and not in a disc folder). </param>
/// <param name="Number"> Track number, or <see langword="null"/> when neither tags nor file name carry one. </param>
/// <param name="NormalizedTitle"> Normalized track title (tiebreak; never empty — falls back to the file base name). </param>
/// <param name="MusicBrainzRecordingId"> MusicBrainz recording id (lower-case), if tagged. </param>
public sealed record TrackIdentity(int Disc, int? Number, string NormalizedTitle, string? MusicBrainzRecordingId);
