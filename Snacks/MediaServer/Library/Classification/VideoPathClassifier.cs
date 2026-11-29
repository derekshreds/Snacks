using System.Globalization;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     Folder-aware classification of one video path into a movie or episode(s).
///     Pure: string input only, no I/O, deterministic for given <see cref="ClassificationOptions"/>.
///     <para>
///     Shows: the series folder is the folder above <c>Season NN</c>/<c>Specials</c>/a season-pack
///     folder, or the folder holding the <c>SxxEyy</c> files (per-episode release folders are
///     skipped). Episode markers: <c>SxxEyy</c>, <c>SxxEyy-Eyy</c>, <c>SxxEyyEzz</c>,
///     <c>SxxEyy-yy</c>, <c>SxxEyy.SxxEzz</c>, <c>1x03</c>, dates (<c>2024-03-01</c>/<c>2024.03.01</c>);
///     inside a Season folder also <c>E12</c>/<c>EP12</c>/<c>Episode 12</c>/<c>- 12 -</c>/leading
///     <c>12 - Title</c> (absolute numbering); anywhere the anime form <c>[Group] Title - 112</c>.
///     Unnumbered files in a Season/Specials folder → season 0 keyed by normalized title.
///     </para>
///     <para>
///     Movies: title/year from the file name when it has a year, else from the movie folder
///     (<c>Movie (Year)/movie.mkv</c>); ids from the file then the folder; editions and stacked
///     parts from the file name (or a <c>CD1</c>/<c>Disc 2</c> sub-folder).
///     </para>
///     <para>
///     Extras (the naming conventions say nothing about them): files under an <c>Extras</c>,
///     <c>Featurettes</c>, <c>Behind The Scenes</c>, <c>Deleted Scenes</c>, <c>Interviews</c>,
///     <c>Scenes</c>, <c>Shorts</c>, <c>Trailers</c>, <c>Other</c>, <c>Sample</c> … folder nested
///     inside a title folder, and <c>*-trailer</c>/<c>*-sample</c>/<c>sample.*</c>/Plex
///     <c>-featurette</c>-style suffixes are classified as non-main and not cataloged in v1.
///     </para>
/// </summary>
public static partial class VideoPathClassifier
{
    /******************************************************************
     *  Folder patterns
     ******************************************************************/

