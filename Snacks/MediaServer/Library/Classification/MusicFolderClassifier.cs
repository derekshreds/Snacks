using System.Globalization;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Library.Classification;

/******************************************************************
 *  Inputs
 ******************************************************************/

/// <summary> One probed audio file of a disc-root folder. </summary>
/// <param name="Path"> Absolute file path (in the disc root or one of its disc sub-folders). </param>
/// <param name="Tags"> Tags from <see cref="MusicTrackTags.FromProbe"/>; <see langword="null"/> or empty → folder/file-name fallbacks. </param>
/// <param name="DurationSeconds"> Probed duration, passed through. </param>
public sealed record MusicTrackInput(string Path, MusicTrackTags? Tags, double? DurationSeconds = null);

/******************************************************************
 *  Outputs
 ******************************************************************/

/// <summary> An artist as named by tags or folders, with its identity keys. </summary>
/// <param name="Name"> Display name. </param>
/// <param name="MusicBrainzId"> MusicBrainz artist id, if tagged. </param>
public sealed record MusicArtistRef(string Name, string? MusicBrainzId)
{
    /// <summary> Preferred root key: <c>artist:mb:…</c> when tagged, else <c>artist:name:…</c> (<see cref="IdentityKeys.Artist"/>). </summary>
    public string Key => IdentityKeys.Artist(Name, MusicBrainzId);

    /// <summary>
    ///     Name key (<c>artist:name:…</c>), also for MB-tagged artists: the writer looks it up second so an
    ///     artist first seen untagged is re-keyed to <c>artist:mb:…</c> instead of duplicated.
    /// </summary>
    public string NameKey => IdentityKeys.ArtistName(Name);

    /// <summary> The compilation pseudo-artist. </summary>
    public bool IsVariousArtists => Key == IdentityKeys.VariousArtists;

    /// <summary> "Various Artists". </summary>
    public static MusicArtistRef VariousArtists { get; } = new(IdentityKeys.VariousArtistsName, null);

    /// <summary> Placeholder when neither tags nor folders name an artist. </summary>
    public static MusicArtistRef Unknown { get; } = new(MusicFolderClassifier.UnknownArtistName, null);
}

/// <summary> Where an album's title came from. </summary>
public enum MusicAlbumSource
{
    /// <summary> The <c>album</c> tag. </summary>
    Tags,

    /// <summary> The disc-root folder name (no album tag on any track). </summary>
    Folder,
}

/// <summary> Origin of a cover candidate. </summary>
public enum CoverArtSource
{
    /// <summary> An image file in the album folder (or a disc sub-folder). </summary>
    FolderImage,

    /// <summary> A picture embedded in a track (<c>attached_pic</c>); <see cref="CoverArtCandidate.Path"/> is the track. </summary>
    EmbeddedPicture,
}

/// <summary> One cover-art candidate for the catalog's artwork ingest, best first. </summary>
/// <param name="Source"> Folder image or embedded picture. </param>
/// <param name="Path"> The image file, or for an embedded picture the track that carries it. </param>
/// <param name="Rank"> 0 = best; candidates are returned sorted by rank. </param>
public sealed record CoverArtCandidate(CoverArtSource Source, string Path, int Rank);

/// <summary> One track of a classified album. Several tracks with the same <see cref="Identity"/> are versions of one track (e.g. a <c>[snacks]</c> output). </summary>
public sealed record MusicTrackClassification
{
    /// <summary> The audio file. </summary>
    public required string Path { get; init; }

    /// <summary> Display title (tag, else parsed from the file name). </summary>
    public required string Title { get; init; }

    /// <summary> Display performer (<c>CatalogItem.ArtistName</c>): the track artist(s), else the album artist. </summary>
    public required string ArtistName { get; init; }

    /// <summary> Artists for <c>TrackArtist</c> links: every tagged performer plus featured artists, in order. </summary>
    public required IReadOnlyList<MusicArtistRef> Artists { get; init; }

    /// <summary> Disc number (tag → disc sub-folder → <c>1-03</c> file name → 1). </summary>
    public int Disc { get; init; } = 1;

    /// <summary> Track number (tag → file name), if any. </summary>
    public int? Number { get; init; }

    /// <summary> MusicBrainz recording id, if tagged. </summary>
    public string? MusicBrainzRecordingId { get; init; }

    /// <summary> Probed duration, passed through. </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> The file name carries the transcoder's <c>[snacks]</c> tag. </summary>
    public bool IsSnacksOutput { get; init; }

    /// <summary> Child identity under the album (<see cref="TrackIdentity"/>). </summary>
    public required TrackIdentity Identity { get; init; }
}

