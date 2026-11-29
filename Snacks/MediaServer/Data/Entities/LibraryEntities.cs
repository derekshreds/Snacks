namespace Snacks.MediaServer.Data;

/// <summary>
///     A media-server library: a named set of folders of one <see cref="LibraryKind"/>.
///     Independent of the transcoder's watched folders.
/// </summary>
public sealed class Library
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> Display name shown to administrators and players. </summary>
    public string Name { get; set; } = "";

    /// <summary> Whether the library holds video (movies/shows) or music. </summary>
    public LibraryKind Kind { get; set; }

    /// <summary> JSON array of absolute root folders (<c>["/media/movies"]</c>). </summary>
    public string FoldersJson { get; set; } = "[]";

    /// <summary> Minutes between scheduled scans; <c>0</c> = manual only. </summary>
    public int ScanIntervalMinutes { get; set; } = 360;

    /// <summary> Whether idle trickplay generation backfills this library. </summary>
    public bool TrickplayEnabled { get; set; }

    /// <summary> UTC creation time. </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary> UTC start of the most recent scan. </summary>
    public DateTime? LastScanStartedAt { get; set; }

    /// <summary> UTC completion of the most recent scan. </summary>
    public DateTime? LastScanCompletedAt { get; set; }

    /// <summary> Failure of the most recent scan, if it failed. </summary>
    public string? LastScanError { get; set; }

    /// <summary> Non-fatal warning of the most recent scan (e.g. missing-file guard tripped). </summary>
    public string? LastScanWarning { get; set; }

    /// <summary>
    ///     Monotonic change counter: bumped in the same transaction as every committed library
    ///     change (files, links, availability), never by a no-change scan. Published as
    ///     <c>library.changed { libraryId, revision }</c>.
    /// </summary>
    public long Revision { get; set; }
}

/// <summary>
///     One physical file, identified by <see cref="PathKey"/>. Rebinding (rename, move,
///     re-encode) updates the row in place so its <see cref="Id"/> — and every catalog link,
///     version choice and history row pointing at it — survives.
/// </summary>
public sealed class LibraryFile
{
    /// <summary> Primary key; stable across rebinds. </summary>
    public int Id { get; set; }

    /// <summary> Absolute path exactly as found on disk. </summary>
    public string Path { get; set; } = "";

    /// <summary>
    ///     Lookup key: <see cref="Path"/> NFC-normalized and, on case-insensitive platforms
    ///     (Windows, macOS), case-folded. Unique.
    /// </summary>
    public string PathKey { get; set; } = "";

    /// <summary> Absolute parent directory. </summary>
    public string Directory { get; set; } = "";

    /// <summary> File name with extension. </summary>
    public string FileName { get; set; } = "";

    /// <summary> Size in bytes at the last scan. </summary>
    public long Size { get; set; }

    /// <summary> Last-write time (UTC ticks) at the last scan. </summary>
    public long Mtime { get; set; }

    /// <summary>
    ///     xxHash64 over size + first/last 64 KiB (stored as a signed 64-bit value), computed for
    ///     new files and used to recognise moves/renames. <see langword="null"/> when not computed.
    /// </summary>
    public long? Fingerprint { get; set; }

    /// <summary> Probed container short name (e.g. <c>matroska</c>, <c>mov</c>). </summary>
    public string? Container { get; set; }

    /// <summary> Probed duration in seconds. </summary>
    public double? DurationSeconds { get; set; }

    /// <summary> Overall bitrate in bits per second. </summary>
    public long? Bitrate { get; set; }

    /// <summary> Video or audio-only file. </summary>
    public LibraryFileKind Kind { get; set; }

    /// <summary> Primary video codec (e.g. <c>hevc</c>). </summary>
    public string? VideoCodec { get; set; }

    /// <summary> Video codec profile (e.g. <c>Main 10</c>). </summary>
    public string? VideoProfile { get; set; }

    /// <summary> Video codec level as reported by ffprobe (e.g. <c>150</c>). </summary>
    public int? VideoLevel { get; set; }

    /// <summary> Coded width in pixels. </summary>
    public int? Width { get; set; }

    /// <summary> Coded height in pixels. </summary>
    public int? Height { get; set; }

    /// <summary> Sample-aspect-ratio numerator (anamorphic sources). </summary>
    public int? SarNum { get; set; }

    /// <summary> Sample-aspect-ratio denominator. </summary>
    public int? SarDen { get; set; }

    /// <summary> Bit depth of the video stream. </summary>
    public int? BitDepth { get; set; }

    /// <summary> Pixel format (e.g. <c>yuv420p10le</c>). </summary>
    public string? PixelFormat { get; set; }

    /// <summary> Average frame rate in frames per second. </summary>
    public double? FrameRate { get; set; }

    /// <summary> Color primaries (e.g. <c>bt2020</c>). </summary>
    public string? ColorPrimaries { get; set; }

