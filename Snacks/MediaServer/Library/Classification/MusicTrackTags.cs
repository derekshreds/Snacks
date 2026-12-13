using System.Globalization;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Library.Identity;
using Snacks.Models;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     The music tags of one probed audio file, cleaned and typed (album artist, album,
///     disc, track, title, MBIDs, TCMP). Built by <see cref="FromProbe"/> or directly in tests.
///     Values are trimmed, control characters removed and capped at 500 characters; numbers are
///     parsed leniently (<c>"3/12"</c>, <c>"03"</c>) and out-of-range values dropped.
/// </summary>
public sealed partial record MusicTrackTags
{
    /// <summary> Track title. </summary>
    public string? Title { get; init; }

    /// <summary>
    ///     Track performers, in tag order. FFmpeg joins repeated Vorbis <c>ARTIST</c> fields with
    ///     <c>;</c>; each becomes one entry. Featured artists inside one value stay in it
    ///     (<see cref="MusicFolderClassifier"/> splits them for <c>TrackArtist</c>).
    /// </summary>
    public IReadOnlyList<string> Artists { get; init; } = [];

    /// <summary> The display credit when a separate ARTISTS list supplies the individual names. </summary>
    public string? ArtistCredit { get; init; }

    /// <summary> Album artists, in tag order (usually one). </summary>
    public IReadOnlyList<string> AlbumArtists { get; init; } = [];

    /// <summary> Album title. </summary>
    public string? Album { get; init; }

    /// <summary> Disc number (≥ 1). </summary>
    public int? Disc { get; init; }

    /// <summary> Total discs, from <c>disc</c>'s <c>"1/2"</c> form or <c>DISCTOTAL</c>/<c>TOTALDISCS</c>. </summary>
    public int? DiscTotal { get; init; }

    /// <summary> Track number (≥ 1). </summary>
    public int? Track { get; init; }

    /// <summary> Total tracks, from <c>track</c>'s <c>"3/12"</c> form or <c>TRACKTOTAL</c>/<c>TOTALTRACKS</c>. </summary>
    public int? TrackTotal { get; init; }

    /// <summary> Release year (first four-digit year of <c>date</c>, else <c>year</c>). </summary>
    public int? Year { get; init; }

    /// <summary> Genres as tagged, split on <c>;</c>, <c>|</c> and NUL. </summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary> Compilation flag (ID3 <c>TCMP</c>, MP4 <c>cpil</c>, Vorbis <c>COMPILATION</c>); <see langword="null"/> when absent. </summary>
    public bool? Compilation { get; init; }

    /// <summary> MusicBrainz release id (lower-case UUID). </summary>
    public string? MusicBrainzReleaseId { get; init; }

    /// <summary> MusicBrainz release-group id (lower-case UUID). </summary>
    public string? MusicBrainzReleaseGroupId { get; init; }

    /// <summary> MusicBrainz recording id (Picard's <c>MUSICBRAINZ_TRACKID</c>). </summary>
    public string? MusicBrainzRecordingId { get; init; }

    /// <summary> MusicBrainz track-artist ids, aligned with <see cref="Artists"/> when the counts match. </summary>
    public IReadOnlyList<string> MusicBrainzArtistIds { get; init; } = [];

    /// <summary> MusicBrainz album-artist ids, aligned with <see cref="AlbumArtists"/> when the counts match. </summary>
    public IReadOnlyList<string> MusicBrainzAlbumArtistIds { get; init; } = [];

    /// <summary> The file has an embedded picture stream (<c>disposition.attached_pic</c>). </summary>
    public bool HasEmbeddedCover { get; init; }

    /// <summary> <see langword="true"/> when no identifying tag is present (title, artist, album, numbers, MBIDs). </summary>
    public bool IsEmpty => Title is null && Artists.Count == 0 && AlbumArtists.Count == 0 && Album is null
                           && Disc is null && Track is null && MusicBrainzReleaseId is null && MusicBrainzRecordingId is null;

    /******************************************************************
     *  ProbeResult mapping
     ******************************************************************/

    [GeneratedRegex(@"(?<![\d])(?<year>\d{4})(?![\d])")]
    private static partial Regex FourDigits();

    /// <summary>
    ///     Maps an ffprobe result. Returns <see langword="null"/> when the probe found no audio stream
    ///     (a failed or empty probe must never be stored as tags).
    ///     <para>
    ///     Each field is taken from the container (<c>format.tags</c>) first, else from the first audio
    ///     stream: Ogg Vorbis/Opus carry every tag on the stream and leave <c>format.tags</c> empty.
    ///     FFmpeg reports FLAC <c>TRACKNUMBER</c>/<c>DISCNUMBER</c>/<c>ALBUMARTIST</c> as
    ///     <c>track</c>/<c>disc</c>/<c>album_artist</c>, ID3 <c>TYER</c> as <c>date</c>, and repeated
    ///     fields <c>;</c>-joined (<c>track: "3/12;4"</c>) — the first value wins for numbers.
    ///     </para>
    /// </summary>
    /// <param name="probe"> The probe result, or <see langword="null"/>. </param>
    public static MusicTrackTags? FromProbe(ProbeResult? probe)
    {
        if (probe?.Streams == null) return null;
        var audio = probe.Streams.FirstOrDefault(stream => string.Equals(stream.CodecType, "audio", StringComparison.OrdinalIgnoreCase));
        if (audio == null) return null;

        var sources = new[] { probe.Format?.Tags, audio.Tags }.Where(tags => tags != null).Cast<Tags>().ToArray();
        string? Pick(Func<Tags, string?> selector)
        {
            foreach (var tags in sources)
            {
                var value = Clean(selector(tags));
                if (value != null) return value;
            }
            return null;
        }

        var (track, trackTotalInline) = ParseNumberPair(Pick(t => t.Track) ?? Pick(t => t.TrackNumber));
        var (disc, discTotalInline) = ParseNumberPair(Pick(t => t.Disc) ?? Pick(t => t.DiscNumber));
        var date = Pick(t => t.Date) ?? Pick(t => t.Year);
        var credit = SplitValues(Pick(t => t.Artist));
        var performers = SplitValues(Pick(t => t.Artists));
        var albumArtists = SplitValues(Pick(t => t.AlbumArtists) ?? Pick(t => t.AlbumArtistsAlternate));
        var albumCredit = SplitValues(Pick(t => t.AlbumArtist) ?? Pick(t => t.AlbumArtistAlternate));
        var usePerformers = performers.Count > 1 || credit.Count == 0;

        return new MusicTrackTags
        {
            Title = FirstValue(Pick(t => t.Title)),
            Artists = usePerformers ? performers : credit,
            ArtistCredit = usePerformers && credit.Count > 0 ? string.Join(", ", credit) : null,
            AlbumArtists = albumArtists.Count > 1 || albumCredit.Count == 0 ? albumArtists : albumCredit,
            Album = FirstValue(Pick(t => t.Album)),
            Track = track,
            TrackTotal = trackTotalInline ?? ParseNumber(Pick(t => t.TrackTotal) ?? Pick(t => t.TotalTracks)),
            Disc = disc,
            DiscTotal = discTotalInline ?? ParseNumber(Pick(t => t.DiscTotal) ?? Pick(t => t.TotalDiscs)),
            Year = ParseYear(date),
            Genres = SplitValues(Pick(t => t.Genre), splitSlash: false, extraSeparators: ['|', '\0']),
            Compilation = ParseFlag(Pick(t => t.Compilation)),
            MusicBrainzReleaseId = FirstMusicBrainzId(Pick(t => t.MusicBrainzAlbumId) ?? Pick(t => t.MusicBrainzAlbumIdSpaced)),
            MusicBrainzReleaseGroupId = FirstMusicBrainzId(Pick(t => t.MusicBrainzReleaseGroupId) ?? Pick(t => t.MusicBrainzReleaseGroupIdSpaced)),
            MusicBrainzRecordingId = FirstMusicBrainzId(Pick(t => t.MusicBrainzTrackId) ?? Pick(t => t.MusicBrainzTrackIdSpaced)),
            MusicBrainzArtistIds = MusicBrainzIds(Pick(t => t.MusicBrainzArtistId) ?? Pick(t => t.MusicBrainzArtistIdSpaced)),
            MusicBrainzAlbumArtistIds = MusicBrainzIds(Pick(t => t.MusicBrainzAlbumArtistId) ?? Pick(t => t.MusicBrainzAlbumArtistIdSpaced)),
            HasEmbeddedCover = probe.Streams.Any(stream => stream.Disposition?.AttachedPic == 1),
        };
    }

    /******************************************************************
     *  Value parsing (public for the folder classifier and tests)
     ******************************************************************/

    /// <summary> Trims, drops control characters and caps at 500 characters; <see langword="null"/> when blank. </summary>
    /// <param name="value"> Raw tag value. </param>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(character => character == '\0' || !char.IsControl(character)).Take(500).ToArray()).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary> First number of <c>"3"</c>, <c>"03/12"</c>, <c>"3/12;4"</c>, in 1–9999; else <see langword="null"/>. </summary>
    /// <param name="value"> Raw tag value. </param>
    public static int? ParseNumber(string? value) => ParseNumberPair(value).Number;

    /// <summary> <c>"3/12"</c> → (3, 12); repeated values (<c>"3/12;4"</c>) use the first. </summary>
    /// <param name="value"> Raw tag value. </param>
    public static (int? Number, int? Total) ParseNumberPair(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, null);
        var first = value.Split([';', '\0'], 2)[0];
        var parts = first.Split('/', 2);
        return (InRange(parts[0]), parts.Length > 1 ? InRange(parts[1]) : null);

        static int? InRange(string text)
            => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 9999 ? number : null;
    }

    /// <summary> First four-digit year in 1000–2999 (<c>"2019-05-03"</c>, <c>"2019"</c>, <c>"03.05.2019"</c>). </summary>
    /// <param name="value"> Raw <c>date</c>/<c>year</c> tag. </param>
    public static int? ParseYear(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        foreach (Match match in FourDigits().Matches(value))
        {
            var year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
            if (year is >= 1000 and <= 2999) return year;
        }
        return null;
    }

    /// <summary> <c>1</c>/<c>true</c>/<c>yes</c> → true, <c>0</c>/<c>false</c>/<c>no</c> → false, else <see langword="null"/>. </summary>
    /// <param name="value"> Raw flag tag. </param>
    public static bool? ParseFlag(string? value)
    {
        var first = value?.Split([';', '\0'], 2)[0].Trim().ToLowerInvariant();
        return first switch
        {
            "1" or "true" or "yes" => true,
            "0" or "false" or "no" => false,
            _ => null,
        };
    }

    /// <summary> Splits a multi-valued tag on <c>;</c> (FFmpeg's join for repeated fields) and NUL; blanks and duplicates removed. </summary>
    /// <param name="value"> Raw tag value. </param>
    /// <param name="splitSlash"> Also split on <c>/</c> (ID3v2.3 multi-value separator for ids). </param>
    /// <param name="extraSeparators"> Additional separators. </param>
    public static IReadOnlyList<string> SplitValues(string? value, bool splitSlash = false, char[]? extraSeparators = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var separators = new List<char> { ';', '\0' };
        if (splitSlash) separators.Add('/');
        if (extraSeparators != null) separators.AddRange(extraSeparators);
        return value.Split(separators.ToArray(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Clean).Where(part => part != null).Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
    }

    private static string? FirstValue(string? value)
    {
        if (value == null) return null;
        var first = value.Split('\0', 2)[0];
        return Clean(first);
    }

    private static IReadOnlyList<string> MusicBrainzIds(string? value)
        => SplitValues(value, splitSlash: true).Select(IdentityKeys.NormalizeMusicBrainzId).Where(id => id != null).Cast<string>().ToArray();

    private static string? FirstMusicBrainzId(string? value) => MusicBrainzIds(value).FirstOrDefault();
}
