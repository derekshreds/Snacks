using System.Diagnostics;
using System.Globalization;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> A <see cref="TheoryAttribute"/> that skips like <see cref="FfmpegFactAttribute"/> without ffmpeg/ffprobe. </summary>
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute()
    {
        if (!FfmpegTestSupport.Available)
            Skip = "requires ffmpeg/ffprobe with libx265 on PATH";
    }
}

/// <summary> Shares one <see cref="PlaybackTestMedia"/> between the real-ffmpeg playback test classes. </summary>
[CollectionDefinition(Name)]
public sealed class PlaybackMediaCollection : ICollectionFixture<PlaybackTestMedia>
{
    /// <summary> Collection name. </summary>
    public const string Name = "PlaybackMedia";
}

/// <summary>
///     Small synthetic clips (seconds long, lavfi sources, made-up names) generated on first use into a temp directory and
///     deleted afterwards. Every generator is lazy, so classes that skip (no ffmpeg) never run ffmpeg.
/// </summary>
public sealed class PlaybackTestMedia : IDisposable
{
    private readonly Dictionary<string, Lazy<string>> _files = new(StringComparer.Ordinal);

    public PlaybackTestMedia()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("snacks-playback-media-").FullName;
        const string rate = "24000/1001";
        // 24 s 640×360 H.264 with irregular GOPs: x264 keyint 48 + scenecut, cuts between three sources, forced
        // keyframes (7.9 and 8.0 sit closer than the planner's 0.15 s gap), AAC 2.0 eng + AC-3 5.1 spa + an SRT track.
        Add("h264.mkv", path =>
        {
            var srt = Path.Combine(Directory, "cues.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nFirst cue\n\n2\n00:00:12,500 --> 00:00:14,000\nSecond cue\n\n");
            Run("-f", "lavfi", "-i", $"testsrc2=s=640x360:r={rate}:d=9", "-f", "lavfi", "-i", $"smptehdbars=s=640x360:r={rate}:d=6",
                "-f", "lavfi", "-i", $"testsrc=s=640x360:r={rate}:d=9",
                "-f", "lavfi", "-i", "sine=f=440:r=48000:d=24", "-f", "lavfi", "-i", "sine=f=660:r=48000:d=24", "-i", srt,
                "-filter_complex", "[0][1][2]concat=n=3:v=1:a=0,format=yuv420p[v];[4]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[s]",
                "-map", "[v]", "-map", "3:a", "-map", "[s]", "-map", "5:s",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", "-x264-params", "keyint=48:min-keyint=12:scenecut=40",
                "-force_key_frames", "3.3,7.9,8.0,13.1,19.2",
                "-c:a:0", "aac", "-b:a:0", "128k", "-ac:a:0", "2", "-c:a:1", "ac3", "-b:a:1", "384k", "-c:s", "srt",
                "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=spa", "-disposition:a:0", "default", path);
        });
        // MP4 with B-frames and an edit list: everything starts at t = 1.4 s.
        Add("h264-offset.mp4", path =>
        {
            var plain = Path.Combine(Directory, "h264-plain.mp4");
            Run("-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=12", "-f", "lavfi", "-i", "sine=f=500:r=48000:d=12",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", "-g", "30", "-bf", "2", "-ac", "2", "-c:a", "aac", "-b:a", "128k", plain);
            Run("-i", plain, "-map", "0", "-c", "copy", "-output_ts_offset", "1.4", "-movflags", "+faststart", path);
        });
        Add("h264.ts", path => Run("-i", Get("h264.mkv"), "-map", "0:v", "-map", "0:a:0", "-c", "copy", "-f", "mpegts", path));
        // An edit-list-trimmed MP4 (ffmpeg -ss … -c copy): its first keyframe is presented at −0.5 s.
        Add("h264-trimmed.mp4", path =>
        {
            Get("h264-offset.mp4");
            Run("-ss", "0.5", "-i", Path.Combine(Directory, "h264-plain.mp4"), "-c", "copy", path);
        });
        // MPEG-TS DVR recordings whose clock starts 10 minutes and 8.3 hours in (start_time > 23 860 s overflowed the anchor).
        Add("late-600.ts", path => Run("-i", Get("h264.mkv"), "-map", "0:v", "-map", "0:a:1", "-c:v", "copy", "-c:a", "ac3", "-output_ts_offset", "600", "-f", "mpegts", path));
        Add("late-30000.ts", path => Run("-i", Get("h264.mkv"), "-map", "0:v", "-map", "0:a:1", "-c:v", "copy", "-c:a", "ac3", "-output_ts_offset", "30000", "-f", "mpegts", path));
        // Matroska whose first frame is at 2.5 s: its Segment Duration is the end timestamp.
        Add("late-2500.mkv", path => Run("-i", Get("h264.mkv"), "-map", "0:v", "-map", "0:a:0", "-c", "copy", "-output_ts_offset", "2.5", path));
        // All-intra H.264 (-g 1) and an MJPEG MOV: every frame is a keyframe.
        Add("allintra.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=25:d=40", "-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-bf", "0", path));
        Add("mjpeg.mov", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=25:d=20", "-c:v", "mjpeg", "-q:v", "5", path));
        // Matroska written to a non-seekable output has no Cues: the container index is unavailable.
        Add("h264-nocues.mkv", path => RunToStdout(path, "-i", Get("h264.mkv"), "-map", "0:v", "-c", "copy", "-f", "matroska", "pipe:1"));
        // HEVC with x265's default open GOP (CRA + RASL), AAC.
        Add("hevc-opengop.mkv", path =>
            Run("-f", "lavfi", "-i", $"testsrc2=s=640x360:r={rate}:d=24", "-f", "lavfi", "-i", "sine=f=350:r=48000:d=24",
                "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "keyint=48:min-keyint=24:log-level=error", "-pix_fmt", "yuv420p",
                "-ac", "2", "-c:a", "aac", "-b:a", "128k", path));
        // The same HEVC cut at its CRA at 4.004 s (RASL leading pictures kept) and moved to
        // start 2.5 s in — a first picture that is not an IDR, with a lead; and the uncut file moved the same way (IDR start).
        Add("hevc-cra-lead.mkv", path => Run("-ss", "4.2", "-i", Get("hevc-opengop.mkv"), "-map", "0", "-c", "copy", "-t", "12", "-output_ts_offset", "2.5", path));
        Add("hevc-idr-lead.mkv", path => Run("-i", Get("hevc-opengop.mkv"), "-map", "0", "-c", "copy", "-t", "12", "-output_ts_offset", "2.5", path));
        // An H.264 MPEG-TS recording with 4 s GOPs (one shorter GOP from a forced keyframe),
        // three B-frames and AAC, whose clock starts at 600 s — ffmpeg seeks it by timestamp search.
        Add("longgop-600.ts", path =>
            Run("-f", "lavfi", "-i", $"testsrc2=s=320x180:r={rate}:d=40", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=40",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-bf", "3",
                "-x264-params", "keyint=96:min-keyint=96:scenecut=0:b-pyramid=normal", "-force_key_frames", "10.5",
                "-ac", "2", "-c:a", "aac", "-b:a", "96k", "-output_ts_offset", "600", "-f", "mpegts", path));
        // A 40 s H.264 Matroska film with one keyframe (the start): every later boundary decodes a long lead.
        Add("onekey.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=40", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=40",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p",
                "-x264-params", "keyint=100000:min-keyint=100000:scenecut=0", "-ac", "2", "-c:a", "aac", "-b:a", "96k", path));
        // An H.264 MPEG-TS recording with 11 s GOPs (longer than the 8 s fixed-plan seek
        // preroll, and not a multiple of the 4 s fixed boundaries, so some boundaries' GOPs start more than 8 s before them),
        // three B-frames and AAC, whose clock starts at 600 s.
        Add("longgop11-600.ts", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=60", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=60",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-bf", "3",
                "-x264-params", "keyint=264:min-keyint=264:scenecut=0:b-pyramid=normal",
                "-ac", "2", "-c:a", "aac", "-b:a", "96k", "-output_ts_offset", "600", "-f", "mpegts", path));
        // AAC in Matroska with two holes — 0.7 s inside a segment (8.4–9.1 s) and 8 s that
        // swallows a whole segment (12.6–20.6 s) — as a signal loss leaves them; the video is complete.
        Add("aac-gap.mkv", path =>
        {
            var plain = Path.Combine(Directory, "aac-plain.mkv");
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=24", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=24",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-g", "48", "-ac", "2", "-c:a", "aac", "-b:a", "96k", plain);
            Run("-i", plain, "-map", "0", "-c", "copy", "-bsf:a", "noise=drop='between(pts*tb\\,8.4\\,9.1)+between(pts*tb\\,12.6\\,20.6)'", path);
        });
        // Ladder: 1080p MPEG-2 (no browser copies it, so every session transcodes the whole ladder), 2 s GOPs, AAC.
        Add("ladder.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=12", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=12",
                "-c:v", "mpeg2video", "-q:v", "6", "-g", "48", "-bf", "2", "-pix_fmt", "yuv420p", "-ac", "2", "-c:a", "aac", "-b:a", "96k", path));
        // HEVC Main10 tagged PQ/BT.2020 (HDR10) for the tone-map chain.
        Add("hevc-hdr.mkv", path =>
            Run("-f", "lavfi", "-i", $"testsrc2=s=640x360:r={rate}:d=6",
                "-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv",
                "-c:v", "libx265", "-preset", "ultrafast", "-profile:v", "main10",
                "-x265-params", "keyint=48:min-keyint=24:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:log-level=error", path));
        // HEVC Main10 HDR10 (PQ) whose picture is two flat patches — ≈ 10 nits left (10-bit code 321), ≈ 203 nits,
        // reference white, right (572) — with the mastering display and MaxCLL in the MKV Colour element (two passes):
        // the tone-map luminance bands and the passthrough tags (mdcv/clli copied, never on a tone-mapped rung).
        Add("pq-patches.mkv", path =>
        {
            const string x = "hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:keyint=24:log-level=error";
            var pass = Path.Combine(Directory, "pq-pass1.mkv");
            Run("-f", "lavfi", "-i", "color=c=black:s=640x360:r=24:d=4,format=yuv420p10le,geq=lum='if(lt(X,320),321,572)':cb=512:cr=512,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv",
                "-c:v", "libx265", "-preset", "ultrafast", "-profile:v", "main10", "-x265-params", x, pass);
            Run("-i", pass, "-c:v", "libx265", "-preset", "ultrafast", "-profile:v", "main10", "-x265-params", x, path);
        });
        // The same patches in HLG (ARIB STD-B67): code 300 left, 721 (75 %, reference white) right.
        Add("hlg-patches.mkv", path =>
            Run("-f", "lavfi", "-i", "color=c=black:s=640x360:r=24:d=4,format=yuv420p10le,geq=lum='if(lt(X,320),300,721)':cb=512:cr=512,setparams=color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc:range=tv",
                "-c:v", "libx265", "-preset", "ultrafast", "-profile:v", "main10", "-x265-params", "colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc:keyint=24:log-level=error", path));
        // 20 s 1280×720 H.264 + AAC with a PGS track (stream 2): box events 2–5, 8–12 and 15–18 s on a
        // 1280×720 canvas (box 426×66 at 427,600). -copyts keeps the events at their times (without it ffmpeg moves the .sup
        // input to start at 0).
        Add("pgs.mkv", path =>
        {
            var sup = Path.Combine(Directory, "events-720.sup");
            File.WriteAllBytes(sup, PgsTestFiles.BoxEvents(1280, 720, (427, 600, 426, 66), (2, 5), (8, 12), (15, 18)));
            Run("-copyts", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=24:d=20", "-f", "lavfi", "-i", "sine=f=500:r=48000:d=20", "-i", sup,
                "-map", "0:v", "-map", "1:a", "-map", "2:s", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-g", "48", "-pix_fmt", "yuv420p",
                "-ac", "2", "-c:a", "aac", "-b:a", "96k", "-c:s", "copy", "-metadata:s:s:0", "language=eng", path);
        });
        // The PQ patches with a PGS track on their 640×360 canvas (box 213×33 at 213,300; events 1–2.5 s): burn-in on HDR.
        Add("pq-pgs.mkv", path =>
        {
            var sup = Path.Combine(Directory, "events-360.sup");
            File.WriteAllBytes(sup, PgsTestFiles.BoxEvents(640, 360, (213, 300, 213, 33), (1, 2.5)));
            Run("-copyts", "-i", Get("pq-patches.mkv"), "-i", sup, "-map", "0:v", "-map", "1:s", "-c", "copy", path);
        });
        // Anamorphic NTSC widescreen (720×480, SAR 32:27).
        Add("anamorphic.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=720x480:r=30000/1001:d=6,setsar=32/27", "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", "-g", "60", path));
        // Engine clip: 60 s 320×180 H.264 with a keyframe every 2 s (B-frames), AAC 2.0 eng (stream 1) and
        // AC-3 5.1 spa (stream 2) — long enough that demand windows, seeks and several chunks matter.
        Add("engine.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=60", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=60",
                "-f", "lavfi", "-i", "sine=f=660:r=48000:d=60",
                "-filter_complex", "[2]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[s]",
                "-map", "0:v", "-map", "1:a", "-map", "[s]",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-bf", "2",
                "-x264-params", "keyint=48:min-keyint=48:scenecut=0",
                "-c:a:0", "aac", "-b:a:0", "96k", "-ac:a:0", "2", "-c:a:1", "ac3", "-b:a:1", "192k",
                "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=spa", path));
        // Music: ALAC 24-bit stereo (lossless the player cannot play), WMA v2 and AC-3 (lossy it cannot play).
        Add("alac.m4a", path =>
            Run("-f", "lavfi", "-i", "sine=f=523:r=44100:d=5", "-f", "lavfi", "-i", "sine=f=659:r=44100:d=5",
                "-filter_complex", "[0][1]amerge=inputs=2[a]", "-map", "[a]", "-c:a", "alac", "-sample_fmt", "s32p",
                "-metadata", "title=Synthetic Lossless", path));
        Add("wma.wma", path => Run("-f", "lavfi", "-i", "sine=f=440:r=44100:d=5", "-ac", "2", "-c:a", "wmav2", "-b:a", "128k", path));
        Add("ac3.mka", path => Run("-f", "lavfi", "-i", "sine=f=330:r=48000:d=5", "-ac", "2", "-c:a", "ac3", "-b:a", "192k", path));
        // High frame rate (119.88 fps) — decimated to 59.94 by the rung.
        Add("hfr.mp4", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=120000/1001:d=6", "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", "-g", "240", path));

        /**************************************************************
         *  Edge-case sources
         **************************************************************/

        // Full-range (yuvj420p, color_range pc) H.264, lossless: eight grey columns at full-range codes 16, 50 … 254.
        Add("fullrange.mp4", path =>
            Run("-f", "lavfi", "-i", "color=c=black:s=640x360:r=24:d=4,format=yuvj420p,geq=lum='16+floor(X/80)*34':cb=128:cr=128,setparams=range=pc:colorspace=bt709:color_primaries=bt709:color_trc=bt709",
                "-c:v", "libx264", "-preset", "ultrafast", "-qp", "0", "-g", "24", "-color_range", "pc", path));
        // 1920×1080 coded H.264 with a 90° display matrix (shown 1080×1920): a red block top-left, a white bar.
        Add("rotated.mp4", path =>
        {
            var plain = Path.Combine(Directory, "rotated-plain.mp4");
            Run("-f", "lavfi", "-i", "color=c=0x404040:s=1920x1080:r=24:d=4,drawbox=x=0:y=0:w=480:h=270:color=red:t=fill,drawbox=x=100:y=300:w=120:h=700:color=white:t=fill",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20", "-g", "24", "-pix_fmt", "yuv420p", plain);
            Run("-display_rotation", "90", "-i", plain, "-c", "copy", path);
        });
        // 576i25 MPEG-2 in MPEG-TS, truly interlaced (50 fps woven into top-field-first frames).
        Add("interlaced.ts", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=720x576:r=50:d=6", "-vf", "tinterlace=mode=interleave_top,setfield=tff",
                "-c:v", "mpeg2video", "-flags", "+ilme+ildct", "-top", "1", "-b:v", "6M", "-g", "12", "-f", "mpegts", path));
        // Keyframes at 0, 10, 10.083, 20, 30, 40 s: a close pair at a copy boundary whose previous copy segment is split on
        // the two-level plan.
        Add("close-kf.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=48", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-bf", "2",
                "-x264-params", "keyint=1000:min-keyint=1000:scenecut=0", "-force_key_frames", "0,10,10.0833,20,30,40", path));
        // H.264 MPEG-TS recordings whose GOPs (16 s, 20 s) are longer than the fixed plan's preroll plus a segment (8 + 4 s):
        // a late start lands one or more segments past its boundary, clock at 600 s.
        foreach (var gop in new[] { 16, 20 })
        {
            var frames = (gop * 24).ToString(CultureInfo.InvariantCulture);
            Add($"longgop{gop}-600.ts", path =>
                Run("-f", "lavfi", "-i", $"testsrc2=s=320x180:r=24:d={gop * 6}", "-f", "lavfi", "-i", $"sine=f=440:r=48000:d={gop * 6}",
                    "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-bf", "3",
                    "-x264-params", $"keyint={frames}:min-keyint={frames}:scenecut=0:b-pyramid=normal",
                    "-ac", "2", "-c:a", "aac", "-b:a", "96k", "-output_ts_offset", "600", "-f", "mpegts", path));
        }
        // 1080p H.264 at ≈ 10 Mb/s with AC-3 audio: a Direct Stream ladder (Original + rungs, the 1080 rung lower by bitrate only).
        Add("ds1080.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=8", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=8",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "10M", "-maxrate", "10M", "-bufsize", "10M", "-g", "48", "-pix_fmt", "yuv420p",
                "-c:a", "ac3", "-b:a", "192k", path));
        // 1280×720: 8 s of a still picture, then 8 s of noise (a complexity step), nearly lossless: for the VBV bound.
        Add("vbvstep.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=1280x720:r=24:d=8", "-f", "lavfi", "-i", "nullsrc=s=1280x720:r=24:d=8,geq=random(1)*255:128:128",
                "-filter_complex", "[0]trim=end_frame=1,loop=loop=191:size=1:start=0,setpts=N/24/TB[a];[1]format=yuv420p,setpts=N/24/TB[b];[a][b]concat=n=2:v=1:a=0,format=yuv420p[v]",
                "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", "-g", "48", path));
        // ds1080.mkv's low-rate sibling (12 s at 2.5 Mb/s): its Direct
        // Stream ladder's rungs must be planned under the copy's ~2.6 Mb/s peak, not above it.
        Add("ds1080low.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=12", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=12",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "2500k", "-maxrate", "2500k", "-bufsize", "2500k", "-g", "48", "-pix_fmt", "yuv420p",
                "-c:a", "ac3", "-b:a", "192k", path));
        // The same video in MP4 (sample-table index: video-only byte offsets, so the copy's estimate must
        // count the fMP4 framing itself).
        Add("ds1080low.mp4", path => Run("-i", Get("ds1080low.mkv"), "-map", "0", "-c", "copy", "-movflags", "+faststart", path));
        // 12 s of 1080p H.264 at 5 Mb/s with AC-3 5.1 640k, FLAC
        // 5.1 (white noise: ≈ 7 Mb/s that FLAC cannot shrink) and an AC-3 2.0 192k commentary, all interleaved in the
        // clusters the Cues point at — the container rate is 2.5 × the video's.
        Add("ds1080multi.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=24:d=12", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=12",
                "-f", "lavfi", "-i", "anoisesrc=d=12:c=white:r=48000:a=0.5", "-f", "lavfi", "-i", "sine=f=660:r=48000:d=12",
                "-filter_complex", "[1]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[surround];[2]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[lossless]",
                "-map", "0:v", "-map", "[surround]", "-map", "[lossless]", "-map", "3:a",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "5M", "-maxrate", "5M", "-bufsize", "5M", "-g", "48", "-pix_fmt", "yuv420p",
                "-c:a:0", "ac3", "-b:a:0", "640k", "-c:a:1", "flac", "-c:a:2", "ac3", "-b:a:2", "192k", "-ac:a:2", "2",
                "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=Lossless 5.1",
                "-metadata:s:a:2", "language=eng", "-metadata:s:a:2", "title=Commentary", "-disposition:a:0", "default", path));
        // A low-rate 640×360 H.264 video with a 64 kb/s AAC-LC track in Matroska (which reports no per-stream bitrate): the
        // copied AAC rendition must not be declared at the 160 kb/s fallback, 2.5 × its real rate.
        Add("dsaaclow.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=12", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=12",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "150k", "-maxrate", "150k", "-bufsize", "150k", "-g", "48", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "64k", "-ac", "2", path));
        // pgs.mkv's video and audio with the same box events, each cleared by an epoch
        // start with no objects — a 1 s window into the 8–12 s caption holds only its clear and drops nothing.
        Add("pgs-epochclear.mkv", path =>
        {
            var sup = Path.Combine(Directory, "events-720-epochclear.sup");
            File.WriteAllBytes(sup, PgsTestFiles.BoxEventsWithEpochStartClears(1280, 720, (427, 600, 426, 66), (2, 5), (8, 12), (15, 18)));
            Run("-copyts", "-i", Get("pgs.mkv"), "-i", sup, "-map", "0:v", "-map", "0:a", "-map", "1:s", "-c", "copy", "-metadata:s:s:0", "language=eng", path);
        });
        // pgs.mkv's video and audio with its box events as VobSub (dvdsub) and DVB (dvbsub) — -fix_sub_duration so every
        // event ends — on the PGS track's 1280×720 canvas. -copyts, as pgs-epochclear.mkv: FFmpeg 7.1 starts pgs.mkv at
        // −0.021 s (the AAC priming) and, without it, moves the copy's whole timeline 21 ms later (video at 0.021 s, the
        // events at 2.021, 8.021 and 15.021 s); 8.1 keeps 0 either way.
        Add("vobsub.mkv", path =>
            Run("-copyts", "-fix_sub_duration", "-i", Get("pgs.mkv"), "-map", "0:v", "-map", "0:a", "-map", "0:s", "-c:v", "copy", "-c:a", "copy", "-c:s", "dvdsub",
                "-metadata:s:s:0", "language=eng", path));
        Add("dvbsub.mkv", path =>
            Run("-copyts", "-fix_sub_duration", "-i", Get("pgs.mkv"), "-map", "0:v", "-map", "0:a", "-map", "0:s", "-c:v", "copy", "-c:a", "copy", "-c:s", "dvbsub",
                "-metadata:s:s:0", "language=eng", path));
        // 60 s with keyframes 30 s apart (0 and 30 s; Cues present, so its index is ready at once), and
        // 20 s of video (a keyframe every 2 s, the last at 18 s) whose audio runs on to 45 s. AC-3 audio: never direct-played, so
        // they are copy candidates.
        Add("longgop30.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=60", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=60",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-x264-params", "keyint=720:min-keyint=720:scenecut=0",
                "-c:a", "ac3", "-b:a", "192k", "-ac", "2", path));
        // 6 s with a styled ASS track (stream 1), a font attachment (stream 2) and a text attachment that is
        // no font (stream 3); and with a plain ASS track.
        Add("ass.mkv", path =>
        {
            var script = Path.Combine(Directory, "styled.ass");
            File.WriteAllText(script, StyledAss);
            var font = Path.Combine(Directory, "synthetic.ttf");
            File.WriteAllBytes(font, SyntheticFont);
            var notes = Path.Combine(Directory, "notes.txt");
            File.WriteAllText(notes, "not a font");
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=6", "-i", script, "-map", "0:v", "-map", "1:s",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:s", "copy", "-metadata:s:s:0", "language=eng",
                "-attach", font, "-metadata:s:t:0", "mimetype=application/x-truetype-font", "-metadata:s:t:0", "filename=../Synthetic Sans.ttf",
                "-attach", notes, "-metadata:s:t:1", "mimetype=text/plain", "-metadata:s:t:1", "filename=notes.txt", path);
        });
        // Three English text tracks — two ASS scripts titled "Signs" and "Full", one SRT — and an untitled
        // French ASS one.
        Add("ass-two.mkv", path =>
        {
            var script = Path.Combine(Directory, "styled-two.ass");
            File.WriteAllText(script, StyledAss);
            var srt = Path.Combine(Directory, "two.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nA line\n\n");
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=6", "-i", script, "-i", script, "-i", srt, "-i", script,
                "-map", "0:v", "-map", "1:s", "-map", "2:s", "-map", "3:s", "-map", "4:s",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:s:0", "copy", "-c:s:1", "copy", "-c:s:2", "srt", "-c:s:3", "copy",
                "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=Signs", "-metadata:s:s:1", "language=eng", "-metadata:s:s:1", "title=Full",
                "-metadata:s:s:2", "language=eng", "-metadata:s:s:3", "language=fre", path);
        });
        // ass.mkv's video and script with an attachment that claims to be a font (type font/ttf, name
        // .ttf) but holds HTML (stream 2, listed first), then the real font (stream 3).
        Add("ass-fakefont.mkv", path =>
        {
            var script = Path.Combine(Directory, "styled-fake.ass");
            File.WriteAllText(script, StyledAss);
            var fake = Path.Combine(Directory, "fake.ttf");
            File.WriteAllText(fake, "<html><script>synthetic</script></html>");
            var font = Path.Combine(Directory, "synthetic-2.ttf");
            File.WriteAllBytes(font, SyntheticFont);
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=6", "-i", script, "-map", "0:v", "-map", "1:s",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:s", "copy", "-metadata:s:s:0", "language=eng",
                "-attach", fake, "-metadata:s:t:0", "mimetype=font/ttf", "-metadata:s:t:0", "filename=Fake Sans.ttf",
                "-attach", font, "-metadata:s:t:1", "mimetype=application/x-truetype-font", "-metadata:s:t:1", "filename=Synthetic Sans.ttf", path);
        });
        Add("ass-plain.mkv", path =>
        {
            var script = Path.Combine(Directory, "plain.ass");
            File.WriteAllText(script, PlainAss);
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=6", "-i", script, "-map", "0:v", "-map", "1:s",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:s", "copy", path);
        });
        // MPEG-2 (never copied for a player) with 20 s of video and 27 s of
        // AAC — an ordinary transcode whose audio outlasts its video by more than a segment.
        Add("mpeg2tail.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=20", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=27",
                "-c:v", "mpeg2video", "-q:v", "6", "-g", "24", "-c:a", "aac", "-b:a", "96k", "-ac", "2", path));
        // 3700 s of video with one keyframe (at 0; keyint
        // infinite, as an intra-refresh encode or a long screen recording), 1 fps so it is made in a moment.
        Add("onekey.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=64x36:r=1:d=3700", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-x264-params", "keyint=infinite:min-keyint=infinite:scenecut=0", path));
        Add("audiotail.mkv", path =>
            Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=20", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=45",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", "-x264-params", "keyint=48:min-keyint=48:scenecut=0",
                "-c:a", "ac3", "-b:a", "192k", "-ac", "2", path));
    }

    /// <summary>
    ///     A styled ASS script (two styles, the second a top-aligned sign; a positioned, coloured event) and a plain
    ///     one (bold and italic only), both on a 1280×720 script canvas.
    /// </summary>
    public const string StyledAss = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 1280
        PlayResY: 720

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Synthetic Sans,48,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1
        Style: Sign,Synthetic Sans,36,&H0000FFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,Plain line
        Dialogue: 0,0:00:02.00,0:00:04.00,Sign,,0,0,0,,{\pos(640,100)\c&H0000FF&}A positioned sign

        """;

    /// <summary> <see cref="StyledAss"/> with one style at the bottom centre and only bold and italic tags. </summary>
    public const string PlainAss = """
        [Script Info]
        ScriptType: v4.00+

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Arial,48,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\b1}Bold{\b0} and {\i1}italic{\i0}

        """;

    /// <summary> The bytes of the synthetic "font" ass.mkv attaches (a TrueType signature, then filler — no real font). </summary>
    public static byte[] SyntheticFont { get; } = [0, 1, 0, 0, .. "synthetic font bytes, not a real font"u8.ToArray()];

    /// <summary>
    ///     A VobSub sidecar pair <c>{stem}.idx</c> + <c>{stem}.sub</c> in <paramref name="folder"/> with
    ///     vobsub.mkv's events (2, 8 and 15 s): the <c>.sub</c> is ffmpeg's MPEG-PS of the track (its <c>vob</c> muxer), the
    ///     <c>.idx</c> lists each picture's time and the byte offset of the pack that holds its first PES (what mkvextract writes),
    ///     with the dvdsub encoder's palette.
    /// </summary>
    public void WriteVobSubSidecar(string folder, string stem)
    {
        var sub = Path.Combine(folder, stem + ".sub");
        Run("-i", Get("vobsub.mkv"), "-map", "0:s:0", "-c", "copy", "-f", "vob", sub);
        var bytes = File.ReadAllBytes(sub);
        var packs = new List<int>();
        var pictures = new List<int>();
        for (var i = 0; i + 13 < bytes.Length; i++)
        {
            if (bytes[i] != 0 || bytes[i + 1] != 0 || bytes[i + 2] != 1) continue;
            if (bytes[i + 3] == 0xBA) packs.Add(i);
            else if (bytes[i + 3] == 0xBD && (bytes[i + 7] & 0x80) != 0) pictures.Add(packs.Last(p => p < i));   // a PES with a PTS: a picture starts
        }
        double[] times = [2, 8, 15];
        if (pictures.Count != times.Length) throw new InvalidOperationException($"expected {times.Length} pictures in the .sub, found {pictures.Count}");
        var idx = new System.Text.StringBuilder()
            .Append("# VobSub index file, v7 (do not modify this line!)\nsize: 1280x720\n")
            .Append("palette: 000000, 0000ff, 00ff00, ff0000, ffff00, ff00ff, 00ffff, ffffff, 808000, 8080ff, 800080, 80ff80, 008080, ff8080, 555555, aaaaaa\n\n")
            .Append("id: en, index: 0\n");
        for (var n = 0; n < times.Length; n++)
            idx.Append(CultureInfo.InvariantCulture, $"timestamp: 00:00:{(int)times[n]:00}:000, filepos: {pictures[n]:x9}\n");
        File.WriteAllText(Path.Combine(folder, stem + ".idx"), idx.ToString());
    }

    /// <summary> The temp directory. </summary>
    public string Directory { get; }

    /// <summary> Path of a generated clip (generated on first use). </summary>
    public string Get(string name) => _files[name].Value;

    /// <summary> A playback input for a generated clip (version from its size/mtime, file id from its name). </summary>
    public PlaybackInput Input(string name, int fileId = 1)
    {
        var path = Get(name);
        var info = new FileInfo(path);
        return new PlaybackInput(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path);
    }

    /// <summary> A fresh output directory under the temp directory. </summary>
    public string NewDirectory(string label)
    {
        var path = Path.Combine(Directory, "out", label + "-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    /// <summary> Writes an executable stand-in tool in a new directory labelled <paramref name="folder"/> that runs <paramref name="body"/> (POSIX sh). </summary>
    public string Tool(string folder, string name, string body)
    {
        var path = Path.Combine(NewDirectory(folder), name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary> Keyframe PTS by ffprobe's packet scan (the oracle). </summary>
    public static double[] ProbeKeyframes(string path)
    {
        var output = Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-select_streams", "V:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", path);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Select(l => l.Split(','))
                     .Where(p => p.Length >= 2 && p[1].StartsWith('K') && p[0] != "N/A")
                     .Select(p => KeyframeIndex.RoundMicroseconds(double.Parse(p[0], CultureInfo.InvariantCulture)))
                     .Distinct().Order().ToArray();
    }

    /// <summary> Bytes of every video packet of the file (ffprobe), the oracle of a video-only byte count. </summary>
    public static long ProbeVideoBytes(string path)
        => Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-select_streams", "V:0", "-show_entries", "packet=size", "-of", "csv=p=0", path)
           .Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(l => long.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture));

    /// <summary> Every video frame's PTS (seconds), ascending. </summary>
    public static double[] ProbeFrames(string path)
    {
        var output = Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-select_streams", "V:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Trim() != "N/A")
                     .Select(l => double.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture)).Order().ToArray();
    }

    /// <summary> The playback time of the file's end: ffprobe <c>format=start_time</c> + <c>duration</c> (a plan's duration). </summary>
    public static double ProbeDuration(string path)
    {
        var parts = Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-show_entries", "format=start_time,duration", "-of", "csv=p=0", path).Trim().Split(',');
        var start = double.Parse(parts[0], CultureInfo.InvariantCulture);
        return start + double.Parse(parts[1], CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     The container start the resolved ffprobe reports (<c>format=start_time</c>), which stored positions count from
    ///     (stored = session time − container start). It depends on the ffprobe build for the very
    ///     same file — FFmpeg 7.1's Matroska demuxer (the Docker image's) reports an AAC track's encoder delay as a start of
    ///     ≈ −0.021 s where 8.1 reports 0 — so an expected stored position subtracts it instead of assuming 0.
    /// </summary>
    /// <param name="path"> The file. </param>
    public static double ProbeContainerStart(string path)
    {
        var value = Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", path).Trim();
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var start) ? start : 0;
    }

    /// <summary> Whether the resolved ffmpeg offers a filter. </summary>
    public static bool HasFilter(string name)
        => Capture(PlaybackBinaries.FfmpegPath, "-hide_banner", "-filters").Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var n, ..] && n == name);

    /// <summary> Whether the resolved ffmpeg's <paramref name="filter"/> has the option <paramref name="option"/>. </summary>
    public static bool FilterHasOption(string filter, string option)
        => Capture(PlaybackBinaries.FfmpegPath, "-hide_banner", "-h", "filter=" + filter).Contains(option, StringComparison.Ordinal);

    /// <summary> Whether the resolved ffmpeg opens a Vulkan device (libplacebo runs only on one; MoltenVK on a Mac). </summary>
    public static bool OpensVulkan() => VulkanOpens.Value;

    private static readonly Lazy<bool> VulkanOpens = new(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-init_hw_device", "vulkan=vk",
                                                                                                  "-f", "lavfi", "-i", "nullsrc", "-frames:v", "1", "-f", "null", "-"])
                                              { RedirectStandardError = true, RedirectStandardOutput = true });
            if (process == null) return false;
            process.StandardError.ReadToEnd();
            return process.WaitForExit(30_000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    });

    /// <summary> Whether the resolved ffmpeg offers an encoder. </summary>
    public static bool HasEncoder(string name)
        => Capture(PlaybackBinaries.FfmpegPath, "-hide_banner", "-encoders").Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var n, ..] && n == name);

    /// <summary> Parses every sample of a written segment (<c>moof</c> + <c>mdat</c>) with the init's defaults. </summary>
    public static List<Fmp4Sample> Samples(string segmentPath, Fmp4TrackDefaults defaults)
    {
        var bytes = File.ReadAllBytes(segmentPath);
        var moof = Fmp4Boxes.Read(bytes).First(b => b.Type == "moof");
        return Fmp4Fragments.ParseMoof(bytes.AsSpan(moof.Start, moof.Size), defaults, out _);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch { /* best effort */ }
    }

    private void Add(string name, Action<string> generate)
        => _files[name] = new Lazy<string>(() =>
        {
            var path = Path.Combine(Directory, name);
            generate(path);
            return path;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

    private static void Run(params string[] args)
        => FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. args]);

    private static void RunToStdout(string target, params string[] args)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(args)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var err = process.StandardError.ReadToEndAsync();
        using (var file = File.Create(target)) process.StandardOutput.BaseStream.CopyTo(file);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("ffmpeg failed: " + err.Result);
    }

    internal static string Capture(string exe, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        _ = stderr.Result;
        return output;
    }
}
