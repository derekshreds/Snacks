using System.Text.Json;
using System.Text.Json.Serialization;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.Probing;

/******************************************************************
 *  Stored JSON shapes (LibraryFile.*Json columns)
 *
 *  camelCase, nulls omitted. Read back by the playback decider
 *  and the player API; field names are part of the stored data,
 *  so only add, never rename.
 ******************************************************************/

/// <summary> One audio stream of a file (<c>LibraryFile.AudioStreamsJson</c> entry). </summary>
public sealed record StoredAudioStream
{
    /// <summary> ffprobe stream index in the file. </summary>
    public int Index { get; init; }

    /// <summary> Codec name (<c>aac</c>, <c>eac3</c>, <c>truehd</c>…). </summary>
    public string Codec { get; init; } = "";

    /// <summary> Codec profile (<c>LC</c>, <c>Dolby Digital Plus + Dolby Atmos</c>…). </summary>
    public string? Profile { get; init; }

    /// <summary> Channel count. </summary>
    public int Channels { get; init; }

    /// <summary> Channel layout (<c>5.1(side)</c>). </summary>
    public string? Layout { get; init; }

    /// <summary> Language tag as stored in the container. </summary>
    public string? Language { get; init; }

    /// <summary> Stream title. </summary>
    public string? Title { get; init; }

    /// <summary> Default disposition. </summary>
    public bool Default { get; init; }

    /// <summary> Forced disposition. </summary>
    public bool Forced { get; init; }

    /// <summary> Stream bitrate in bits per second, if reported. </summary>
    public long? Bitrate { get; init; }
}

/// <summary> One subtitle track (<c>LibraryFile.SubtitleStreamsJson</c> entry): embedded or a sidecar file. </summary>
public sealed record StoredSubtitleStream
{
    /// <summary> API id: <c>e{streamIndex}</c> for embedded tracks, the sidecar's <c>StableId</c> otherwise. </summary>
    public string Id { get; init; } = "";

    /// <summary> <c>embedded</c> or <c>sidecar</c>. </summary>
    public string Source { get; init; } = "";

    /// <summary> ffprobe stream index (embedded only). </summary>
    public int? Index { get; init; }

    /// <summary> Sidecar file name (sidecar only). </summary>
    public string? File { get; init; }

    /// <summary> Companion file of a VobSub pair (<c>.sub</c> next to the <c>.idx</c>), sidecar only. </summary>
    public string? Companion { get; init; }

    /// <summary> Codec (embedded: ffprobe codec name; sidecar: format, e.g. <c>srt</c>, <c>pgs</c>). </summary>
    public string Codec { get; init; } = "";

    /// <summary> Language (ISO 639-2/B for sidecars; as tagged for embedded tracks). </summary>
    public string? Language { get; init; }

    /// <summary> Title / label. </summary>
    public string? Title { get; init; }

    /// <summary> Forced flag. </summary>
    public bool Forced { get; init; }

    /// <summary> Default flag. </summary>
    public bool Default { get; init; }

    /// <summary> SDH / hearing-impaired flag. </summary>
    public bool HearingImpaired { get; init; }

    /// <summary> Image-based (PGS, VobSub, DVB): needs burn-in. </summary>
    public bool ImageBased { get; init; }
}

/// <summary> One chapter (<c>LibraryFile.ChaptersJson</c> entry), seconds on the playback timeline (source PTS). </summary>
/// <param name="Start"> Start in seconds. </param>
/// <param name="End"> End in seconds. </param>
/// <param name="Title"> Chapter title, if any. </param>
public sealed record StoredChapter(double Start, double End, string? Title);

/// <summary> Serialization helpers for the stored JSON columns. </summary>
public static class StoredJson
{
    /// <summary> Options used for every stored column (camelCase, nulls omitted, compact). </summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented          = false,
    };

    /// <summary> Serializes a list, or returns <see langword="null"/> for an empty one. </summary>
    public static string? SerializeList<T>(IReadOnlyCollection<T> items)
        => items.Count == 0 ? null : JsonSerializer.Serialize(items, Options);

    /// <summary> Deserializes a stored list; malformed or empty input yields an empty list. </summary>
    public static IReadOnlyList<T> DeserializeList<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<T>>(json, Options) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary> Serializes cleaned music tags for <c>LibraryFile.MusicTagsJson</c>. </summary>
    public static string SerializeTags(MusicTrackTags tags) => JsonSerializer.Serialize(tags, Options);

    /// <summary> Reads <c>LibraryFile.MusicTagsJson</c>; <see langword="null"/> when absent or malformed. </summary>
    public static MusicTrackTags? DeserializeTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<MusicTrackTags>(json, Options); }
        catch (JsonException) { return null; }
    }
}