/// <summary> One album found in a disc-root folder. </summary>
public sealed record MusicAlbumClassification
{
    /// <summary> Display title. </summary>
    public required string Title { get; init; }

    /// <summary> <see cref="TitleNormalizer.Normalize"/> of <see cref="Title"/>. </summary>
    public string NormalizedTitle => TitleNormalizer.Normalize(Title);

    /// <summary> <see cref="TitleNormalizer.SortTitle"/> of <see cref="Title"/>. </summary>
    public string SortTitle => TitleNormalizer.SortTitle(Title);

    /// <summary> Album artist ("Various Artists" for compilations). </summary>
    public required MusicArtistRef AlbumArtist { get; init; }

    /// <summary> Compilation: a <c>TCMP</c>/<c>cpil</c> flag, a "Various Artists" album artist, or differing track artists without an album-artist tag. </summary>
    public bool IsCompilation { get; init; }

    /// <summary> Album year (most common track year; ties → earliest). </summary>
    public int? Year { get; init; }

    /// <summary> MusicBrainz release id shared by the album's tagged tracks. </summary>
    public string? MusicBrainzReleaseId { get; init; }

    /// <summary> MusicBrainz release-group id, if tagged. </summary>
    public string? MusicBrainzReleaseGroupId { get; init; }

    /// <summary> Genres across the tracks, most common first. </summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary> Number of discs (largest of the disc-total tag and the distinct disc numbers). </summary>
    public int DiscCount { get; init; } = 1;

    /// <summary> Where <see cref="Title"/> came from. </summary>
    public MusicAlbumSource TitleSource { get; init; }

    /// <summary>
    ///     Root key: <c>album:mb:{releaseId}</c> when the tracks share a release id, else
    ///     <c>album:{sha1(albumArtistKey|normalizedAlbum|year)}</c> with the album artist's preferred
    ///     <see cref="MusicArtistRef.Key"/>.
    /// </summary>
    public required string IdentityKey { get; init; }

    /// <summary>
    ///     The key this album would have with no MusicBrainz tags at all:
    ///     <c>album:{sha1(albumArtist.NameKey|normalizedAlbum|year)}</c>. Equal to <see cref="IdentityKey"/>
    ///     for untagged albums. The writer looks it up second, so an album first scanned untagged is
    ///     re-keyed to <c>album:mb:…</c> (merging on collision) instead of duplicated.
    /// </summary>
    public required string LocalIdentityKey { get; init; }

    /// <summary> Tracks ordered by disc, number, title, path. </summary>
    public required IReadOnlyList<MusicTrackClassification> Tracks { get; init; }

    /// <summary> Cover candidates, best first (folder images only when the folder holds this one album). </summary>
    public IReadOnlyList<CoverArtCandidate> CoverCandidates { get; init; } = [];
}

/// <summary> Result of <see cref="MusicFolderClassifier.ClassifyMusicFolder"/>. </summary>
/// <param name="DiscRoot"> The disc-root folder, as given. </param>
/// <param name="Albums"> Albums found, ordered by album artist and title. </param>
public sealed record MusicFolderClassification(string DiscRoot, IReadOnlyList<MusicAlbumClassification> Albums);

/******************************************************************
 *  Classifier
 ******************************************************************/

/// <summary>
///     Folder-level music classification. The scanner groups audio
///     files by <see cref="GetDiscRoot"/> and calls <see cref="ClassifyMusicFolder"/> once per disc root
///     after every track in it has been probed, because compilation detection needs the whole folder.
///     Pure and deterministic.
///     <list type="number">
///         <item>Tracks are grouped by normalized <c>album</c> tag; untagged tracks join the folder's only
///         tagged album, else form an album named after the folder. A group whose tracks carry different
///         MusicBrainz release ids is split by release id.</item>
///         <item>Album artist: "Various Artists" when any track has the compilation flag or a VA
///         album-artist tag; else the most common <c>album_artist</c> tag; else the track artist when all
///         tracks agree (featured artists ignored); else — the album tag is shared but artists differ —
///         "Various Artists"; else the artist folder above the album folder; else "Unknown Artist".</item>
///         <item>Disc sub-folders (<c>Disc 1</c>, <c>CD2</c>) roll up into the disc root's album and supply
///         the disc number when the tag is missing.</item>
///         <item>Missing tags fall back to file names: <c>NN - Title</c>, <c>NN. Title</c>, <c>D-NN Title</c>,
///         <c>NN - Artist - Title</c>, with <c>[snacks]</c> stripped first; a tag-less <c>[snacks]</c> output
///         borrows the tags of its source in the same folder.</item>
///     </list>
/// </summary>
public static partial class MusicFolderClassifier
{
    /// <summary> Artist name used when nothing names one. </summary>
    public const string UnknownArtistName = "Unknown Artist";

