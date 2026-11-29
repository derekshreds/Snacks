using System.Text;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary>
///     Cleans ffmpeg's WebVTT output so every player parses it the same way. ffmpeg (<c>-c:s webvtt</c>)
///     converts SRT/ASS/SSA/mov_text cues and ASS bold/italic/underline to <c>&lt;b&gt;</c>/<c>&lt;i&gt;</c>/<c>&lt;u&gt;</c>,
///     but passes through what WebVTT reserves or cannot show: unescaped <c>&amp;</c> and <c>&lt;</c>, SRT
///     <c>&lt;font&gt;</c> tags, leftover <c>{…}</c> ASS override blocks, and the vector commands of ASS drawings
///     (<c>{\p1}m 0 0 l 100 0 …</c>), which would appear as text. Positioning and styles are dropped (signs become
///     ordinary cues); timings are kept exactly. Pure.
/// </summary>
public static partial class WebVttSanitizer
{
    /// <summary> Tags kept (WebVTT's basic formatting). </summary>
    private static readonly HashSet<string> KeptTags = new(StringComparer.OrdinalIgnoreCase) { "b", "i", "u" };

    /// <summary> Markup removed with its brackets (SRT/HTML-ish and WebVTT voice/class spans). </summary>
    private static readonly HashSet<string> StrippedTags = new(StringComparer.OrdinalIgnoreCase) { "font", "span", "c", "v", "lang", "ruby", "rt", "br", "s" };

    /// <summary> Longest cue line kept (characters); a longer one is cut — no subtitle line is that long. </summary>
    public const int MaxLineLength = 1024;

    /// <summary> Most cues kept per track (a three-hour film has a few thousand; karaoke effects tens of thousands). </summary>
    public const int MaxCues = 200_000;

    /// <summary> Returns a clean WebVTT document: header, then every cue with a non-empty payload. </summary>
    /// <param name="vtt"> ffmpeg's output. </param>
    /// <param name="cancellationToken"> Checked between cues (the conversion's timeout and cancellation). </param>
    public static string Sanitize(string vtt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vtt);
        var text   = vtt.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿');
        var blocks = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var output = new StringBuilder("WEBVTT\n");
        var cues   = 0;
        foreach (var block in blocks)
        {
            if (cues >= MaxCues) break;
            cancellationToken.ThrowIfCancellationRequested();
            var lines = block.Split('\n');
            var timing = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (timing < 0) continue;                                  // header, NOTE, STYLE, REGION
            var payload = new List<string>();
            for (var i = timing + 1; i < lines.Length; i++)
            {
                var raw  = lines[i].Length > MaxLineLength ? lines[i][..MaxLineLength] : lines[i];
                var line = CleanLine(raw);
                if (line.Length > 0) payload.Add(line);
            }
            if (payload.Count == 0 || payload.All(IsAssDrawing)) continue;
            output.Append('\n').Append(lines[timing].Trim()).Append('\n');
            foreach (var line in payload) output.Append(line).Append('\n');
            cues++;
        }
        return cues == 0 ? "WEBVTT\n" : output.ToString();
    }

    /// <summary> Longest markup tag looked for (kept and stripped tag names are short; <c>&lt;font color="…"&gt;</c> fits). </summary>
    private const int MaxTagLength = 64;

    /// <summary> Longest character reference (<c>&amp;#x10FFFF;</c>, named ones up to 32 letters). </summary>
    private const int MaxEntityLength = 40;

    /// <summary>
    ///     One payload line: override blocks removed, markup reduced to b/i/u, reserved characters escaped. Linear in the
    ///     line's length: a tag's <c>&gt;</c> and an entity's <c>;</c> are only looked for within a short window, and the
    ///     entity pattern is anchored where it starts (a line of 10⁶ '&amp;' or '&lt;' must not take quadratic time).
    /// </summary>
    internal static string CleanLine(string line)
    {
        var withoutOverrides = AssOverride().Replace(line, "");
        var result = new StringBuilder(withoutOverrides.Length + 8);
        var i = 0;
        while (i < withoutOverrides.Length)
        {
            var c = withoutOverrides[i];
            if (c == '<')
            {
                var close = withoutOverrides.IndexOf('>', i + 1, Math.Min(MaxTagLength, withoutOverrides.Length - i - 1));
                if (close > i)
                {
                    var tag  = withoutOverrides[(i + 1)..close];
                    var name = TagName(tag);
                    if (name != null && KeptTags.Contains(name))
                    {
                        result.Append(tag.StartsWith('/') ? "</" + name.ToLowerInvariant() + ">" : "<" + name.ToLowerInvariant() + ">");
                        i = close + 1;
                        continue;
                    }
                    if (name != null && StrippedTags.Contains(name))
                    {
                        i = close + 1;
                        continue;
                    }
                }
                result.Append("&lt;");
                i++;
                continue;
            }
            if (c == '&')
            {
                var entity = Entity().Match(withoutOverrides, i, Math.Min(MaxEntityLength, withoutOverrides.Length - i));
                result.Append(entity.Success ? entity.Value : "&amp;");
                i += entity.Success ? entity.Length : 1;
                continue;
            }
            result.Append(c);
            i++;
        }
        // "-->" may not appear in cue text; ASS hard spaces are plain spaces here.
        return result.ToString().Replace("-->", "->", StringComparison.Ordinal).Replace("\\h", " ", StringComparison.Ordinal).Trim();
    }

    /// <summary> Whether a line is only ASS vector drawing commands (<c>m 0 0 l 100 0 100 100</c>). </summary>
    internal static bool IsAssDrawing(string line) => AssDrawing().IsMatch(line);

    private static string? TagName(string tag)
    {
        var body = tag.TrimStart('/');
        var end  = 0;
        while (end < body.Length && char.IsAsciiLetter(body[end])) end++;
        return end == 0 ? null : body[..end];
    }

    [GeneratedRegex(@"\{[^{}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex AssOverride();

    /// <summary> A character reference starting exactly where the match begins (<c>\G</c>; searched within a short window). </summary>
    [GeneratedRegex(@"\G&(#[0-9]{1,7}|#x[0-9A-Fa-f]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});", RegexOptions.CultureInvariant)]
    private static partial Regex Entity();

    [GeneratedRegex(@"^\s*(?:[mnlbspc](?:\s+-?\d+(?:\.\d+)?)+\s*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex AssDrawing();
}
