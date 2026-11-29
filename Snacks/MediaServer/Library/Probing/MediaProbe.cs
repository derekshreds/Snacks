using System.Globalization;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.Library.Probing;

/// <summary> Result of probing one file. </summary>
/// <param name="Facts"> Mapped facts on success; <see langword="null"/> on failure. </param>
/// <param name="Error"> Why the probe failed (timeout, unreadable, no streams); <see langword="null"/> on success. </param>
public sealed record MediaProbeOutcome(ProbedFacts? Facts, string? Error)
{
    /// <summary> Whether the probe produced facts. </summary>
    public bool Succeeded => Facts != null;

    /// <summary> A failed outcome. </summary>
    public static MediaProbeOutcome Failed(string error) => new(null, error);
}

/// <summary>
///     The library's view of ffprobe: one call per file, never throws for a bad file (only for
///     cancellation of <c>cancellationToken</c>). Implemented over the transcoder's
///     <see cref="FfprobeService"/> (<see cref="FfprobeMediaProbe"/>); scanner tests use a fake.
/// </summary>
public interface IMediaProbe
{
    /// <summary> Probes <paramref name="path"/> and maps the result for a file of <paramref name="kind"/>. </summary>
    /// <param name="path"> Absolute file path. </param>
    /// <param name="kind"> Video or audio (audio also reads music tags). </param>
    /// <param name="cancellationToken"> Cancels the probe (scan shutdown); a per-file timeout is applied internally. </param>
    Task<MediaProbeOutcome> ProbeAsync(string path, LibraryFileKind kind, CancellationToken cancellationToken);
}

/// <summary>
///     <see cref="IMediaProbe"/> over the transcoder's <see cref="FfprobeService"/> (no second ffprobe
///     wrapper): <c>-show_streams -show_format -show_chapters</c>, plus a short frame probe for HDR10+
///     on PQ video without Dolby Vision. A per-file timeout (<see cref="Timeout"/>) bounds every call.
/// </summary>
public sealed class FfprobeMediaProbe : IMediaProbe
{
    private readonly FfprobeService _ffprobe;

    /// <summary> Creates the probe. </summary>
    /// <param name="ffprobe"> The transcoder's ffprobe wrapper. </param>
    public FfprobeMediaProbe(FfprobeService ffprobe)
    {
        ArgumentNullException.ThrowIfNull(ffprobe);
        _ffprobe = ffprobe;
    }