/******************************************************************
 *  Probe facts
 ******************************************************************/

/// <summary>
///     Everything a successful probe contributes to a <see cref="LibraryFile"/>. Built by
///     <see cref="ProbeFactsMapper.Map"/>; applied with <see cref="ApplyTo"/>. Sidecar subtitles are
///     not part of it (they come from the directory listing on every scan).
/// </summary>
public sealed record ProbedFacts
{
    /// <summary> Container short name (<c>matroska</c>, <c>mp4</c>, <c>mov</c>, <c>flac</c>…). </summary>
    public string? Container { get; init; }

    /// <summary> Duration in seconds. </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> Overall bitrate (bits per second). </summary>
    public long? Bitrate { get; init; }

    /// <summary> Container start time in seconds. </summary>
    public double? StartTimeSeconds { get; init; }

    /// <summary> Whether a real (non cover-art) video stream exists. </summary>
    public bool HasVideo { get; init; }

    /// <summary> Whether an audio stream exists. </summary>
    public bool HasAudio { get; init; }

    /// <summary> Primary video codec. </summary>
    public string? VideoCodec { get; init; }

    /// <summary> Video profile. </summary>
    public string? VideoProfile { get; init; }

    /// <summary> Video level (ffprobe units). </summary>
    public int? VideoLevel { get; init; }

    /// <summary> Width in pixels. </summary>
    public int? Width { get; init; }

    /// <summary> Height in pixels. </summary>
    public int? Height { get; init; }

    /// <summary> Sample aspect ratio numerator. </summary>
    public int? SarNum { get; init; }

    /// <summary> Sample aspect ratio denominator. </summary>
    public int? SarDen { get; init; }

    /// <summary> Bit depth. </summary>
    public int? BitDepth { get; init; }

    /// <summary> Pixel format. </summary>
    public string? PixelFormat { get; init; }

    /// <summary> Average frame rate. </summary>
    public double? FrameRate { get; init; }

    /// <summary> Color primaries. </summary>
    public string? ColorPrimaries { get; init; }

    /// <summary> Transfer characteristics. </summary>
    public string? ColorTransfer { get; init; }

    /// <summary> Matrix coefficients. </summary>
    public string? ColorSpace { get; init; }

    /// <summary> HDR format. </summary>
    public HdrFormat HdrFormat { get; init; }

    /// <summary> Dolby Vision profile when <see cref="HdrFormat"/> is Dolby Vision. </summary>
    public int? DolbyVisionProfile { get; init; }

    /// <summary> Dolby Vision base-layer signal compatibility id (0 = no compatible base layer) when the stream has a configuration record. </summary>
    public int? DolbyVisionCompatibility { get; init; }

    /// <summary> Display rotation (90, 180 or 270, counter-clockwise); null when the video is shown as coded. </summary>
    public int? Rotation { get; init; }

    /// <summary> ffprobe <c>field_order</c> (<c>progressive</c>, <c>tt</c>, <c>bb</c>, <c>tb</c>, <c>bt</c>); null when unknown. </summary>
    public string? FieldOrder { get; init; }

    /// <summary> Audio streams in file order. </summary>
    public IReadOnlyList<StoredAudioStream> AudioStreams { get; init; } = [];

    /// <summary> Embedded subtitle streams in file order. </summary>
    public IReadOnlyList<StoredSubtitleStream> EmbeddedSubtitles { get; init; } = [];

    /// <summary> Chapters. </summary>
    public IReadOnlyList<StoredChapter> Chapters { get; init; } = [];

    /// <summary> Music tags (audio files only; <see langword="null"/> when none could be read). </summary>
    public MusicTrackTags? MusicTags { get; init; }