    /// <summary> Album title used for loose untagged files directly in a library root. </summary>
    public const string UnknownAlbumName = "Unknown Album";

    /******************************************************************
     *  Patterns
     ******************************************************************/

    /// <summary> Disc sub-folder: <c>Disc 1</c>, <c>CD2</c>, <c>Disk 03</c>, <c>CD 1 - Live</c>. </summary>
    [GeneratedRegex(@"^(?:cd|disc|disk)[ ._-]*(?<disc>\d{1,2})(?:(?:[ ._-]+|\s*[(\[]).*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscFolder();

    /// <summary> <c>1-03 Title</c> / <c>2.05 - Title</c>: disc and track. </summary>
    [GeneratedRegex(@"^(?<disc>\d)[-.](?<track>\d{2})(?:[ ._-]+(?<rest>.*))?$")]
    private static partial Regex DiscTrackName();

    /// <summary> <c>03 - Title</c>, <c>03. Title</c>, <c>03 Title</c>, <c>101 Title</c>. </summary>
    [GeneratedRegex(@"^(?<track>\d{1,3})(?:\s*[-._)]\s*|\s+)(?<rest>.*)$|^(?<track>\d{1,3})$")]
    private static partial Regex TrackName();

    /// <summary> Featured-artist separators inside one artist value. </summary>
    [GeneratedRegex(@"\s*(?:[(\[]\s*)?\b(?:feat\.?|ft\.|featuring)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Featuring();

    /// <summary> Album folder: <c>2019 - Album</c>, <c>[2019] Album</c>, <c>(2019) Album</c>. </summary>
    [GeneratedRegex(@"^(?:[(\[]\s*(?<year>\d{4})\s*[)\]]\s*[-–.]?\s*|(?<year>\d{4})\s*[-–.]\s+)(?<rest>.+)$")]
    private static partial Regex LeadingYear();

    /// <summary> Album folder: <c>Album (2019)</c>, <c>Album [2019]</c>. </summary>
    [GeneratedRegex(@"^(?<rest>.+?)\s*[(\[]\s*(?<year>\d{4})\s*[)\]]$")]
    private static partial Regex TrailingYear();

    /// <summary> Release-format brackets in album folder names (<c>[FLAC]</c>, <c>(24-96)</c>, <c>[MP3 320]</c>, <c>(WEB)</c>). </summary>
    [GeneratedRegex(@"\s*[(\[](?:flac|alac|mp3|aac|ogg|opus|wav|lossless|hi-?res|web|cd|vinyl|24[- ]?bit|16[- ]?bit|v0|v2|320|256|\d{2}[-/ ]\d{2,3}(?:\s?k(?:hz)?)?)(?:[ ._-][^)\]]*)?[)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex FormatBrackets();

    private static readonly string[] CoverBaseNames = ["cover", "folder", "front", "album"];
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { "jpg", "jpeg", "png", "webp" };

    /******************************************************************
     *  Disc roots
     ******************************************************************/

    /// <summary> <see langword="true"/> for a disc sub-folder name (<c>Disc 1</c>, <c>CD2</c>, <c>Disk 03 - Bonus</c>). </summary>
    /// <param name="folderName"> One folder name. </param>
    /// <param name="disc"> The disc number. </param>
    public static bool TryParseDiscFolder(string? folderName, out int disc)
    {
        disc = 0;
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        var match = DiscFolder().Match(folderName.Trim());
        return match.Success && int.TryParse(match.Groups["disc"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out disc) && disc > 0;
    }

    /// <summary>
    ///     The folder an audio file is classified with: its directory, or the directory's parent when the
    ///     directory is a disc sub-folder (<c>Album/CD2/01.flac</c> → <c>Album</c>) and that parent is
    ///     still inside a library root. The scanner groups files by this value.
    /// </summary>
    /// <param name="path"> Absolute audio file path. </param>
    /// <param name="libraryRoots"> The library's root folders. </param>
    public static string GetDiscRoot(string path, IReadOnlyList<string> libraryRoots)
    {
        var relative = LibraryPaths.Relativize(path, libraryRoots);
        var directory = relative.Directory;
        if (relative.Folders.Count >= 2 && TryParseDiscFolder(relative.Folders[^1], out _))
            return LibraryPaths.GetDirectory(directory);
        if (relative.Root == null && relative.Folders.Count >= 1 && TryParseDiscFolder(relative.Folders[^1], out _))
            return LibraryPaths.GetDirectory(directory);
        return directory;
    }

    /******************************************************************
     *  Entry point
     ******************************************************************/

    /// <summary> Classifies every probed audio file of one disc-root folder into albums and tracks. </summary>
    /// <param name="discRoot"> The disc root (<see cref="GetDiscRoot"/>) shared by <paramref name="tracks"/>. </param>
    /// <param name="tracks"> Every audio file under the disc root (directly or in disc sub-folders), probed. </param>
    /// <param name="libraryRoots"> The library's root folders (for the artist-folder fallback). </param>
    /// <param name="folderFiles">
    ///     Other file paths (any type) directly in the disc root and its disc sub-folders, from the scan
    ///     listing; image files among them become cover candidates. Optional.
    /// </param>
    public static MusicFolderClassification ClassifyMusicFolder(
        string discRoot, IReadOnlyList<MusicTrackInput> tracks, IReadOnlyList<string> libraryRoots, IEnumerable<string>? folderFiles = null)
    {
        ArgumentNullException.ThrowIfNull(discRoot);
        ArgumentNullException.ThrowIfNull(tracks);
        libraryRoots ??= [];
        if (tracks.Count == 0) return new MusicFolderClassification(discRoot, []);

        var folder = DescribeFolder(discRoot, libraryRoots);
        var prepared = PrepareTracks(discRoot, tracks, folder);

        // 1. Group by album tag; untagged tracks join the single tagged album or form the folder album.
        var tagged = prepared.Where(track => track.AlbumTag != null)
                             .GroupBy(track => TitleNormalizer.Normalize(track.AlbumTag), StringComparer.Ordinal)
                             .Select(group => group.ToList())
                             .ToList();
        var untagged = prepared.Where(track => track.AlbumTag == null).ToList();
        if (untagged.Count > 0)
        {
            if (tagged.Count == 1) tagged[0].AddRange(untagged);
            else tagged.Add(untagged);
        }

        // 2. Split groups whose tracks name different MusicBrainz releases.
        var groups = tagged.SelectMany(SplitByRelease).ToList();

        var albums = groups.Select(group => BuildAlbum(group, folder)).ToList();

        // 3. Cover candidates: folder images only when the folder is one album.
        var images = FolderImages(discRoot, folderFiles);
        albums = albums.Select(album => album with { CoverCandidates = CoverCandidates(album, albums.Count == 1 ? images : [], prepared) }).ToList();

        return new MusicFolderClassification(discRoot, albums
            .OrderBy(album => album.AlbumArtist.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(album => album.NormalizedTitle, StringComparer.Ordinal)
            .ThenBy(album => album.IdentityKey, StringComparer.Ordinal)
            .ToList());
    }

    /******************************************************************
     *  Preparation
     ******************************************************************/

    private sealed record FolderInfo(string? AlbumTitle, int? AlbumYear, string? ArtistName);

    private sealed record PreparedTrack(
        MusicTrackInput Input, MusicTrackTags Tags, string? AlbumTag, int? FolderDisc,
        int? NameDisc, int? NameTrack, string? NameArtist, string NameTitle, bool IsSnacksOutput);

    /// <summary> Album/artist names from the folder layout (<c>Artist/Album (Year)/…</c>). </summary>
    private static FolderInfo DescribeFolder(string discRoot, IReadOnlyList<string> libraryRoots)
    {
        var relative = LibraryPaths.Relativize(LibraryPaths.IsWindowsStyle(discRoot) ? discRoot + "\\_" : discRoot + "/_", libraryRoots);
        var folders = relative.Folders;
        if (relative.Root != null && folders.Count == 0) return new FolderInfo(null, null, null); // loose files in the root

        var albumFolder = folders.Count > 0 ? folders[^1] : LibraryPaths.GetFileName(discRoot);
        string? artistFolder = folders.Count >= 2 ? folders[^2] : null;
        var (album, year) = ParseAlbumFolder(albumFolder);

        // "Artist - Album": strip a prefix naming the artist folder, or take it as the artist when there is none.
        var dash = album.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            var left = album[..dash].Trim();
            var right = album[(dash + 3)..].Trim();
            if (artistFolder == null || TitleNormalizer.Normalize(left) == TitleNormalizer.Normalize(artistFolder))
            {
                artistFolder ??= left;
                (album, year) = (ParseAlbumFolder(right).Title, year ?? ParseAlbumFolder(right).Year);
            }
        }
        return new FolderInfo(album.Length > 0 ? album : null, year, artistFolder);
    }

    /// <summary> <c>2019 - Album [FLAC]</c> → ("Album", 2019). </summary>
    private static (string Title, int? Year) ParseAlbumFolder(string name)
    {
        var text = FormatBrackets().Replace(name, "").Trim();
        int? year = null;
        if (LeadingYear().Match(text) is { Success: true } leading && IsYear(leading.Groups["year"].Value))
        {
            year = int.Parse(leading.Groups["year"].Value, CultureInfo.InvariantCulture);
            text = leading.Groups["rest"].Value.Trim();
        }
        else if (TrailingYear().Match(text) is { Success: true } trailing && IsYear(trailing.Groups["year"].Value))
        {
            year = int.Parse(trailing.Groups["year"].Value, CultureInfo.InvariantCulture);
            text = trailing.Groups["rest"].Value.Trim();
        }
        return (text.Trim(' ', '-', '–', '.', '_'), year);
    }

    private static bool IsYear(string text)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1000 and <= 2999;

    private static List<PreparedTrack> PrepareTracks(string discRoot, IReadOnlyList<MusicTrackInput> tracks, FolderInfo folder)
    {
        var discRootKey = PathKeys.Create(discRoot, caseInsensitive: true);
        var inputs = tracks.OrderBy(track => track.Path, StringComparer.Ordinal).ToList();

        // A tag-less [snacks] output borrows its source's tags (same directory, same tag-stripped base name).
        var bySource = inputs
            .Where(track => track.Tags is { IsEmpty: false } && !TranscoderTags.IsSnacksOutput(track.Path))
            .GroupBy(track => ContentKey(track.Path), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Tags!, StringComparer.Ordinal);

        var prepared = new List<PreparedTrack>(inputs.Count);
        foreach (var input in inputs)
        {
            var tags = input.Tags is { IsEmpty: false } ? input.Tags : null;
            var isOutput = TranscoderTags.IsSnacksOutput(input.Path);
            if (tags == null && isOutput && bySource.TryGetValue(ContentKey(input.Path), out var sourceTags))
                tags = sourceTags with { HasEmbeddedCover = input.Tags?.HasEmbeddedCover ?? false };
            tags ??= input.Tags ?? new MusicTrackTags();

            int? folderDisc = null;
            var directory = LibraryPaths.GetDirectory(input.Path);
            if (PathKeys.Create(directory, caseInsensitive: true) != discRootKey && TryParseDiscFolder(LibraryPaths.GetFileName(directory), out var disc))
                folderDisc = disc;

            var name = ParseTrackFileName(input.Path, folder.ArtistName);
            prepared.Add(new PreparedTrack(input, tags, tags.Album, folderDisc, name.Disc, name.Track, name.Artist, name.Title, isOutput));
        }
        return prepared;
    }

    private static string ContentKey(string path)
        => PathKeys.Create(LibraryPaths.GetDirectory(path), caseInsensitive: true) + "\n"
           + TitleNormalizer.Normalize(TranscoderTags.Strip(LibraryPaths.GetFileNameWithoutExtension(LibraryPaths.GetFileName(path))));

    /// <summary>
    ///     Track number / disc / artist / title from a file name (used when tags are missing). The
    ///     artist is recognised only as a prefix equal to the artist folder (<c>Artist - Title</c>) or in
    ///     <c>Artist - 03 - Title</c>; any other <c>A - B</c> stays in the title (it may be "Song - Live").
    /// </summary>
    /// <param name="path"> The audio file. </param>
    /// <param name="artistFolder"> Artist folder name, stripped when it prefixes the title. </param>
    public static (int? Disc, int? Track, string? Artist, string Title) ParseTrackFileName(string path, string? artistFolder = null)
    {
        var baseName = TranscoderTags.Strip(LibraryPaths.GetFileNameWithoutExtension(LibraryPaths.GetFileName(path)));
        var text = baseName.Replace('_', ' ').Trim();
        int? disc = null, track = null;
        string rest;

        if (DiscTrackName().Match(text) is { Success: true } discTrack)
        {
            disc = int.Parse(discTrack.Groups["disc"].Value, CultureInfo.InvariantCulture);
            track = int.Parse(discTrack.Groups["track"].Value, CultureInfo.InvariantCulture);
            rest = discTrack.Groups["rest"].Value;
            if (disc == 0 || track == 0) (disc, track) = (null, null);
        }
        else if (TrackName().Match(text) is { Success: true } numbered)
        {
            var digits = numbered.Groups["track"].Value;
            var number = int.Parse(digits, CultureInfo.InvariantCulture);
            rest = numbered.Groups["rest"].Value;
            // "101 Title" = disc 1, track 01 (three digits, valid two-digit track).
            if (digits.Length == 3 && number % 100 is >= 1 and <= 99 && digits[0] != '0')
                (disc, track) = (number / 100, number % 100);
            else if (number >= 1)
                track = number;
        }
        else
        {
            rest = text;
        }

        rest = rest.Trim(' ', '-', '.', '–');
        string? artist = null;
        var parts = rest.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && artistFolder != null && TitleNormalizer.Normalize(parts[0]) == TitleNormalizer.Normalize(artistFolder))
        {
            artist = parts[0];
            rest = string.Join(" - ", parts.Skip(1));
        }
        else if (parts.Length >= 3 && track == null && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var middle) && middle is >= 1 and <= 999)
        {
            // "Artist - 03 - Title".
            artist = parts[0];
            track = middle;
            rest = string.Join(" - ", parts.Skip(2));
        }

        var title = rest.Trim();
        return (disc, track, artist, title.Length > 0 ? title : baseName.Trim());
    }

    /******************************************************************
     *  Albums
     ******************************************************************/

    private static IEnumerable<List<PreparedTrack>> SplitByRelease(List<PreparedTrack> group)
    {
        var releases = group.Select(track => track.Tags.MusicBrainzReleaseId).Where(id => id != null).Distinct(StringComparer.Ordinal).ToList();
        if (releases.Count <= 1)
        {
            yield return group;
            yield break;
        }

        var byRelease = group.Where(track => track.Tags.MusicBrainzReleaseId != null)
                             .GroupBy(track => track.Tags.MusicBrainzReleaseId!, StringComparer.Ordinal)
                             .Select(release => release.ToList())
                             .OrderByDescending(release => release.Count)
                             .ThenBy(release => release[0].Tags.MusicBrainzReleaseId, StringComparer.Ordinal)
                             .ToList();
        byRelease[0].AddRange(group.Where(track => track.Tags.MusicBrainzReleaseId == null));
        foreach (var release in byRelease) yield return release;
    }

    private static MusicAlbumClassification BuildAlbum(List<PreparedTrack> group, FolderInfo folder)
    {
        var albumTag = MostCommon(group.Select(track => track.AlbumTag));
        var titleSource = albumTag != null ? MusicAlbumSource.Tags : MusicAlbumSource.Folder;
        var title = albumTag ?? folder.AlbumTitle ?? UnknownAlbumName;

        var years = group.Select(track => track.Tags.Year).Where(year => year != null).Select(year => year!.Value).ToList();
        int? albumYear = years.Count > 0
            ? years.GroupBy(year => year).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key
            : titleSource == MusicAlbumSource.Folder ? folder.AlbumYear : null;

        var releaseIds = group.Select(track => track.Tags.MusicBrainzReleaseId).Where(id => id != null).Distinct(StringComparer.Ordinal).ToList();
        var releaseId = releaseIds.Count == 1 ? releaseIds[0] : null;
        var releaseGroupId = MostCommon(group.Select(track => track.Tags.MusicBrainzReleaseGroupId));

        var (albumArtist, isCompilation) = DecideAlbumArtist(group, folder);

        var tracks = group.Select(track => BuildTrack(track, albumArtist))
                          .OrderBy(track => track.Disc)
                          .ThenBy(track => track.Number ?? int.MaxValue)
                          .ThenBy(track => track.Identity.NormalizedTitle, StringComparer.Ordinal)
                          .ThenBy(track => track.Path, StringComparer.Ordinal)
                          .ToList();

        var discTotal = group.Select(track => track.Tags.DiscTotal ?? 0).DefaultIfEmpty(0).Max();
        var discCount = Math.Max(Math.Max(discTotal, tracks.Select(track => track.Disc).Distinct().Count()), 1);

        var genres = group.SelectMany(track => track.Tags.Genres)
                          .GroupBy(genre => genre, StringComparer.OrdinalIgnoreCase)
                          .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                          .Select(g => g.First())
                          .ToList();

        var preferredLocalKey = IdentityKeys.AlbumLocal(albumArtist.Key, title, albumYear);
        return new MusicAlbumClassification
        {
            Title = title,
            AlbumArtist = albumArtist,
            IsCompilation = isCompilation,
            Year = albumYear,
            MusicBrainzReleaseId = releaseId,
            MusicBrainzReleaseGroupId = releaseGroupId,
            Genres = genres,
            DiscCount = discCount,
            TitleSource = titleSource,
            IdentityKey = releaseId != null ? IdentityKeys.AlbumMusicBrainz(releaseId) : preferredLocalKey,
            LocalIdentityKey = IdentityKeys.AlbumLocal(albumArtist.NameKey, title, albumYear),
            Tracks = tracks,
        };
    }

    private static (MusicArtistRef Artist, bool IsCompilation) DecideAlbumArtist(List<PreparedTrack> group, FolderInfo folder)
    {
        var albumArtistTags = group.Select(track => track.Tags.AlbumArtists.FirstOrDefault()).Where(name => name != null).Cast<string>().ToList();
        var flagged = group.Any(track => track.Tags.Compilation == true)
                      || albumArtistTags.Any(IdentityKeys.IsVariousArtists)
                      || group.Any(track => track.Tags.MusicBrainzAlbumArtistIds.FirstOrDefault() == IdentityKeys.VariousArtistsMusicBrainzId);
        if (flagged) return (MusicArtistRef.VariousArtists, true);

        if (albumArtistTags.Count > 0)
        {
            var name = MostCommonByNormalized(albumArtistTags)!;
            var normalized = TitleNormalizer.Normalize(name);
            var id = MostCommon(group.Where(track => track.Tags.AlbumArtists.Count > 0
                                                     && TitleNormalizer.Normalize(track.Tags.AlbumArtists[0]) == normalized)
                                     .Select(track => track.Tags.MusicBrainzAlbumArtistIds.FirstOrDefault()));
            return (new MusicArtistRef(name, id), false);
        }

        // No album-artist tag: the primary track artist when every tagged track agrees.
        var primaries = group.Select(track => PrimaryArtist(track))
                             .Where(artist => artist != null)
                             .Cast<(string Name, string? Id)>()
                             .ToList();
        var distinct = primaries.Select(artist => TitleNormalizer.Normalize(artist.Name)).Distinct(StringComparer.Ordinal).Count();
        if (distinct == 1)
        {
            var name = MostCommonByNormalized(primaries.Select(artist => artist.Name))!;
            var id = MostCommon(primaries.Select(artist => artist.Id));
            return (new MusicArtistRef(name, id), false);
        }
        if (distinct > 1) return (MusicArtistRef.VariousArtists, true);

        return (folder.ArtistName != null ? new MusicArtistRef(folder.ArtistName, null) : MusicArtistRef.Unknown, false);
    }

    /// <summary> First tagged performer without featured artists, else the file-name artist. </summary>
    private static (string Name, string? Id)? PrimaryArtist(PreparedTrack track)
    {
        var tagged = track.Tags.Artists.FirstOrDefault();
        if (tagged != null)
        {
            var main = Featuring().Split(tagged)[0].Trim().TrimEnd('(', '[').Trim();
            return (main.Length > 0 ? main : tagged, track.Tags.MusicBrainzArtistIds.FirstOrDefault());
        }
        return track.NameArtist != null ? (track.NameArtist, null) : null;
    }

    private static MusicTrackClassification BuildTrack(PreparedTrack track, MusicArtistRef albumArtist)
    {
        var tags = track.Tags;
        var title = tags.Title ?? track.NameTitle;
        var number = tags.Track ?? track.NameTrack;
        var disc = tags.Disc ?? track.FolderDisc ?? track.NameDisc ?? 1;

        var artists = TrackArtists(tags, track.NameArtist);
        var artistName = tags.Artists.Count > 0 ? string.Join(", ", tags.Artists)
                         : track.NameArtist ?? albumArtist.Name;
        if (artists.Count == 0 && !albumArtist.IsVariousArtists) artists = [albumArtist];

        var normalizedTitle = TitleNormalizer.Normalize(title);
        if (normalizedTitle.Length == 0) normalizedTitle = TitleNormalizer.Normalize(LibraryPaths.GetFileName(track.Input.Path));

        return new MusicTrackClassification
        {
            Path = track.Input.Path,
            Title = title,
            ArtistName = artistName,
            Artists = artists,
            Disc = disc,
            Number = number,
            MusicBrainzRecordingId = tags.MusicBrainzRecordingId,
            DurationSeconds = track.Input.DurationSeconds,
            IsSnacksOutput = track.IsSnacksOutput,
            Identity = new TrackIdentity(disc, number, normalizedTitle, tags.MusicBrainzRecordingId),
        };
    }

    /// <summary> Every tagged performer, then featured artists named inside a value ("A feat. B" → A, B). </summary>
    private static IReadOnlyList<MusicArtistRef> TrackArtists(MusicTrackTags tags, string? nameArtist)
    {
        var result = new List<MusicArtistRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var alignedIds = tags.MusicBrainzArtistIds.Count == tags.Artists.Count;
        for (var i = 0; i < tags.Artists.Count; i++)
        {
            var pieces = Featuring().Split(tags.Artists[i])
                                    .Select(piece => piece.Trim().Trim('(', ')', '[', ']').Trim())
                                    .Where(piece => piece.Length > 0)
                                    .ToList();
            for (var j = 0; j < pieces.Count; j++)
            {
                string? id = null;
                if (j == 0 && alignedIds) id = tags.MusicBrainzArtistIds[i];
                else if (j == 0 && i == 0 && tags.MusicBrainzArtistIds.Count >= 1 && tags.Artists.Count == 1) id = tags.MusicBrainzArtistIds[0];
                var artist = new MusicArtistRef(pieces[j], id);
                if (seen.Add(artist.Key)) result.Add(artist);
            }
        }
        if (result.Count == 0 && nameArtist != null) result.Add(new MusicArtistRef(nameArtist, null));
        return result;
    }

    /******************************************************************
     *  Cover art
     ******************************************************************/

    private static List<(string Path, int Rank)> FolderImages(string discRoot, IEnumerable<string>? folderFiles)
    {
        if (folderFiles == null) return [];
        var discRootKey = PathKeys.Create(discRoot, caseInsensitive: true);
        var result = new List<(string Path, int Rank)>();
        foreach (var file in folderFiles)
        {
            var name = LibraryPaths.GetFileName(file);
            if (!ImageExtensions.Contains(LibraryPaths.GetExtension(name))) continue;
            var baseName = LibraryPaths.GetFileNameWithoutExtension(name).ToLowerInvariant();
            int rank;
            var coverIndex = Array.IndexOf(CoverBaseNames, baseName);
            if (coverIndex >= 0) rank = coverIndex;                                                      // cover, folder, front, album
            else if (baseName.StartsWith("albumart", StringComparison.Ordinal) && baseName.EndsWith("large", StringComparison.Ordinal)) rank = 4;
            else if (baseName == "albumartsmall") rank = 8;
            else if (baseName.StartsWith("albumart", StringComparison.Ordinal)) rank = 6;
            else continue;
            // Images in a disc sub-folder rank after the disc root's own.
            var inRoot = PathKeys.Create(LibraryPaths.GetDirectory(file), caseInsensitive: true) == discRootKey;
            result.Add((file, inRoot ? rank * 2 : rank * 2 + 1));
        }
        return result;
    }

    private static IReadOnlyList<CoverArtCandidate> CoverCandidates(
        MusicAlbumClassification album, List<(string Path, int Rank)> images, List<PreparedTrack> prepared)
    {
        var candidates = images.Select(image => (Source: CoverArtSource.FolderImage, image.Path, image.Rank)).ToList();
        // Embedded pictures rank after cover/folder/front/album/AlbumArt*Large, before generic AlbumArt*.
        var albumPaths = album.Tracks.Select(track => track.Path).ToHashSet(StringComparer.Ordinal);
        var embedded = prepared.Where(track => albumPaths.Contains(track.Input.Path) && (track.Input.Tags?.HasEmbeddedCover ?? false))
                               .OrderBy(track => track.IsSnacksOutput)
                               .ThenBy(track => track.Input.Path, StringComparer.Ordinal)
                               .FirstOrDefault();
        if (embedded != null) candidates.Add((CoverArtSource.EmbeddedPicture, embedded.Input.Path, 10));
        return candidates.OrderBy(candidate => candidate.Rank)
                         .ThenBy(candidate => candidate.Path, StringComparer.Ordinal)
                         .Select((candidate, index) => new CoverArtCandidate(candidate.Source, candidate.Path, index))
                         .ToList();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static string? MostCommon(IEnumerable<string?> values)
        => values.Where(value => value != null)
                 .GroupBy(value => value!, StringComparer.Ordinal)
                 .OrderByDescending(group => group.Count())
                 .ThenBy(group => group.Key, StringComparer.Ordinal)
                 .Select(group => group.Key)
                 .FirstOrDefault();

    /// <summary> Most common value by normalized form; the display spelling is the most common raw spelling of the winner. </summary>
    private static string? MostCommonByNormalized(IEnumerable<string> values)
    {
        var list = values.ToList();
        var winner = list.GroupBy(TitleNormalizer.Normalize, StringComparer.Ordinal)
                         .OrderByDescending(group => group.Count())
                         .ThenBy(group => group.Key, StringComparer.Ordinal)
                         .FirstOrDefault();
        return winner == null ? null : MostCommon(winner);
    }
}
