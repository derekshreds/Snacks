using System.Globalization;
using System.Text;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Playlists;

/// <summary> <c>VIDEO-RANGE</c> of a variant. </summary>
public enum VideoRange
{
    /// <summary> Standard dynamic range. </summary>
    Sdr,

    /// <summary> HDR10 / HDR10+ / Dolby Vision presented as HDR10 (SMPTE ST 2084). </summary>
    Pq,

    /// <summary> Hybrid log-gamma. </summary>
    Hlg,
}

/// <summary> One <c>EXT-X-STREAM-INF</c> of a master playlist. </summary>
/// <param name="Uri"> Relative URI of the variant's media playlist (<c>video/{variantId}/{planHash}/index.m3u8</c>). </param>
/// <param name="Codec"> RFC 6381 video codec string (<c>avc1.640028</c>, <c>hvc1.2.4.L150.90</c>). </param>
/// <param name="Width"> Coded width. </param>
/// <param name="Height"> Coded height. </param>
/// <param name="FrameRate"> Frame rate (written with three decimals). </param>
/// <param name="Range"> Dynamic range. </param>
/// <param name="PeakBitsPerSecond"> Peak segment bitrate of the video (copy: measured/estimated; transcode: maxrate). </param>
/// <param name="AverageBitsPerSecond"> Average video bitrate. </param>
public sealed record MasterVariant(string Uri, string Codec, int Width, int Height, double FrameRate, VideoRange Range,
                                   long PeakBitsPerSecond, long AverageBitsPerSecond);

/// <summary> One audio rendition (<c>EXT-X-MEDIA:TYPE=AUDIO</c>) of a master playlist. </summary>
/// <param name="Uri"> Relative URI of its media playlist (<c>audio/{index}/{planHash}/index.m3u8</c>). </param>
/// <param name="Name"> Display name (unique within the group; duplicates get a suffix). </param>
/// <param name="Language"> ISO 639 language, if known. </param>
/// <param name="Channels"> Channel count of the rendition as served. </param>
/// <param name="IsDefault"> <c>DEFAULT=YES</c> (exactly one rendition should be the default). </param>
/// <param name="Codec"> RFC 6381 codec string (<c>mp4a.40.2</c>). </param>
/// <param name="BitsPerSecond"> Bitrate as served. </param>
public sealed record MasterAudio(string Uri, string Name, string? Language, int Channels, bool IsDefault, string Codec, long BitsPerSecond);

/// <summary>
///     Writes the synthetic VOD playlists of a session: every segment is listed up front with
///     its planned EXTINF, so the playlists exist before any segment does. All URIs are relative.
/// </summary>
public static partial class PlaylistWriter
{
    /// <summary> <c>GROUP-ID</c> of the audio renditions. </summary>
    public const string AudioGroup = "aud";

    /// <summary> MIME type of playlists. </summary>
    public const string PlaylistMimeType = "application/vnd.apple.mpegurl";

    /// <summary> MIME type of init segments. </summary>
    public const string InitMimeType = "video/mp4";

    /// <summary> MIME type of media segments. </summary>
    public const string SegmentMimeType = "video/iso.segment";

    /// <summary>
    ///     A media playlist for <paramref name="plan"/>: <c>EXT-X-VERSION:7</c>, VOD, every segment as <c>{n}.m4s</c>, and
    ///     either one <c>EXT-X-MAP:URI="init.mp4"</c> (a single producer per rung) or, with
    ///     <paramref name="perSegmentInit"/>, an <c>EXT-X-MAP:URI="init/{n}.mp4"</c> before every segment (mixed
    ///     encoders within a rung).
    /// </summary>
    /// <param name="plan"> The session's plan. </param>
    /// <param name="perSegmentInit"> Per-segment init URIs. </param>
    public static string Media(SegmentPlan plan, bool perSegmentInit = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var text = new StringBuilder(256 + plan.Count * 32);
        Line(text, "#EXTM3U");
        Line(text, "#EXT-X-VERSION:7");
        Line(text, "#EXT-X-TARGETDURATION:" + plan.TargetDuration.ToString(CultureInfo.InvariantCulture));
        Line(text, "#EXT-X-MEDIA-SEQUENCE:0");
        Line(text, "#EXT-X-PLAYLIST-TYPE:VOD");
        Line(text, "#EXT-X-INDEPENDENT-SEGMENTS");
        if (!perSegmentInit) Line(text, "#EXT-X-MAP:URI=\"init.mp4\"");
        for (var n = 0; n < plan.Count; n++)
        {
            var index = n.ToString(CultureInfo.InvariantCulture);
            if (perSegmentInit) Line(text, "#EXT-X-MAP:URI=\"init/" + index + ".mp4\"");
            Line(text, "#EXTINF:" + plan.DurationOf(n).ToString("0.000000", CultureInfo.InvariantCulture) + ",");
            Line(text, index + ".m4s");
        }
        Line(text, "#EXT-X-ENDLIST");
        return text.ToString();
    }