    [GeneratedRegex(@"^(?:season|series|saison|staffel|temporada|stagione|seizoen|sæson|säsong|sezon|s)[ ._-]*(?<season>\d{1,4})(?:\s*[(\[][^)\]]*[)\]])?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolder();

    [GeneratedRegex(@"^specials?$", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialsFolder();

    /// <summary> Season-pack release folder: <c>Show.Name.S01.1080p.BluRay-GRP</c>. </summary>
    [GeneratedRegex(@"^(?<title>.+?)[ ._-]+S(?<season>\d{1,2})(?![\dEe])(?:[ ._-].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPackFolder();

    /// <summary> A movie's per-disc sub-folder (<c>CD1</c>, <c>Disc 2</c>). </summary>
    [GeneratedRegex(@"^(?:cd|dvd|disc|disk|part|pt)[ ._-]?(?<part>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscFolder();

    /// <summary> Where a series folder name stops being the title (<c>Show.S01-S03.1080p</c>, <c>Show Season 1</c>). </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:s\d{1,2}(?=[-eE ._]|$)|season[ ._-]*\d|complete(?:[ ._-]series)?(?![\p{L}]))", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesNameStop();

    /// <summary> Extras folders skipped at any depth (Plex/Jellyfin local-extras folder names). </summary>
    private static readonly HashSet<string> ExtraFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "extras", "extra", "featurettes", "featurette", "behind the scenes", "deleted scenes", "interviews",
        "bonus features", "special features",
    };

    /// <summary>
    ///     Extras folder names that are also plausible collection names (a top-level "Shorts" folder of
    ///     short films): skipped only inside a title folder.
    /// </summary>
    private static readonly HashSet<string> NestedExtraFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "scenes", "shorts", "other", "others", "bonus",
    };

    private static readonly HashSet<string> TrailerFolders = new(StringComparer.OrdinalIgnoreCase) { "trailers", "trailer" };

    private static readonly HashSet<string> SampleFolders = new(StringComparer.OrdinalIgnoreCase) { "sample", "samples" };

    /// <summary> File titles that say nothing about the movie (the folder name is used instead). </summary>
    private static readonly HashSet<string> GenericTitles = new(StringComparer.Ordinal)
    {
        "movie", "video", "film", "feature", "main", "title", "main feature", "main movie",
    };

    /******************************************************************
     *  File-name patterns
     ******************************************************************/

    /// <summary>
    ///     <c>trailer</c>/<c>sample</c> as the whole name, as a <c>-</c>/<c>.</c>/<c>_</c>-separated suffix
    ///     (<c>Movie-trailer</c>, <c>Movie - Trailer 2</c>, <c>Movie.sample</c>), or a <c>sample-</c> prefix.
    ///     A space-only separation (<c>The Trailer</c>) is a title.
    /// </summary>
    [GeneratedRegex(@"^(?<kind>trailer|sample)\d*$|[-._][ ._-]*(?<kind>trailer|sample)[ ._-]?\d*$|^(?<kind>sample)[-._]", RegexOptions.IgnoreCase)]
    private static partial Regex TrailerOrSampleName();

    /// <summary> Separated stacked-part suffix (<c>Movie - Part 2</c>), accepted only when the rest equals the movie folder's title. </summary>
    [GeneratedRegex(@"^(?<title>.+?)[ ._-]+(?:part|pt|cd|disc|disk)[ ._-]*(?<part>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex LoosePart();

    [GeneratedRegex(@"-(?:behindthescenes|deleted|featurette|interview|scene|short|other)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlexExtraSuffix();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])s(?<season>\d{1,4})[ ._-]?e(?<episode>\d{1,4})(?![\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"\G(?:[ ._]*-[ ._]*|[ ._]?)e(?<episode>\d{1,4})(?![\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeChain();

    [GeneratedRegex(@"\G-(?<episode>\d{1,4})(?![\p{L}\p{N}])")]
    private static partial Regex EpisodeRangeEnd();

    [GeneratedRegex(@"\G[ ._-]+s(?<season>\d{1,4})[ ._-]?e(?<episode>\d{1,4})(?![\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatedSeasonEpisode();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<season>\d{1,2})x(?<episode>\d{2,3})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex CrossEpisode();

    [GeneratedRegex(@"\G(?:[ ._-]*\d{1,2}x(?<episode>\d{2,3})|-(?<episode>\d{2,3}))(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex CrossEpisodeChain();

    [GeneratedRegex(@"(?<![\p{N}])(?<year>(?:19|20)\d{2})[-. _](?<month>0[1-9]|1[0-2])[-. _](?<day>0[1-9]|[12]\d|3[01])(?![\p{N}])")]
    private static partial Regex AirDate();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:episode|ep|e)[ ._-]?(?<episode>\d{1,4})(?:v\d)?(?![\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex BareEpisode();

    [GeneratedRegex(@"(?<=\s)-\s+(?<episode>\d{1,4})(?:v\d)?(?=\s|$|[\[(.])")]
    private static partial Regex DashNumber();

    [GeneratedRegex(@"^(?<episode>\d{1,4})(?:v\d)?(?=[ ._-]|$)")]
    private static partial Regex LeadingNumber();

    /// <summary> <c>Show 101</c> / <c>Show.1012.Title</c>: season digits + two episode digits after a space or dot (not after a dash). </summary>
    [GeneratedRegex(@"(?<=[\p{L}\p{N}\)\]][ ._])(?<number>\d{3,4})(?![\p{L}\p{N}])")]
    private static partial Regex SeasonPrefixedNumber();

    [GeneratedRegex(@"^\[[^\]]+\]\s*(?<title>.+?)\s+-\s+(?<episode>\d{1,4})(?<revision>v\d)?(?=\s|$|[\[(.])")]
    private static partial Regex AnimeRelease();

    /******************************************************************
     *  Entry point
     ******************************************************************/

    /// <summary> Classifies one video path. </summary>
    /// <param name="path"> Absolute file path (Windows- or POSIX-style). </param>
    /// <param name="libraryRoots"> The library's root folders (a file directly under a root is treated differently from a nested one). </param>
    /// <param name="options"> Year bounds; <see langword="null"/> = <see cref="ClassificationOptions.CreateDefault"/>. </param>
    public static VideoClassification Classify(string path, IReadOnlyList<string> libraryRoots, ClassificationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        options ??= ClassificationOptions.CreateDefault();
        var relative = LibraryPaths.Relativize(path, libraryRoots);
        var baseName = LibraryPaths.GetFileNameWithoutExtension(relative.FileName);
        var contentBase = TranscoderTags.Strip(baseName);
        if (contentBase.Length == 0) contentBase = baseName;

        var (role, skipReason) = DetectRole(relative, contentBase);
        var classification = TryClassifyEpisode(relative, contentBase, options) ?? ClassifyMovie(relative, contentBase, options);
        return classification with
        {
            Path = path,
            Directory = relative.Directory,
            FileName = relative.FileName,
            LibraryRoot = relative.Root,
            IsDirectlyUnderRoot = relative.IsDirectlyUnderRoot,
            Role = role,
            SkipReason = skipReason,
            IsSnacksOutput = TranscoderTags.IsSnacksOutput(relative.FileName),
            ContentBaseName = contentBase,
        };
    }

    /// <summary>
    ///     Parses a season folder name: <c>Season 01</c>, <c>S2</c>, <c>Series 3</c>, <c>Staffel 4</c> → its
    ///     number; <c>Specials</c> → 0.
    /// </summary>
    /// <param name="folderName"> One folder name. </param>
    /// <param name="season"> The season index. </param>
    public static bool TryParseSeasonFolder(string? folderName, out int season)
    {
        season = 0;
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        var name = folderName.Trim();
        if (SpecialsFolder().IsMatch(name)) return true;
        var match = SeasonFolder().Match(name);
        return match.Success && int.TryParse(match.Groups["season"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out season);
    }

    /******************************************************************
     *  Extras, trailers, samples
     ******************************************************************/

    private static (VideoFileRole Role, string? Reason) DetectRole(LibraryRelativePath relative, string contentBase)
    {
        // Ambiguous extras names ("Shorts", "Other") count only inside a title folder (depth ≥ 2):
        // a top-level "Shorts" folder in a library is plausibly a collection of short films.
        for (var i = 0; i < relative.Folders.Count; i++)
        {
            var folder = relative.Folders[i].Trim();
            if (SampleFolders.Contains(folder)) return (VideoFileRole.Sample, $"sample folder '{folder}'");
            if (TrailerFolders.Contains(folder)) return (VideoFileRole.Trailer, $"trailers folder '{folder}'");
            if (ExtraFolders.Contains(folder) || (i >= 1 && NestedExtraFolders.Contains(folder)))
                return (VideoFileRole.Extra, $"extras folder '{folder}'");
        }

        var name = TrailerOrSampleName().Match(contentBase);
        if (name.Success)
        {
            return name.Groups["kind"].Value.Equals("trailer", StringComparison.OrdinalIgnoreCase)
                ? (VideoFileRole.Trailer, "trailer file name")
                : (VideoFileRole.Sample, "sample file name");
        }
        if (PlexExtraSuffix().IsMatch(contentBase)) return (VideoFileRole.Extra, "extra file-name suffix");
        return (VideoFileRole.Main, null);
    }

    /******************************************************************
     *  Episodes
     ******************************************************************/

    private sealed record EpisodeMarker(int Index, int Length, int? Season, IReadOnlyList<int> Numbers, EpisodeNumbering Numbering, DateOnly? AirDate);

    private static VideoClassification? TryClassifyEpisode(LibraryRelativePath relative, string contentBase, ClassificationOptions options)
    {
        var folders = relative.Folders;
        var marker = FindStandardMarker(contentBase) ?? FindCrossMarker(contentBase);
        var dated = marker == null ? FindDateMarker(contentBase) : null;

        // Locate the series folder: skip a per-episode release folder, then a season/specials or
        // season-pack folder; the next folder up is the series folder.
        var level = 1;
        if (folders.Count >= 2 && (FindStandardMarker(folders[^1]) != null || FindCrossMarker(folders[^1]) != null)) level = 2;
        // A DVD-rip disc folder inside the season ("Season 1/Disc 2/…") is never the series.
        if (folders.Count > level && DiscFolder().IsMatch(folders[^level].Trim())) level++;
        int? folderSeason = null;
        string? packTitle = null;
        var seasonFolderAtRoot = false;
        if (level <= folders.Count)
        {
            var name = folders[^level];
            if (TryParseSeasonFolder(name, out var season))
            {
                folderSeason = season;
                seasonFolderAtRoot = level == folders.Count;
                level++;
            }
            else if (FindStandardMarker(name) == null && SeasonPackFolder().Match(name) is { Success: true } pack)
            {
                folderSeason = int.Parse(pack.Groups["season"].Value, CultureInfo.InvariantCulture);
                packTitle = pack.Groups["title"].Value;
                level++;
            }
        }

        EpisodeMarker? episode = marker ?? (dated != null && (dated.Index > 0 || folders.Count > 0) ? dated : null);
        if (episode == null && folderSeason != null)
            episode = FindAbsoluteMarker(contentBase, folderSeason.Value) ?? new EpisodeMarker(0, 0, 0, [], EpisodeNumbering.Unnumbered, null);
        if (episode == null && AnimeRelease().Match(contentBase) is { Success: true } anime)
        {
            var group = anime.Groups["episode"];
            // The marker spans the number and an optional release revision ("03v2").
            var length = group.Length + anime.Groups["revision"].Length;
            episode = new EpisodeMarker(group.Index, length, 1, [int.Parse(group.Value, CultureInfo.InvariantCulture)], EpisodeNumbering.Absolute, null);
        }
        if (episode == null && folderSeason == null && folders.Count >= 1)
            episode = FindSeriesFolderDashNumber(contentBase, folders[^1], options);
        if (episode == null) return null;

        // Series title/year/ids.
        string seriesTitle;
        int? seriesYear;
        ExternalIds ids = ExternalIds.None;
        string? idsSource = null;
        string? seriesFolderPath = null;
        if (level <= folders.Count && !(packTitle != null && level > folders.Count))
        {
            var seriesName = folders[^level];
            var parsed = ParseSeriesName(seriesName, options);
            (seriesTitle, seriesYear, ids) = (parsed.Title, parsed.Year, parsed.Ids);
            idsSource = ids.IsEmpty ? null : seriesName;
            seriesFolderPath = relative.FolderPath(level);
        }
        else if (seasonFolderAtRoot && relative.Root != null)
        {
            // "Season 1" directly in the root: the root folder is the series.
            var rootName = LibraryPaths.GetFileName(relative.Root);
            var parsed = ParseSeriesName(rootName, options);
            (seriesTitle, seriesYear, ids) = (parsed.Title, parsed.Year, parsed.Ids);
            idsSource = ids.IsEmpty ? null : rootName;
            seriesFolderPath = relative.Root;
        }
        else
        {
            var prefix = packTitle ?? PrefixBefore(contentBase, episode);
            var parsed = ParseSeriesName(prefix, options);
            (seriesTitle, seriesYear) = (parsed.Title, parsed.Year);
        }
        if (seriesTitle.Length == 0)
        {
            var fallback = relative.Root != null ? ParseSeriesName(LibraryPaths.GetFileName(relative.Root), options) : null;
            seriesTitle = fallback?.Title is { Length: > 0 } rootTitle ? rootTitle : "Unknown Series";
            seriesYear ??= fallback?.Year;
        }

        // Season / index per numbering.
        var seasonIndex = episode.Numbering switch
        {
            EpisodeNumbering.Standard => episode.Season ?? 1,
            // Always the air year (not a "Season 5" folder): month×100+day is unique only within a year.
            EpisodeNumbering.Date => episode.AirDate!.Value.Year,
            EpisodeNumbering.Absolute => folderSeason ?? 1,
            _ => 0,
        };
        var episodeTitle = episode.Numbering == EpisodeNumbering.Unnumbered
            ? UnnumberedTitle(contentBase, seriesTitle)
            : ReleaseNameParser.CleanEpisodeTitle(contentBase[(episode.Index + episode.Length)..]);

        return new VideoClassification
        {
            Path = "", Directory = "", FileName = "", ContentBaseName = contentBase,
            Kind = VideoItemKind.Episode,
            Title = seriesTitle,
            Year = seriesYear,
            Ids = ids,
            IdsSource = idsSource,
            ItemFolder = seriesFolderPath,
            Episode = new EpisodeInfo(seasonIndex, episode.Numbers, episode.Numbering,
                                      episodeTitle.Length == 0 ? null : episodeTitle, episode.AirDate),
        };
    }

    /// <summary>
    ///     <c>Show Name - 112</c> directly in the <c>Show Name</c> folder (absolute numbering without a
    ///     Season folder, common for anime). Requires a zero-padded/multi-digit number and a prefix equal
    ///     to the folder's title, so <c>Movie - 2</c> stays a movie.
    /// </summary>
    private static EpisodeMarker? FindSeriesFolderDashNumber(string contentBase, string parentFolder, ClassificationOptions options)
    {
        var dash = DashNumber().Match(contentBase);
        if (!dash.Success) return null;
        var group = dash.Groups["episode"];
        if (group.Length < 2) return null;
        var prefix = ReleaseNameParser.Parse(contentBase[..dash.Index], options, detectParts: false).Title;
        var folderTitle = ParseSeriesName(parentFolder, options).Title;
        if (prefix.Length == 0 || TitleNormalizer.Normalize(prefix) != TitleNormalizer.Normalize(folderTitle)) return null;
        return new EpisodeMarker(dash.Index, dash.Length, 1, [int.Parse(group.Value, CultureInfo.InvariantCulture)], EpisodeNumbering.Absolute, null);
    }

    private static ParsedReleaseName ParseSeriesName(string name, ClassificationOptions options)
    {
        var stop = SeriesNameStop().Match(name);
        var trimmed = stop.Success && stop.Index > 0 ? name[..stop.Index] : name;
        return ReleaseNameParser.Parse(trimmed, options, detectParts: false);
    }

    private static string PrefixBefore(string contentBase, EpisodeMarker marker)
        => marker.Index > 0 ? contentBase[..marker.Index] : "";

    private static string UnnumberedTitle(string contentBase, string seriesTitle)
    {
        var parts = contentBase.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 1 && TitleNormalizer.Normalize(ReleaseNameParser.Parse(parts[0], new ClassificationOptions(9999), false).Title)
                                == TitleNormalizer.Normalize(seriesTitle))
            return ReleaseNameParser.CleanEpisodeTitle(string.Join(" - ", parts.Skip(1)));
        return ReleaseNameParser.CleanEpisodeTitle(contentBase);
    }

    private static EpisodeMarker? FindStandardMarker(string text)
    {
        var match = SeasonEpisode().Match(text);
        if (!match.Success) return null;
        var season = int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture);
        var numbers = new List<int> { int.Parse(match.Groups["episode"].Value, CultureInfo.InvariantCulture) };
        var end = match.Index + match.Length;
        while (true)
        {
            var next = EpisodeChain().Match(text, end);
            if (!next.Success) next = EpisodeRangeEnd().Match(text, end);
            if (!next.Success)
            {
                var repeated = RepeatedSeasonEpisode().Match(text, end);
                if (repeated.Success && int.Parse(repeated.Groups["season"].Value, CultureInfo.InvariantCulture) == season) next = repeated;
            }
            if (!next.Success) break;
            numbers.Add(int.Parse(next.Groups["episode"].Value, CultureInfo.InvariantCulture));
            end = next.Index + next.Length;
        }
        return new EpisodeMarker(match.Index, end - match.Index, season, ExpandEpisodes(numbers), EpisodeNumbering.Standard, null);
    }

    private static EpisodeMarker? FindCrossMarker(string text)
    {
        var match = CrossEpisode().Match(text);
        if (!match.Success) return null;
        var numbers = new List<int> { int.Parse(match.Groups["episode"].Value, CultureInfo.InvariantCulture) };
        var end = match.Index + match.Length;
        for (var next = CrossEpisodeChain().Match(text, end); next.Success; next = CrossEpisodeChain().Match(text, end))
        {
            numbers.Add(int.Parse(next.Groups["episode"].Value, CultureInfo.InvariantCulture));
            end = next.Index + next.Length;
        }
        return new EpisodeMarker(match.Index, end - match.Index, int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture),
                                 ExpandEpisodes(numbers), EpisodeNumbering.Standard, null);
    }

    private static EpisodeMarker? FindDateMarker(string text)
    {
        var match = AirDate().Match(text);
        if (!match.Success) return null;
        var year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(match.Groups["month"].Value, CultureInfo.InvariantCulture);
        var day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
        if (day > DateTime.DaysInMonth(year, month)) return null;
        return new EpisodeMarker(match.Index, match.Length, null, [month * 100 + day], EpisodeNumbering.Date, new DateOnly(year, month, day));
    }

    /// <summary>
    ///     Episode number inside a Season folder, in priority order: <c>E12</c>/<c>EP12</c>/<c>Episode 12</c>,
    ///     <c>- 12 -</c> (absolute), <c>Show 101</c> when the leading digits equal the folder's season
    ///     (→ standard S01E01), then a leading <c>12 - Title</c> (absolute).
    /// </summary>
    private static EpisodeMarker? FindAbsoluteMarker(string text, int folderSeason)
    {
        var bare = BareEpisode().Match(text);
        var dash = bare.Success ? Match.Empty : DashNumber().Match(text);
        if (!bare.Success && !dash.Success && folderSeason > 0)
        {
            foreach (Match prefixed in SeasonPrefixedNumber().Matches(text))
            {
                var number = int.Parse(prefixed.Groups["number"].Value, CultureInfo.InvariantCulture);
                if (number / 100 == folderSeason && number % 100 >= 1)
                    return new EpisodeMarker(prefixed.Index, prefixed.Length, folderSeason, [number % 100], EpisodeNumbering.Standard, null);
            }
        }

        foreach (var match in new[] { bare, dash, LeadingNumber().Match(text) })
        {
            if (!match.Success) continue;
            var group = match.Groups["episode"];
            var numbers = new List<int> { int.Parse(group.Value, CultureInfo.InvariantCulture) };
            var end = match.Index + match.Length;
            for (var next = EpisodeChain().Match(text, end); next.Success; next = EpisodeChain().Match(text, end))
            {
                numbers.Add(int.Parse(next.Groups["episode"].Value, CultureInfo.InvariantCulture));
                end = next.Index + next.Length;
            }
            return new EpisodeMarker(match.Index, end - match.Index, null, ExpandEpisodes(numbers), EpisodeNumbering.Absolute, null);
        }
        return null;
    }

    /// <summary>
    ///     Multi-episode numbers: an ascending run is expanded to the inclusive range
    ///     (<c>E01-E03</c> → 1, 2, 3 — Sonarr's range styles); anything else stays as listed, deduplicated.
    /// </summary>
    private static IReadOnlyList<int> ExpandEpisodes(List<int> numbers)
    {
        if (numbers.Count == 1) return numbers;
        var first = numbers[0];
        var last = numbers[^1];
        var ascending = numbers.Zip(numbers.Skip(1)).All(pair => pair.Second > pair.First);
        if (ascending && last - first <= 20) return Enumerable.Range(first, last - first + 1).ToArray();
        return numbers.Distinct().ToArray();
    }

    /******************************************************************
     *  Movies
     ******************************************************************/

    private static VideoClassification ClassifyMovie(LibraryRelativePath relative, string contentBase, ClassificationOptions options)
    {
        var file = ReleaseNameParser.Parse(contentBase, options, detectParts: true);

        // The movie folder: the parent, or the grandparent when the parent is a per-disc folder.
        var folders = relative.Folders;
        int? folderPart = null;
        var folderLevel = folders.Count >= 1 ? 1 : 0;
        if (folders.Count >= 2 && DiscFolder().Match(folders[^1]) is { Success: true } disc)
        {
            folderPart = int.Parse(disc.Groups["part"].Value, CultureInfo.InvariantCulture);
            folderLevel = 2;
        }
        else if (folders.Count >= 1 && (TryParseSeasonFolder(folders[^1], out _) || ExtraFolders.Contains(folders[^1].Trim())))
        {
            folderLevel = 0;
        }
        var folderName = folderLevel > 0 ? folders[^folderLevel] : null;
        var folder = folderName != null ? ReleaseNameParser.Parse(folderName, options, detectParts: false) : null;

        string title;
        int? year;
        var fileTitleUseless = file.Title.Length == 0 || GenericTitles.Contains(TitleNormalizer.Normalize(file.Title))
                               || (folder != null && file.Title.All(character => char.IsDigit(character) || character == ' '));
        if (file.Year != null && !(fileTitleUseless && folder?.Year != null))
            (title, year) = (file.Title, file.Year);
        else if (folder?.Year != null && folder.Title.Length > 0)
            (title, year) = (folder.Title, folder.Year);
        else if (fileTitleUseless && folder is { Title.Length: > 0 })
            (title, year) = (folder.Title, folder.Year);
        else
            (title, year) = (file.Title.Length > 0 ? file.Title : contentBase, file.Year);

        // "Movie (2010)/Movie - Part 2.mkv": a separated part suffix is a stack only when the rest is the folder's title.
        var partNumber = file.PartNumber ?? folderPart;
        if (partNumber == null && folder is { Title.Length: > 0 } && file.Year == null && LoosePart().Match(file.Title) is { Success: true } loose
            && TitleNormalizer.Normalize(loose.Groups["title"].Value) == TitleNormalizer.Normalize(folder.Title))
        {
            partNumber = int.Parse(loose.Groups["part"].Value, CultureInfo.InvariantCulture);
            (title, year) = (folder.Title, folder.Year);
        }

        // Prefer the folder's capitalization for the same title ("the.matrix.1999…" inside "The Matrix (1999)").
        if (folder != null && title.Length > 0 && !title.Any(char.IsUpper) && folder.Title.Any(char.IsUpper)
            && TitleNormalizer.Normalize(folder.Title) == TitleNormalizer.Normalize(title))
            title = folder.Title;

        var folderIsThisMovie = folder != null && TitleNormalizer.Normalize(folder.Title) == TitleNormalizer.Normalize(title)
                                && (folder.Year == null || year == null || folder.Year == year);
        var ids = file.Ids;
        string? idsSource = ids.IsEmpty ? null : relative.FileName;
        if (folderIsThisMovie && !folder!.Ids.IsEmpty)
        {
            idsSource ??= folderName;
            ids = ids.Or(folder.Ids);
        }

        return new VideoClassification
        {
            Path = "", Directory = "", FileName = "", ContentBaseName = contentBase,
            Kind = VideoItemKind.Movie,
            Title = title,
            Year = year,
            Ids = ids,
            IdsSource = idsSource,
            ItemFolder = folderIsThisMovie ? relative.FolderPath(folderLevel) : null,
            Edition = file.Edition ?? (folderIsThisMovie ? folder!.Edition : null),
            PartNumber = partNumber,
        };
    }
}