    /// <summary> Transfer characteristics (e.g. <c>smpte2084</c>). </summary>
    public string? ColorTransfer { get; set; }

    /// <summary> Matrix coefficients (e.g. <c>bt2020nc</c>). </summary>
    public string? ColorSpace { get; set; }

    /// <summary> HDR format of the primary video stream. </summary>
    public HdrFormat HdrFormat { get; set; }

    /// <summary> Dolby Vision profile number (5, 7, 8 …) when <see cref="HdrFormat"/> is Dolby Vision. </summary>
    public int? DolbyVisionProfile { get; set; }

    /// <summary> Dolby Vision base-layer signal compatibility id (0 = no compatible base layer: profiles 5 and 10.0). </summary>
    public int? DolbyVisionCompatibility { get; set; }

    /// <summary> Display rotation in degrees (90, 180, 270; counter-clockwise); <see langword="null"/> when shown as coded. </summary>
    public int? Rotation { get; set; }

    /// <summary> Field order of the video stream (<c>progressive</c>, <c>tt</c>, <c>bb</c>, <c>tb</c>, <c>bt</c>). </summary>
    public string? FieldOrder { get; set; }

    /// <summary> Edition parsed from the file name (e.g. <c>Director's Cut</c>). </summary>
    public string? Edition { get; set; }

    /// <summary> JSON array of probed audio streams. </summary>
    public string? AudioStreamsJson { get; set; }

    /// <summary> JSON array of subtitle streams, embedded and sidecar files. </summary>
    public string? SubtitleStreamsJson { get; set; }

    /// <summary> JSON array of chapters (<c>{start, end, title}</c>, playback-timeline seconds). </summary>
    public string? ChaptersJson { get; set; }

    /// <summary>
    ///     Container <c>start_time</c> in seconds. Informational: the playback timeline is the
    ///     source PTS as demuxed, so a file may start at t &gt; 0.
    /// </summary>
    public double? StartTimeSeconds { get; set; }

    /// <summary> UTC time the file was first indexed. </summary>
    public DateTime AddedAt { get; set; }

    /// <summary> UTC time of the last successful probe. </summary>
    public DateTime? ProbedAt { get; set; }

    /// <summary> Last probe failure, if any (previous probe data is kept). </summary>
    public string? ProbeError { get; set; }

    /// <summary> Consecutive failed probes since the last success (drives the retry backoff). </summary>
    public int ProbeAttempts { get; set; }

    /// <summary>
    ///     UTC time the file is due for a (re-)probe; <see langword="null"/> when its probe data is
    ///     current. Set on insert, on content change and on rebind; pushed back with backoff after a
    ///     failed probe.
    /// </summary>
    public DateTime? NextProbeAt { get; set; }

    /// <summary>
    ///     Cleaned music tags of the last successful probe (serialized <c>MusicTrackTags</c>), so a
    ///     disc-root folder can be re-classified without re-probing its unchanged tracks. Audio only.
    /// </summary>
    public string? MusicTagsJson { get; set; }

    /// <summary>
    ///     Audio only: UTC time the file's disc-root folder is due for music classification, or
    ///     <see langword="null"/> when its catalog binding is current. Set in the same transaction that
    ///     stores a probe result (and on a rebind), cleared only in the transaction that classifies the
    ///     folder, so a classification that failed or was interrupted (disable, shutdown) is retried by the
    ///     probe worker; pushed back with backoff after a failure.
    /// </summary>
    public DateTime? MusicClassifyDueAt { get; set; }

    /// <summary>
    ///     xxHash64 of the sidecar subtitle set found next to the file on the last scan (0 = none).
    ///     Lets every scan detect added/removed sidecars without parsing <see cref="SubtitleStreamsJson"/>.
    /// </summary>
    public long SidecarSignature { get; set; }

    /// <summary>
    ///     The file was attached by the transcoder's <c>OutputProduced</c> event outside the folders of
    ///     the libraries it belongs to (an <c>OutputDirectory</c> elsewhere). Scans check it with a
    ///     direct stat instead of enumeration and never drop its membership as "outside the folders".
    /// </summary>
    public bool IsExternalOutput { get; set; }

    /// <summary>
    ///     UTC time the file was first found missing, or lost its last library membership;
    ///     <see langword="null"/> while present in at least one library. Purged after the grace period.
    /// </summary>
    public DateTime? MissingSince { get; set; }

    /// <summary> Whether the file is one part of a stacked (cd1/part2 …) title; never grouped as a version. </summary>
    public bool IsStackedPart { get; set; }
}

/// <summary> Membership of a <see cref="LibraryFile"/> in a <see cref="Library"/> (a file may sit in several). </summary>
public sealed class LibraryFileMember
{
    /// <summary> The library (cascade). </summary>
    public int LibraryId { get; set; }

    /// <summary> The file (cascade). </summary>
    public int LibraryFileId { get; set; }
}
