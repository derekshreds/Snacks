using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     The <c>Version</c> shapes of a leaf item, read only through
///     <see cref="PlayerPolicy.VersionsOf"/> (a version of another item is never reachable). The default version comes
///     first, then the rest in the version preference order. Facts come from the probe (<c>LibraryFile</c> columns and its
///     stored audio/subtitle/chapter JSON); a missing file is <c>playable: false</c> with <c>media_unavailable</c>
///     (the playback decider adds device-specific reasons such as <c>dolby_vision_p5_unsupported</c> at session time).
/// </summary>
public static class VersionViews
{
    /// <summary> The versions of <paramref name="itemId"/> (empty when it is not visible or has no file). </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> A movie, episode or track. </param>
    /// <param name="type"> Its type. </param>
    /// <param name="defaultFileId"> Its default version. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<(List<VersionView> Versions, LibraryFile? Default)> ForItemAsync(MediaServerDbContext db, PlayerPrincipal principal, int itemId,
                                                                                               CatalogItemType type, int? defaultFileId,
                                                                                               CancellationToken cancellationToken)
    {
        var files = await PlayerPolicy.VersionsOf(db, principal, itemId).ToListAsync(cancellationToken);
        if (files.Count == 0) return ([], null);

        var ordered = files
            .OrderByDescending(f => f.Id == defaultFileId)
            .ThenBy(f => new VersionFacts(f.Id, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart, f.MissingSince == null), VersionPreference.BestFirst)
            .ToList();

        var shared = new Dictionary<int, List<VersionEpisodeView>>();
        if (type == CatalogItemType.Episode)
        {
            var fileIds = ordered.Select(f => f.Id).ToArray();
            var links = await (from link in db.CatalogItemFiles.AsNoTracking()
                               where fileIds.Contains(link.LibraryFileId)
                               join episode in PlayerPolicy.Items(db, principal) on link.CatalogItemId equals episode.Id
                               where episode.Type == CatalogItemType.Episode
                               select new { link.LibraryFileId, episode.Id, episode.Index, episode.ParentIndex }).ToListAsync(cancellationToken);
            foreach (var group in links.GroupBy(l => l.LibraryFileId).Where(g => g.Count() > 1))
                shared[group.Key] = group.OrderBy(l => l.ParentIndex).ThenBy(l => l.Index).ThenBy(l => l.Id)
                                         .Select(l => new VersionEpisodeView(l.Id, l.Index)).ToList();
        }

        var preferred = ordered.FirstOrDefault(f => f.Id == defaultFileId) ?? ordered[0];
        return (ordered.Select(f => View(f, shared.GetValueOrDefault(f.Id))).ToList(), preferred);
    }

    /// <summary>
    ///     The file <paramref name="principal"/> plays for <paramref name="itemId"/> when it does not pick a version: the
    ///     default version when that file is present and the profile may use it, else the best present version it may use
    ///     (<see cref="PlayerPolicy.VersionsOf"/> applies library access); <see langword="null"/> when none is present.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> A leaf item. </param>
    /// <param name="defaultFileId"> Its default version. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<LibraryFile?> PlayableFileAsync(MediaServerDbContext db, PlayerPrincipal principal, int itemId, int? defaultFileId,
                                                            CancellationToken cancellationToken)
    {
        var files = await PlayerPolicy.VersionsOf(db, principal, itemId).Where(f => f.MissingSince == null).ToListAsync(cancellationToken);
        return files.OrderByDescending(f => f.Id == defaultFileId)
                    .ThenBy(f => new VersionFacts(f.Id, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart, true), VersionPreference.BestFirst)
                    .FirstOrDefault();
    }

    /// <summary> The chapters of a version (playback-timeline seconds). </summary>
    /// <param name="file"> The version. </param>
    public static IReadOnlyList<ChapterView> Chapters(LibraryFile? file)
        => file == null ? [] : StoredJson.DeserializeList<StoredChapter>(file.ChaptersJson).Select(c => new ChapterView(c.Start, c.End, c.Title)).ToList();

    /// <summary> The contract <c>Version</c> of one file. </summary>
    /// <param name="file"> The file. </param>
    /// <param name="episodes"> Episodes covered when it is a multi-episode file. </param>
    public static VersionView View(LibraryFile file, IReadOnlyList<VersionEpisodeView>? episodes)
    {
        ArgumentNullException.ThrowIfNull(file);
        var audio     = StoredJson.DeserializeList<StoredAudioStream>(file.AudioStreamsJson);
        var subtitles = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson);
        var video     = file.Kind == LibraryFileKind.Video && (file.VideoCodec != null || file.Width != null)
            ? new VideoFactsView(file.VideoCodec, file.VideoProfile, file.Width, file.Height, file.BitDepth, file.FrameRate, HdrName(file.HdrFormat))
            : null;
        var missing = file.MissingSince != null;
        return new VersionView
        {
            Id               = file.Id,
            Label            = Label(file, audio),
            Edition          = file.Edition,
            Container        = file.Container,
            DurationSeconds  = file.DurationSeconds,
            SizeBytes        = file.Size,
            Bitrate          = file.Bitrate,
            Video            = video,
            Audio            = audio.Select(a => new AudioStreamView(a.Index, a.Codec, a.Channels, a.Language, a.Title, a.Default)).ToList(),
            Subtitles        = subtitles.Select(s => new SubtitleTrackView(s.Id, s.Source, s.Codec, s.Language, s.Title, s.Forced, s.Default, s.ImageBased)).ToList(),
            Episodes         = episodes,
            Playable         = !missing,
            UnplayableReason = missing ? MediaApiErrorCodes.MediaUnavailable : null,
        };
    }

    /// <summary> <c>hdr10|hdr10plus|hlg|dolbyvision</c>, or <see langword="null"/> for SDR. </summary>
    /// <param name="format"> The HDR format. </param>
    public static string? HdrName(HdrFormat format) => format switch
    {
        HdrFormat.Hdr10       => "hdr10",
        HdrFormat.Hdr10Plus   => "hdr10plus",
        HdrFormat.Hlg         => "hlg",
        HdrFormat.DolbyVision => "dolbyvision",
        _                     => null,
    };

    /// <summary> <c>4K HDR10 · HEVC · EAC3 5.1</c> (edition first when there is one; audio files: <c>FLAC 2.0</c>). </summary>
    /// <param name="file"> The file. </param>
    /// <param name="audio"> Its audio streams. </param>
    public static string Label(LibraryFile file, IReadOnlyList<StoredAudioStream> audio)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(file.Edition)) parts.Add(file.Edition.Trim());
        if (file.Kind == LibraryFileKind.Video)
        {
            var resolution = Resolution(file.Width, file.Height);
            var hdr = file.HdrFormat switch
            {
                HdrFormat.Hdr10 => "HDR10", HdrFormat.Hdr10Plus => "HDR10+", HdrFormat.Hlg => "HLG", HdrFormat.DolbyVision => "Dolby Vision", _ => null,
            };
            var picture = string.Join(' ', new[] { resolution, hdr }.Where(p => p != null));
            if (picture.Length > 0) parts.Add(picture);
            if (file.VideoCodec != null) parts.Add(VideoCodec(file.VideoCodec));
        }
        var main = audio.FirstOrDefault(a => a.Default) ?? audio.FirstOrDefault();
        if (main != null) parts.Add(AudioCodec(main.Codec) + (main.Channels > 0 ? " " + Channels(main.Channels) : ""));
        if (parts.Count == 0) parts.Add(file.Container?.ToUpperInvariant() ?? "Version " + file.Id.ToString(CultureInfo.InvariantCulture));
        return string.Join(" · ", parts);
    }

    private static string? Resolution(int? width, int? height)
    {
        if (width is not > 0 || height is not > 0) return null;
        int w = width.Value, h = height.Value;
        return w >= 3200 || h >= 1800 ? "4K"
             : w >= 1700 || h >= 1000 ? "1080p"
             : w >= 1200 || h >= 700  ? "720p"
             : h >= 560               ? "576p"
             : h >= 470               ? "480p"
             : "SD";
    }

    private static string VideoCodec(string codec) => codec.ToLowerInvariant() switch
    {
        "hevc" or "h265" => "HEVC", "h264" or "avc" => "H.264", "av1" => "AV1", "vp9" => "VP9", "vp8" => "VP8",
        "mpeg2video" => "MPEG-2", "mpeg4" => "MPEG-4", "vc1" => "VC-1", _ => codec.ToUpperInvariant(),
    };

    private static string AudioCodec(string codec) => codec.ToLowerInvariant() switch
    {
        "eac3" => "EAC3", "ac3" => "AC3", "truehd" => "TrueHD", "dts" => "DTS", "aac" => "AAC", "flac" => "FLAC", "opus" => "Opus",
        "mp3" => "MP3", "vorbis" => "Vorbis", "alac" => "ALAC",
        var other when other.StartsWith("pcm", StringComparison.Ordinal) => "PCM",
        _ => codec.ToUpperInvariant(),
    };

    private static string Channels(int channels) => channels switch
    {
        1 => "1.0", 2 => "2.0", 3 => "2.1", 6 => "5.1", 7 => "6.1", 8 => "7.1",
        _ => channels.ToString(CultureInfo.InvariantCulture) + "ch",
    };
}