    /// <summary> Copies the facts onto <paramref name="file"/>, merging the embedded subtitles with its current sidecars. </summary>
    /// <param name="file"> The tracked row. </param>
    public void ApplyTo(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        file.Container          = Container;
        file.DurationSeconds    = DurationSeconds;
        file.Bitrate            = Bitrate;
        file.StartTimeSeconds   = StartTimeSeconds;
        file.VideoCodec         = VideoCodec;
        file.VideoProfile       = VideoProfile;
        file.VideoLevel         = VideoLevel;
        file.Width              = Width;
        file.Height             = Height;
        file.SarNum             = SarNum;
        file.SarDen             = SarDen;
        file.BitDepth           = BitDepth;
        file.PixelFormat        = PixelFormat;
        file.FrameRate          = FrameRate;
        file.ColorPrimaries     = ColorPrimaries;
        file.ColorTransfer      = ColorTransfer;
        file.ColorSpace         = ColorSpace;
        file.HdrFormat          = HdrFormat;
        file.DolbyVisionProfile = DolbyVisionProfile;
        file.DolbyVisionCompatibility = DolbyVisionCompatibility;
        file.Rotation           = Rotation;
        file.FieldOrder         = FieldOrder;
        file.AudioStreamsJson   = StoredJson.SerializeList(AudioStreams);
        file.ChaptersJson       = StoredJson.SerializeList(Chapters);
        file.SubtitleStreamsJson = SubtitleStreams.WithEmbedded(file.SubtitleStreamsJson, EmbeddedSubtitles);
        if (file.Kind == LibraryFileKind.Audio)
            file.MusicTagsJson = MusicTags == null ? null : StoredJson.SerializeTags(MusicTags);
    }
}

/// <summary>
///     Maintenance of <c>LibraryFile.SubtitleStreamsJson</c>: embedded entries come from the probe,
///     sidecar entries from the directory listing of every scan; each side is replaced independently.
/// </summary>
public static class SubtitleStreams
{
    /// <summary> Source discriminator of embedded tracks. </summary>
    public const string EmbeddedSource = "embedded";

    /// <summary> Source discriminator of sidecar files. </summary>
    public const string SidecarSource = "sidecar";

    /// <summary> Replaces the embedded entries of <paramref name="json"/>, keeping its sidecars. </summary>
    public static string? WithEmbedded(string? json, IReadOnlyList<StoredSubtitleStream> embedded)
    {
        var sidecars = StoredJson.DeserializeList<StoredSubtitleStream>(json).Where(s => s.Source == SidecarSource);
        return StoredJson.SerializeList(embedded.Concat(sidecars).ToList());
    }

    /// <summary> Replaces the sidecar entries of <paramref name="json"/>, keeping its embedded tracks. </summary>
    public static string? WithSidecars(string? json, IReadOnlyList<SidecarSubtitle> sidecars)
    {
        var embedded = StoredJson.DeserializeList<StoredSubtitleStream>(json).Where(s => s.Source == EmbeddedSource);
        return StoredJson.SerializeList(embedded.Concat(sidecars.Select(ToStored)).ToList());
    }

    /// <summary> Stored form of a sidecar. </summary>
    public static StoredSubtitleStream ToStored(SidecarSubtitle sidecar) => new()
    {
        Id              = sidecar.StableId,
        Source          = SidecarSource,
        File            = sidecar.FileName,
        Companion       = sidecar.CompanionFileName,
        Codec           = sidecar.Format.ToString().ToLowerInvariant(),
        Language        = sidecar.Language,
        Title           = sidecar.Label,
        Forced          = sidecar.Forced,
        Default         = sidecar.Default,
        HearingImpaired = sidecar.HearingImpaired,
        ImageBased      = sidecar.IsImageBased,
    };

    /// <summary>
    ///     Signature of a sidecar set (0 when empty), stored in <c>LibraryFile.SidecarSignature</c> so
    ///     unchanged sidecars cost no JSON parsing or write on a rescan.
    /// </summary>
    public static long Signature(IReadOnlyList<SidecarSubtitle> sidecars)
    {
        if (sidecars.Count == 0) return 0;
        var text = string.Join('\n', sidecars.Select(s =>
            $"{s.FileName}|{s.CompanionFileName}|{s.Format}|{s.Language}|{s.Forced}|{s.HearingImpaired}|{s.Default}|{s.Label}"));
        var hash = System.IO.Hashing.XxHash64.HashToUInt64(System.Text.Encoding.UTF8.GetBytes(text));
        var signature = unchecked((long)hash);
        return signature == 0 ? 1 : signature;
    }
}
