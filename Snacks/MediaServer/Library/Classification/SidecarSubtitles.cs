using System.Security.Cryptography;
using System.Text;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Library.Classification;

/// <summary> Format of a sidecar subtitle file. </summary>
public enum SidecarSubtitleFormat
{
    /// <summary> SubRip (<c>.srt</c>). </summary>
    Srt,

    /// <summary> Advanced SubStation Alpha (<c>.ass</c>). </summary>
    Ass,

    /// <summary> SubStation Alpha (<c>.ssa</c>). </summary>
    Ssa,

    /// <summary> WebVTT (<c>.vtt</c>). </summary>
    Vtt,

    /// <summary> Blu-ray PGS (<c>.sup</c>) — image based. </summary>
    Pgs,

    /// <summary> DVD VobSub (<c>.idx</c> + <c>.sub</c>) — image based. </summary>
    VobSub,

    /// <summary> A lone <c>.sub</c> without an <c>.idx</c>: MicroDVD/SubViewer text. </summary>
    MicroDvd,
}

/// <summary>
///     One sidecar subtitle next to a video.
/// </summary>
/// <param name="FileName"> The subtitle file (for VobSub the <c>.idx</c>). </param>
/// <param name="CompanionFileName"> The VobSub <c>.sub</c> data file, otherwise <see langword="null"/>. </param>
/// <param name="Format"> File format. </param>
/// <param name="Language"> ISO 639-2/B code (<c>eng</c>) or BCP-47 tag (<c>pt-BR</c>) from the name, if any. </param>
/// <param name="Forced"> Name carries <c>forced</c>/<c>foreign</c>. </param>
/// <param name="HearingImpaired"> Name carries <c>sdh</c>/<c>cc</c>/<c>hi</c>/<c>hoh</c>. </param>
/// <param name="Default"> Name carries <c>default</c>. </param>
/// <param name="Label"> Unrecognized name tokens joined by spaces (e.g. <c>Commentary</c>), if any. </param>
/// <param name="StableId">
///     Subtitle id for the API (<c>x</c> + 12 hex of SHA-1 over the lower-cased NFC file name):
///     stable across rescans and independent of listing order.
/// </param>
public sealed record SidecarSubtitle(
    string FileName,
    string? CompanionFileName,
    SidecarSubtitleFormat Format,
    string? Language,
    bool Forced,
    bool HearingImpaired,
    bool Default,
    string? Label,
    string StableId)
{
    /// <summary> Image-based formats need burn-in. </summary>
    public bool IsImageBased => Format is SidecarSubtitleFormat.Pgs or SidecarSubtitleFormat.VobSub;
}