    /// <summary>
    ///     A master playlist: one <c>EXT-X-MEDIA</c> per audio rendition (group <see cref="AudioGroup"/>) and one
    ///     <c>EXT-X-STREAM-INF</c> per variant with <c>BANDWIDTH</c> (= video peak + the largest audio rendition),
    ///     <c>AVERAGE-BANDWIDTH</c>, <c>CODECS</c> (video + every distinct audio codec), <c>RESOLUTION</c>,
    ///     <c>FRAME-RATE</c>, <c>VIDEO-RANGE</c> and <c>AUDIO</c>.
    /// </summary>
    /// <param name="variants"> Video variants, best first (hls.js re-sorts by bandwidth anyway). </param>
    /// <param name="audio"> Audio renditions. </param>
    public static string Master(IReadOnlyList<MasterVariant> variants, IReadOnlyList<MasterAudio> audio)
    {
        ArgumentNullException.ThrowIfNull(variants);
        ArgumentNullException.ThrowIfNull(audio);
        var text = new StringBuilder(512);
        Line(text, "#EXTM3U");
        Line(text, "#EXT-X-VERSION:7");
        Line(text, "#EXT-X-INDEPENDENT-SEGMENTS");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in audio)
        {
            var name = Name(a.Name);
            if (name.Length == 0) name = "Audio";
            var unique = name;
            for (var i = 2; !names.Add(unique); i++) unique = name + " (" + i.ToString(CultureInfo.InvariantCulture) + ")";
            var attrs = new List<string>
            {
                "TYPE=AUDIO", $"GROUP-ID=\"{AudioGroup}\"", $"NAME=\"{unique}\"",
            };
            if (Language(a.Language) is { } language) attrs.Add($"LANGUAGE=\"{language}\"");
            attrs.Add("DEFAULT=" + (a.IsDefault ? "YES" : "NO"));
            attrs.Add("AUTOSELECT=YES");
            attrs.Add("CHANNELS=\"" + Math.Max(1, a.Channels).ToString(CultureInfo.InvariantCulture) + "\"");
            attrs.Add($"URI=\"{a.Uri}\"");
            Line(text, "#EXT-X-MEDIA:" + string.Join(',', attrs));
        }

        var audioBits   = audio.Count == 0 ? 0 : audio.Max(a => a.BitsPerSecond);
        var audioCodecs = audio.Select(a => a.Codec).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).ToList();
        foreach (var v in variants)
        {
            var attrs = new List<string>
            {
                "BANDWIDTH=" + (v.PeakBitsPerSecond + audioBits).ToString(CultureInfo.InvariantCulture),
                "AVERAGE-BANDWIDTH=" + (v.AverageBitsPerSecond + audioBits).ToString(CultureInfo.InvariantCulture),
                "CODECS=\"" + string.Join(',', new[] { v.Codec }.Concat(audioCodecs)) + "\"",
                "RESOLUTION=" + v.Width.ToString(CultureInfo.InvariantCulture) + "x" + v.Height.ToString(CultureInfo.InvariantCulture),
                "FRAME-RATE=" + v.FrameRate.ToString("0.000", CultureInfo.InvariantCulture),
                "VIDEO-RANGE=" + v.Range switch { VideoRange.Pq => "PQ", VideoRange.Hlg => "HLG", _ => "SDR" },
            };
            if (audio.Count > 0) attrs.Add($"AUDIO=\"{AudioGroup}\"");
            Line(text, "#EXT-X-STREAM-INF:" + string.Join(',', attrs));
            Line(text, v.Uri);
        }
        return text.ToString();
    }

    /// <summary> Longest <c>NAME</c> written (characters). </summary>
    public const int MaxNameLength = 64;

    /// <summary>
    ///     A <c>NAME</c> quoted-string from file metadata (a stream title when the language is unknown): letters, digits,
    ///     spaces and <c>·()-_.,'&amp;+/:!?</c> only (a double quote becomes an apostrophe) — no quote, no <c>=</c> (a player's playlist validator rejects
    ///     <c>URI=</c> inside an attribute), no line or paragraph separator and no format character (U+2028 ends a line for
    ///     some parsers, which could then read an injected tag) — capped at <see cref="MaxNameLength"/>.
    /// </summary>
    internal static string Name(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var builder = new StringBuilder(Math.Min(value.Length, MaxNameLength));
        foreach (var c in value)
        {
            if (builder.Length >= MaxNameLength) break;
            var category = char.GetUnicodeCategory(c);
            if (category is System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
                         or System.Globalization.UnicodeCategory.SpaceSeparator or System.Globalization.UnicodeCategory.Format
                || c is '\t' or '\r' or '\n')
            {
                builder.Append(' ');
                continue;
            }
            if (c == '"') builder.Append('\'');                  // a quote ends the attribute: keep it as an apostrophe
            else if (char.IsLetterOrDigit(c) || c is ' ' or '·' or '(' or ')' or '-' or '_' or '.' or ',' or '\'' or '&' or '+' or '/' or ':' or '!' or '?')
                builder.Append(c);
        }
        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary> A <c>LANGUAGE</c> value: a BCP 47-shaped tag (<c>en</c>, <c>spa</c>, <c>pt-BR</c>) or nothing. </summary>
    internal static string? Language(string? value)
        => !string.IsNullOrWhiteSpace(value) && LanguageTag().IsMatch(value.Trim()) ? value.Trim() : null;

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LanguageTag();

    private static void Line(StringBuilder text, string line) => text.Append(line).Append('\n');
}
