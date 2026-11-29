using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary>
///     What the server needs to know about an ASS/SSA script it serves as is — whether it looks like one, whether
///     it is <b>styled</b> (positioned, coloured or typeset, which the WebVTT conversion loses: <see cref="WebVttSanitizer"/> keeps
///     only bold, italic and underline), and its event times kept at or after 0 when a timeline shift moved one before it. Pure.
/// </summary>
public static partial class AssScript
{
    /// <summary> Override tags the WebVTT conversion keeps (or that change nothing): a script using only these is plain. </summary>
    private static readonly HashSet<string> PlainTags = new(StringComparer.OrdinalIgnoreCase) { "b", "i", "u", "s", "r" };

    /// <summary> Whether <paramref name="text"/> starts like an ASS/SSA script (a <c>[Script Info]</c> section, BOM and blank lines allowed). </summary>
    /// <param name="text"> A file's text. </param>
    public static bool LooksLikeScript(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var head = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        return head.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Whether <paramref name="text"/> is styled: an event uses an override tag beyond bold, italic, underline, strike-out and
    ///     reset (a position, a move, an alignment, a clip, a colour, a font, a size, a border, a fade, a transform, karaoke, a
    ///     drawing …), or a style it declares is aligned anywhere but bottom centre (alignment 2) — a sign or a top line.
    /// </summary>
    /// <param name="text"> The script. </param>
    public static bool IsStyled(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[]? format = null;
        var section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line.ToLowerInvariant(); format = null; continue; }
            if (section is "[v4+ styles]" or "[v4 styles]")
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                    format = line[7..].Split(',').Select(f => f.Trim().ToLowerInvariant()).ToArray();
                else if (line.StartsWith("Style:", StringComparison.OrdinalIgnoreCase) && format is { } columns
                         && Array.IndexOf(columns, "alignment") is >= 0 and var at && line[6..].Split(',') is { } values && values.Length > at
                         && int.TryParse(values[at].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var alignment)
                         && alignment != 2)                                     // 2 = bottom centre in ASS and in SSA v4
                    return true;
                continue;
            }
            if (section != "[events]" || !line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (Match block in OverrideBlock().Matches(line))
            foreach (Match tag in OverrideTag().Matches(block.Value))
                if (!PlainTags.Contains(tag.Groups["name"].Value)) return true;
        }
        return false;
    }

    /// <summary>
    ///     <paramref name="text"/> with every event time ffmpeg wrote before 0 (it prints them as <c>0:00:00.-50</c> when a timeline
    ///     shift moves an event before the playback's start) set to 0; an event that then ends at 0 is dropped.
    /// </summary>
    /// <param name="text"> The script ffmpeg wrote. </param>
    public static string ClampTimes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains(".-", StringComparison.Ordinal) && !text.Contains(":-", StringComparison.Ordinal)) return text;
        var output = new StringBuilder(text.Length);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                var fields = line[9..].Split(',', 4);
                if (fields.Length == 4)
                {
                    var start = fields[1].Contains('-') ? "0:00:00.00" : fields[1];
                    var end = fields[2].Contains('-') ? "0:00:00.00" : fields[2];
                    if (end.Trim() == "0:00:00.00") continue;                   // over before the playback starts
                    line = "Dialogue:" + fields[0] + "," + start + "," + end + "," + fields[3];
                }
            }
            output.Append(line).Append('\n');
        }
        return output.ToString().TrimEnd('\n') + (text.EndsWith('\n') ? "\n" : "");
    }

    [GeneratedRegex(@"\{[^}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex OverrideBlock();

    [GeneratedRegex(@"\\(?<name>[0-9]?[a-zA-Z]+)", RegexOptions.CultureInvariant)]
    private static partial Regex OverrideTag();
}

/// <summary>
///     One font attachment of a video that a player may load to render its ASS subtitles
///     (<c>GET …/sessions/{id}/fonts/{ordinal}</c>). Identified by its position in the file's list, never by a name a client sends.
/// </summary>
/// <param name="Ordinal"> Its position in the file's font list (the URL's number). </param>
/// <param name="StreamIndex"> The attachment's ffprobe stream index. </param>
/// <param name="Name"> A display name (the attachment's file name, letters, digits, dots, dashes and underscores only). </param>
/// <param name="ContentType"> <c>font/ttf</c>, <c>font/otf</c>, <c>font/collection</c>, <c>font/woff</c> or <c>font/woff2</c>. </param>
/// <param name="Size"> Its size (bytes). </param>
public sealed record SubtitleFont(int Ordinal, int StreamIndex, string Name, string ContentType, long Size)
{
    /// <summary> The font content type of an attachment from its MIME type or file extension, or null when it is no font. </summary>
    /// <param name="mimeType"> The attachment's <c>mimetype</c> tag. </param>
    /// <param name="fileName"> The attachment's <c>filename</c> tag. </param>
    public static string? ContentTypeOf(string? mimeType, string? fileName)
    {
        var byExtension = Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
        {
            ".ttf"   => "font/ttf",
            ".otf"   => "font/otf",
            ".ttc"   => "font/collection",
            ".woff"  => "font/woff",
            ".woff2" => "font/woff2",
            _        => null,
        };
        var byType = (mimeType ?? "").Trim().ToLowerInvariant() switch
        {
            "application/x-truetype-font" or "application/x-font-ttf" or "font/ttf" or "font/sfnt" or "application/font-sfnt" => "font/ttf",
            "application/vnd.ms-opentype" or "application/x-font-otf" or "font/otf"                                          => "font/otf",
            "font/collection"                                                                                                 => "font/collection",
            "font/woff" or "application/font-woff"                                                                            => "font/woff",
            "font/woff2"                                                                                                      => "font/woff2",
            _                                                                                                                 => null,
        };
        return byExtension ?? byType;
    }

    /// <summary> Whether <paramref name="head"/> (a file's first four bytes) is a TrueType, OpenType, collection or WOFF signature. </summary>
    /// <param name="head"> The first bytes. </param>
    public static bool LooksLikeFont(ReadOnlySpan<byte> head)
        => head.Length >= 4 && (head[..4].SequenceEqual(new byte[] { 0, 1, 0, 0 }) || head[..4].SequenceEqual("OTTO"u8) || head[..4].SequenceEqual("true"u8)
                                || head[..4].SequenceEqual("ttcf"u8) || head[..4].SequenceEqual("wOFF"u8) || head[..4].SequenceEqual("wOF2"u8));

    /// <summary> A display name from an attachment's file name: its safe characters, at most 64, else <c>font-{n}</c>. </summary>
    /// <param name="fileName"> The attachment's <c>filename</c> tag. </param>
    /// <param name="ordinal"> Its position. </param>
    /// <param name="contentType"> Its content type. </param>
    public static string SafeName(string? fileName, int ordinal, string contentType)
    {
        var name = new string(Path.GetFileName(fileName ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').Take(64).ToArray());
        return name.Trim('.').Length > 0 ? name : "font-" + ordinal.ToString(CultureInfo.InvariantCulture) + (contentType switch
        {
            "font/otf" => ".otf", "font/collection" => ".ttc", "font/woff" => ".woff", "font/woff2" => ".woff2", _ => ".ttf",
        });
    }
}