/// <summary>
///     Sidecar subtitle discovery as a pure function over one directory's file names. A subtitle
///     belongs to the video whose base name is the longest prefix of the subtitle's base name at a
///     <c>.</c> boundary (so <c>Movie.2.en.srt</c> goes to <c>Movie.2.mkv</c>, not <c>Movie.mkv</c>),
///     compared case-insensitively. A <c>[snacks]</c> output shares its source's sidecars
///     (<c>Movie.en.srt</c> also belongs to <c>Movie [snacks].mkv</c>) because the transcoder
///     leaves them named after the source.
/// </summary>
public static class SidecarSubtitles
{
    private static readonly Dictionary<string, SidecarSubtitleFormat> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["srt"] = SidecarSubtitleFormat.Srt,
        ["ass"] = SidecarSubtitleFormat.Ass,
        ["ssa"] = SidecarSubtitleFormat.Ssa,
        ["vtt"] = SidecarSubtitleFormat.Vtt,
        ["sup"] = SidecarSubtitleFormat.Pgs,
        ["idx"] = SidecarSubtitleFormat.VobSub,
        ["sub"] = SidecarSubtitleFormat.MicroDvd,
    };

    /// <summary> <see langword="true"/> when <paramref name="fileName"/> has a sidecar subtitle extension. </summary>
    /// <param name="fileName"> File name or path. </param>
    public static bool IsSubtitleFile(string fileName) => Formats.ContainsKey(LibraryPaths.GetExtension(fileName));

    /// <summary> Sidecars of one video, from the names in its directory. </summary>
    /// <param name="videoFileName"> The video's file name. </param>
    /// <param name="directoryFileNames"> Every file name in the same directory (videos included). </param>
    public static IReadOnlyList<SidecarSubtitle> FindFor(string videoFileName, IEnumerable<string> directoryFileNames)
    {
        var listing = directoryFileNames.Select(LibraryPaths.GetFileName).ToList();
        if (!listing.Contains(videoFileName, StringComparer.OrdinalIgnoreCase)) listing.Add(videoFileName);
        return Assign(listing).TryGetValue(videoFileName, out var found) ? found : [];
    }

    /// <summary>
    ///     Assigns every subtitle in a directory listing to its video(s).
    /// </summary>
    /// <param name="directoryFileNames"> Every file name in one directory. </param>
    /// <returns> Video file name → its sidecars (ordered by file name); videos without sidecars are omitted. </returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<SidecarSubtitle>> Assign(IEnumerable<string> directoryFileNames)
    {
        var names = directoryFileNames.Select(LibraryPaths.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var videos = names.Where(name => MediaFileKinds.Detect(name) == LibraryFileKind.Video).ToList();
        var result = new Dictionary<string, List<SidecarSubtitle>>(StringComparer.OrdinalIgnoreCase);
        if (videos.Count == 0) return new Dictionary<string, IReadOnlyList<SidecarSubtitle>>(StringComparer.OrdinalIgnoreCase);

        // Content base (tag-stripped) → the videos sharing it (source + its [snacks] output).
        var byContentBase = videos
            .GroupBy(video => TranscoderTags.Strip(LibraryPaths.GetFileNameWithoutExtension(video)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var subNames = new HashSet<string>(names.Where(name => LibraryPaths.GetExtension(name) == "sub"), StringComparer.OrdinalIgnoreCase);
        var idxBases = new HashSet<string>(names.Where(name => LibraryPaths.GetExtension(name) == "idx")
                                                .Select(LibraryPaths.GetFileNameWithoutExtension), StringComparer.OrdinalIgnoreCase);

        foreach (var name in names.Where(IsSubtitleFile).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            var extension = LibraryPaths.GetExtension(name);
            var subtitleBase = LibraryPaths.GetFileNameWithoutExtension(name);
            string? companion = null;
            var format = Formats[extension];
            if (format == SidecarSubtitleFormat.MicroDvd && idxBases.Contains(subtitleBase)) continue; // data half of a VobSub pair
            if (format == SidecarSubtitleFormat.VobSub)
            {
                companion = subNames.FirstOrDefault(sub => string.Equals(LibraryPaths.GetFileNameWithoutExtension(sub), subtitleBase, StringComparison.OrdinalIgnoreCase));
                if (companion == null) continue; // an .idx without its .sub is unusable
            }

            // Sidecars written next to an output ("Movie [snacks].en.srt") match like the source's.
            var matchBase = TranscoderTags.Strip(subtitleBase);
            var owner = byContentBase.Keys
                .Where(contentBase => matchBase.Equals(contentBase, StringComparison.OrdinalIgnoreCase)
                                      || matchBase.StartsWith(contentBase + ".", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(contentBase => contentBase.Length)
                .FirstOrDefault();
            if (owner == null) continue;

            var tokens = matchBase.Length > owner.Length
                ? matchBase[(owner.Length + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)
                : [];
            var sidecar = ParseTokens(name, companion, format, tokens);
            foreach (var video in byContentBase[owner])
            {
                if (!result.TryGetValue(video, out var list)) result[video] = list = [];
                list.Add(sidecar);
            }
        }

        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<SidecarSubtitle>)pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> Stable sidecar id: <c>x</c> + 12 lower-case hex of SHA-1(lower-case NFC file name). </summary>
    /// <param name="fileName"> The sidecar's file name. </param>
    public static string StableIdFor(string fileName)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(fileName.Normalize(NormalizationForm.FormC).ToLowerInvariant()));
        return "x" + Convert.ToHexString(bytes).ToLowerInvariant()[..12];
    }

    private static SidecarSubtitle ParseTokens(string fileName, string? companion, SidecarSubtitleFormat format, IReadOnlyList<string> tokens)
    {
        string? language = null;
        bool forced = false, hearingImpaired = false, isDefault = false;
        var label = new List<string>();
        foreach (var raw in tokens)
        {
            var token = raw.Trim();
            switch (token.ToLowerInvariant())
            {
                case "forced" or "foreign":
                    forced = true;
                    continue;
                case "sdh" or "cc" or "hi" or "hoh":
                    hearingImpaired = true;
                    continue;
                case "default":
                    isDefault = true;
                    continue;
            }
            if (language == null && SubtitleLanguages.TryNormalize(token, out var code))
            {
                language = code;
                continue;
            }
            label.Add(token);
        }

        return new SidecarSubtitle(fileName, companion, format, language, forced, hearingImpaired, isDefault,
                                   label.Count == 0 ? null : string.Join(' ', label), StableIdFor(fileName));
    }
}

/// <summary>
///     Language tokens recognised in sidecar names: ISO 639-1 / 639-2 (B and T) codes and English
///     language names for common languages, plus BCP-47 <c>xx-YY</c>/<c>xx-Scrp</c> tags. Output is
///     ISO 639-2/B (what ffprobe reports for embedded streams), or the BCP-47 tag with canonical case.
///     A fixed table (not ICU) keeps the result identical on every host, including invariant-globalization containers.
/// </summary>
public static class SubtitleLanguages
{
    // 639-2/B code, then aliases (639-1, 639-2/T, English name, endonym where common).
    private static readonly string[][] Table =
    [
        ["eng", "en", "english"], ["fre", "fr", "fra", "french", "francais"], ["ger", "de", "deu", "german", "deutsch"],
        ["spa", "es", "spanish", "espanol"], ["ita", "it", "italian", "italiano"], ["por", "pt", "portuguese"],
        ["dut", "nl", "nld", "dutch"], ["swe", "sv", "swedish"], ["nor", "no", "nb", "nob", "nn", "nno", "norwegian"],
        ["dan", "da", "danish"], ["fin", "fi", "finnish"], ["ice", "is", "isl", "icelandic"], ["pol", "pl", "polish"],
        ["cze", "cs", "ces", "czech"], ["slo", "sk", "slk", "slovak"], ["slv", "sl", "slovenian"], ["hun", "hu", "hungarian"],
        ["rum", "ro", "ron", "romanian"], ["bul", "bg", "bulgarian"], ["hrv", "hr", "croatian"], ["srp", "sr", "serbian"],
        ["bos", "bs", "bosnian"], ["mac", "mk", "mkd", "macedonian"], ["gre", "el", "ell", "greek"], ["tur", "tr", "turkish"],
        ["rus", "ru", "russian"], ["ukr", "uk", "ukrainian"], ["bel", "be", "belarusian"], ["est", "et", "estonian"],
        ["lav", "lv", "latvian"], ["lit", "lt", "lithuanian"], ["heb", "he", "iw", "hebrew"], ["ara", "ar", "arabic"],
        ["per", "fa", "fas", "persian", "farsi"], ["hin", "hindi"], ["urd", "ur", "urdu"], ["ben", "bn", "bengali"],
        ["tam", "ta", "tamil"], ["tel", "te", "telugu"], ["mal", "ml", "malayalam"], ["kan", "kn", "kannada"],
        ["mar", "mr", "marathi"], ["pan", "pa", "punjabi"], ["tha", "th", "thai"], ["vie", "vi", "vietnamese"],
        ["ind", "id", "indonesian"], ["may", "ms", "msa", "malay"], ["fil", "tl", "tgl", "filipino", "tagalog"],
        ["chi", "zh", "zho", "chinese"], ["jpn", "ja", "japanese"], ["kor", "ko", "korean"], ["cat", "ca", "catalan"],
        ["baq", "eu", "eus", "basque"], ["glg", "gl", "galician"], ["wel", "cy", "cym", "welsh"], ["gle", "ga", "irish"],
        ["alb", "sq", "sqi", "albanian"], ["arm", "hy", "hye", "armenian"], ["geo", "ka", "kat", "georgian"],
        ["afr", "af", "afrikaans"], ["swa", "sw", "swahili"], ["lat", "la", "latin"], ["und", "unknown"],
    ];

    // Note: "hi" (ISO 639-1 Hindi) is deliberately absent — in sidecar names it means
    // hearing-impaired (Plex/Jellyfin convention); Hindi is recognised as "hin"/"hindi".
    private static readonly Dictionary<string, string> Aliases = Table
        .SelectMany(row => row.Select(alias => (alias, code: row[0])))
        .ToDictionary(pair => pair.alias, pair => pair.code, StringComparer.OrdinalIgnoreCase);

    /// <summary> Normalizes a language token; <see langword="false"/> when it is not a recognised language. </summary>
    /// <param name="token"> One dot-separated token of a sidecar name. </param>
    /// <param name="code"> ISO 639-2/B code or canonical BCP-47 tag. </param>
    public static bool TryNormalize(string token, out string code)
    {
        code = "";
        if (string.IsNullOrWhiteSpace(token)) return false;
        if (Aliases.TryGetValue(token, out var mapped))
        {
            code = mapped;
            return true;
        }

        // BCP-47 language-region / language-script, e.g. pt-BR, zh-Hans, es-419.
        var dash = token.IndexOfAny(['-', '_']);
        if (dash is 2 or 3 && Aliases.ContainsKey(token[..dash]))
        {
            var subtag = token[(dash + 1)..];
            if (subtag.Length == 2 && subtag.All(char.IsAsciiLetter)) { code = token[..dash].ToLowerInvariant() + "-" + subtag.ToUpperInvariant(); return true; }
            if (subtag.Length == 3 && subtag.All(char.IsAsciiDigit)) { code = token[..dash].ToLowerInvariant() + "-" + subtag; return true; }
            if (subtag.Length == 4 && subtag.All(char.IsAsciiLetter)) { code = token[..dash].ToLowerInvariant() + "-" + char.ToUpperInvariant(subtag[0]) + subtag[1..].ToLowerInvariant(); return true; }
        }
        return false;
    }
}