    /// <summary> Per-file timeout (default 2 minutes; ffprobe's own watchdog is 5). </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <inheritdoc/>
    public async Task<MediaProbeOutcome> ProbeAsync(string path, LibraryFileKind kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var probe = await _ffprobe.ProbeAsync(path, includeChapters: true, timeout.Token).ConfigureAwait(false);
            var facts = ProbeFactsMapper.Map(probe, path, kind);
            if (facts == null)
                return MediaProbeOutcome.Failed(File.Exists(path) ? "ffprobe returned no usable streams" : "file not found");

            if (facts.HasVideo && facts.HdrFormat == HdrFormat.Hdr10
                && await _ffprobe.HasHdr10PlusMetadataAsync(path, timeout.Token).ConfigureAwait(false))
                facts = facts with { HdrFormat = HdrFormat.Hdr10Plus };
            return new MediaProbeOutcome(facts, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return MediaProbeOutcome.Failed($"probe timed out after {Timeout.TotalSeconds:0} s");
        }
        catch (Exception ex)
        {
            return MediaProbeOutcome.Failed(Truncate(ex.Message, 500));
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>
///     Pure mapping of a <see cref="ProbeResult"/> to <see cref="ProbedFacts"/> (table-tested without
///     ffprobe). Returns <see langword="null"/> for an unusable probe (no streams, or no stream of the
///     file's kind) — callers keep the previous facts and retry.
/// </summary>
public static class ProbeFactsMapper
{
    /// <summary> ffprobe's side-data label of a Dolby Vision configuration record. </summary>
    public const string DolbyVisionSideDataType = Mp4SampleEntryOptions.DolbyVisionSideDataType;

    /// <summary>
    ///     Version of the mapping: bump when <see cref="Map"/> gives other facts for the same probe, so files cataloged before are
    ///     probed again (<c>MediaServerDatabase</c> records the version applied). 2 = the duration of the video and
    ///     audio streams, not a container duration a subtitle track stretched.
    /// </summary>
    public const int Revision = 2;

    /// <summary>
    ///     How far (seconds) the container's end may lie past the end of its video and audio before the container's duration is
    ///     not believed (rounding of the two never differs by this much).
    /// </summary>
    public const double ContainerOverrunTolerance = 1.0;

    private static readonly HashSet<string> ImageSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "hdmv_pgs_subtitle", "pgssub", "dvd_subtitle", "dvdsub", "dvb_subtitle", "dvbsub", "xsub",
    };

    /// <summary> Maps a probe of <paramref name="path"/>. </summary>
    /// <param name="probe"> The ffprobe result (may be the empty result of a failed run). </param>
    /// <param name="path"> The probed path (its extension refines the container name). </param>
    /// <param name="kind"> The file's kind. </param>
    public static ProbedFacts? Map(ProbeResult? probe, string path, LibraryFileKind kind)
    {
        if (probe == null || probe.Streams.Length == 0) return null;

        var video = probe.Streams.FirstOrDefault(s => s.CodecType == "video" && s.Disposition?.AttachedPic != 1);
        var audio = probe.Streams.Where(s => s.CodecType == "audio").ToList();
        if (kind == LibraryFileKind.Video && video == null) return null;
        if (kind == LibraryFileKind.Audio && audio.Count == 0) return null;

        var container = ContainerName(probe.Format.FormatName, path);
        var (duration, bitrate) = DurationOf(probe, container is "matroska" or "webm");

        var facts = new ProbedFacts
        {
            Container        = container,
            DurationSeconds  = duration,
            Bitrate          = bitrate,
            StartTimeSeconds = ParseDouble(probe.Format.StartTime),
            HasVideo         = video != null,
            HasAudio         = audio.Count > 0,
            AudioStreams     = audio.Select(MapAudio).ToList(),
            EmbeddedSubtitles = probe.Streams.Where(s => s.CodecType == "subtitle").Select(MapSubtitle).ToList(),
            Chapters         = MapChapters(probe.Chapters),
            MusicTags        = kind == LibraryFileKind.Audio ? MusicTrackTags.FromProbe(probe) : null,
        };

        if (video == null) return facts;

        var (hdr, dvProfile) = DetectHdr(video);
        var (sarNum, sarDen) = ParseRatio(video.SampleAspectRatio);
        return facts with
        {
            VideoCodec         = Blank(video.CodecName),
            VideoProfile       = Blank(video.Profile),
            VideoLevel         = video.Level > 0 ? video.Level : null,
            Width              = video.Width > 0 ? video.Width : null,
            Height             = video.Height > 0 ? video.Height : null,
            SarNum             = sarNum,
            SarDen             = sarDen,
            BitDepth           = BitDepth(video),
            PixelFormat        = Blank(video.PixFmt),
            FrameRate          = FrameRate(video.AvgFrameRate) ?? FrameRate(video.RFrameRate),
            ColorPrimaries     = Blank(video.ColorPrimaries),
            ColorTransfer      = Blank(video.ColorTransfer),
            ColorSpace         = Blank(video.ColorSpace),
            HdrFormat          = hdr,
            DolbyVisionProfile = dvProfile,
            DolbyVisionCompatibility = DolbyVisionCompatibilityOf(video),
            Rotation           = RotationOf(video),
            FieldOrder         = (video.FieldOrder ?? "").Trim().ToLowerInvariant() is ("progressive" or "tt" or "bb" or "tb" or "bt") and var order ? order : null,
        };
    }

    /// <summary>
    ///     The duration and overall bitrate of a probe. The container's duration (ffprobe's <c>format.duration</c>)
    ///     is believed unless its end lies more than <see cref="ContainerOverrunTolerance"/> past the end of the video and audio
    ///     streams (attached pictures, subtitles, attachments and data ignored): a subtitle event left open by ffmpeg's subtitle
    ///     encoders (<c>end = UINT32_MAX ms</c>, the common PGS → VobSub recipe) or a muxer's wrong Segment Duration otherwise
    ///     made a 60 s film a 49.7-day title. A stream's end is its start plus its duration, or — Matroska, whose streams carry no
    ///     duration — its statistics tag <c>DURATION</c> (its end timestamp, as the Segment Duration is). With the container's
    ///     duration rejected the bitrate is the file's size over the streams' duration. With no stream end known, the container's
    ///     duration stands; with neither, the longest stream duration (as before).
    /// </summary>
    /// <param name="probe"> The ffprobe result. </param>
    /// <param name="matroska"> Whether the container is Matroska/WebM (a duration that is an end timestamp). </param>
    public static (double? Duration, long? Bitrate) DurationOf(ProbeResult probe, bool matroska)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var format  = ParseDouble(probe.Format.Duration);
        var bitrate = ParseLong(probe.Format.BitRate);
        var start   = ParseDouble(probe.Format.StartTime) ?? 0;
        double? streamsEnd = null;
        foreach (var stream in probe.Streams)
        {
            if (stream.CodecType is not ("video" or "audio") || stream.Disposition?.AttachedPic == 1) continue;
            double? end = ParseDouble(stream.Duration) is > 0 and var length
                ? (ParseDouble(stream.StartTime) ?? start) + length
                : TagSeconds(stream.Tags?.Duration ?? stream.Tags?.DurationEng);
            if (end is > 0) streamsEnd = Math.Max(streamsEnd ?? 0, end.Value);
        }
        if (format is > 0)
        {
            // Matroska's duration is its end timestamp; other containers' run from the start time.
            var formatEnd = matroska ? format.Value : start + format.Value;
            if (streamsEnd is not { } avEnd || formatEnd <= avEnd + ContainerOverrunTolerance) return (format, bitrate);
            var corrected = matroska ? avEnd : avEnd - start;
            if (corrected <= 0) return (format, bitrate);
            var span = matroska ? avEnd - Math.Min(start, avEnd) : corrected;
            var size = ParseLong(probe.Format.Size);
            return (corrected, size is > 0 && span > 0 ? (long)Math.Round(size.Value * 8 / span) : null);
        }
        if (streamsEnd is { } end2 && end2 - (matroska ? 0 : start) is > 0 and var fromStreams) return (fromStreams, bitrate);
        return (probe.Streams.Select(s => ParseDouble(s.Duration)).Where(d => d is > 0).DefaultIfEmpty(null).Max(), bitrate);
    }

    /// <summary> Seconds of a Matroska <c>DURATION</c> tag (<c>H+:MM:SS.fraction</c>; hours may exceed 23), or null. </summary>
    /// <param name="value"> The tag. </param>
    public static double? TagSeconds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Trim().Split(':');
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59
            || !double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) || seconds >= 60)
            return null;
        var total = hours * 3600.0 + minutes * 60 + seconds;
        return double.IsFinite(total) && total > 0 ? total : null;
    }

    /// <summary>
    ///     The Dolby Vision base-layer signal compatibility id (0 = none, the IPT-coded profiles 5 and 10.0;
    ///     1 = HDR10; 2 = SDR; 4 = HLG; 6 = Blu-ray HDR10) from the stream's configuration record; null without one.
    /// </summary>
    /// <param name="video"> A video stream. </param>
    public static int? DolbyVisionCompatibilityOf(Snacks.Models.Stream video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var dovi = video.SideDataList?.FirstOrDefault(d =>
            string.Equals(d.SideDataType, DolbyVisionSideDataType, StringComparison.OrdinalIgnoreCase));
        return dovi is { DvProfile: > 0 } ? dovi.DvBlSignalCompatibilityId : null;
    }

    /// <summary>
    ///     The display rotation of a video stream — its "Display Matrix" side data snapped to a quarter turn
    ///     and normalized to 0, 90, 180 or 270 (counter-clockwise, as ffprobe reports it); null when the stream has none.
    ///     ffmpeg rotates decoded frames by it (autorotate), so a ±90° source is shown — and transcoded — at its swapped size.
    /// </summary>
    /// <param name="video"> A video stream. </param>
    public static int? RotationOf(Snacks.Models.Stream video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var matrix = video.SideDataList?.FirstOrDefault(d => d.Rotation is { } r && double.IsFinite(r));
        if (matrix?.Rotation is not { } degrees) return null;
        var quarter = (int)Math.Round(degrees / 90.0, MidpointRounding.AwayFromZero);
        var normalized = ((quarter % 4) + 4) % 4 * 90;
        return normalized == 0 ? null : normalized;
    }

    /// <summary>
    ///     HDR format of a video stream: Dolby Vision from its configuration record (profile included)
    ///     or a <c>dvh1</c>/<c>dvhe</c> tag; else PQ → HDR10 (HDR10+ needs a frame probe), HLG → HLG.
    /// </summary>
    public static (HdrFormat Format, int? DolbyVisionProfile) DetectHdr(Snacks.Models.Stream video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var dovi = video.SideDataList?.FirstOrDefault(d =>
            string.Equals(d.SideDataType, DolbyVisionSideDataType, StringComparison.OrdinalIgnoreCase));
        if (dovi != null)
            return (HdrFormat.DolbyVision, dovi.DvProfile > 0 ? dovi.DvProfile : null);
        var tag = video.CodecTagString?.ToLowerInvariant();
        if (tag is "dvh1" or "dvhe" or "dva1" or "dvav")
            return (HdrFormat.DolbyVision, null);

        return video.ColorTransfer?.ToLowerInvariant() switch
        {
            "smpte2084"    => (HdrFormat.Hdr10, null),
            "arib-std-b67" => (HdrFormat.Hlg, null),
            _              => (HdrFormat.None, null),
        };
    }

    /// <summary>
    ///     Container short name: the first token of ffprobe's <c>format_name</c>, refined by extension
    ///     where ffprobe reports a family (<c>mov,mp4,m4a…</c> → <c>mp4</c>/<c>m4a</c>/<c>mov</c>;
    ///     <c>matroska,webm</c> → <c>matroska</c>/<c>webm</c>).
    /// </summary>
    public static string? ContainerName(string? formatName, string path)
    {
        if (string.IsNullOrWhiteSpace(formatName)) return null;
        var tokens = formatName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var extension = LibraryPaths.GetExtension(LibraryPaths.GetFileName(path)).TrimStart('.').ToLowerInvariant();
        if (tokens.Contains("mp4") || tokens.Contains("mov"))
        {
            return extension switch
            {
                "mp4" or "m4v" => "mp4",
                "m4a" or "m4b" => "m4a",
                "3gp"          => "3gp",
                "mov"          => "mov",
                _              => tokens[0],
            };
        }
        if (tokens.Contains("matroska"))
            return extension == "webm" ? "webm" : "matroska";
        var name = tokens.Length == 0 ? null : tokens[0];
        return name is { Length: > 64 } ? name[..64] : name;
    }

    private static StoredAudioStream MapAudio(Snacks.Models.Stream stream) => new()
    {
        Index    = stream.Index,
        Codec    = stream.CodecName ?? "",
        Profile  = Blank(stream.Profile),
        Channels = stream.Channels,
        Layout   = Blank(stream.ChannelLayout),
        Language = Blank(stream.Tags?.Language),
        Title    = Blank(stream.Tags?.Title),
        Default  = stream.Disposition?.Default == 1,
        Forced   = stream.Disposition?.Forced == 1,
        Bitrate  = ParseLong(stream.BitRate),
    };

    private static StoredSubtitleStream MapSubtitle(Snacks.Models.Stream stream) => new()
    {
        Id              = "e" + stream.Index.ToString(CultureInfo.InvariantCulture),
        Source          = SubtitleStreams.EmbeddedSource,
        Index           = stream.Index,
        Codec           = stream.CodecName ?? "",
        Language        = Blank(stream.Tags?.Language),
        Title           = Blank(stream.Tags?.Title),
        Forced          = stream.Disposition?.Forced == 1,
        Default         = stream.Disposition?.Default == 1,
        HearingImpaired = stream.Disposition?.HearingImpaired == 1,
        ImageBased      = ImageSubtitleCodecs.Contains(stream.CodecName ?? ""),
    };

    private static IReadOnlyList<StoredChapter> MapChapters(Chapter[]? chapters)
    {
        if (chapters == null || chapters.Length == 0) return [];
        var list = new List<StoredChapter>(chapters.Length);
        foreach (var chapter in chapters)
        {
            var start = ParseDouble(chapter.StartTime);
            var end   = ParseDouble(chapter.EndTime);
            if (start == null || end == null || end < start) continue;
            list.Add(new StoredChapter(Math.Round(start.Value, 3), Math.Round(end.Value, 3), Blank(chapter.Tags?.Title)));
        }
        return list.OrderBy(c => c.Start).ToList();
    }

    private static int? BitDepth(Snacks.Models.Stream video)
    {
        if (int.TryParse(video.BitsPerRawSample, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bits) && bits is > 0 and <= 16)
            return bits;
        var pix = video.PixFmt?.ToLowerInvariant();
        if (string.IsNullOrEmpty(pix)) return null;
        if (pix.Contains("p16") || pix.Contains("16le") || pix.Contains("16be")) return 16;
        if (pix.Contains("12le") || pix.Contains("12be") || pix.Contains("p12")) return 12;
        if (pix.Contains("10le") || pix.Contains("10be") || pix.Contains("p010") || pix.Contains("p10")) return 10;
        return 8;
    }

    private static (int?, int?) ParseRatio(string? ratio)
    {
        if (string.IsNullOrEmpty(ratio)) return (null, null);
        var parts = ratio.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var den)
            || num <= 0 || den <= 0)
            return (null, null);
        return (num, den);
    }

    private static double? FrameRate(string? rate)
    {
        if (string.IsNullOrEmpty(rate)) return null;
        var parts = rate.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
            && num > 0 && den > 0)
            return Math.Round(num / den, 3);
        return ParseDouble(rate) is > 0 and var value ? Math.Round(value, 3) : null;
    }

    private static double? ParseDouble(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;

    private static long? ParseLong(string? value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
