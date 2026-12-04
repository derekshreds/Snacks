using System.Collections.Concurrent;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Playback.Music;

/// <summary>
///     What each device is streaming of the music library, for the control panel's "Now playing" and the History method:
///     the track, the file served (its codec, channels, bitrate and — for FLAC — sample rate and bit depth) and how it was
///     served (the original, or a FLAC/AAC transcode, and the codecs the client said it plays).
///     <para>
///         Music has no playback session: a player fetches a track with Range requests and plays it. So a track counts as
///         streaming from its first request until its runtime has passed (plus <see cref="Linger"/>), or until the device asks
///         for another one. A player fetches the next track ahead (desktop: in the last 30 s); a request for another track
///         while less than <see cref="AheadWindow"/> of the current one is left is held as the next and takes over when the
///         current one would end, so a preload never shows as a skip. Kept in memory only, at most one entry per device.
///     </para>
/// </summary>
public sealed class MusicListeningTracker
{
    /// <summary> How long a track stays listed after its runtime would have ended (a pause, a slow start). </summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(90);

    /// <summary> A request for another track this close to the current one's end is the player fetching ahead (the desktop: 30 s; the TV: its 40 s buffer). </summary>
    public static readonly TimeSpan AheadWindow = TimeSpan.FromSeconds(60);

    /// <summary> Runtime assumed for a track whose duration is unknown. </summary>
    public static readonly TimeSpan UnknownRuntime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<int, DeviceEntry> _devices = new();
    private readonly ConcurrentDictionary<string, FlacFormat?> _flacFormats = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    /// <summary> Raised (outside any lock) when a device starts streaming a track or a listed track ends. </summary>
    public event Action? Changed;

    /// <summary> Creates the tracker. </summary>
    /// <param name="clock"> Time source. </param>
    public MusicListeningTracker(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary> A request for a track's audio. Range requests for the track already listed only keep it alive. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="deviceId"> The device (≤ 0: not tracked). </param>
    /// <param name="track"> The track and its names. </param>
    /// <param name="file"> The file served. </param>
    /// <param name="delivery"> How it is served. </param>
    /// <param name="clientCodecs"> The codecs the client listed, or null when it listed none. </param>
    /// <param name="outputBitrate"> The bitrate of a fixed-rate transcode (bits/s), else null. </param>
    public void Streamed(int userId, int deviceId, MusicTrackNames track, LibraryFile file, MusicDelivery delivery, IReadOnlyList<string>? clientCodecs,
                         int? outputBitrate = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(file);
        if (deviceId <= 0) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        var changed = false;
        var entry = _devices.GetOrAdd(deviceId, _ => new DeviceEntry());
        lock (entry)
        {
            Promote(entry, now);
            if (entry.Current?.Track.Id == track.Id && entry.Current.FileId == file.Id && entry.Current.Delivery == delivery)
            {
                entry.Current.LastRequestAt = now;
            }
            else if (entry.Next?.Track.Id == track.Id && entry.Next.FileId == file.Id && entry.Next.Delivery == delivery)
            {
                entry.Next.LastRequestAt = now;
            }
            else
            {
                var stream = NewStream(userId, deviceId, track, file, delivery, clientCodecs, outputBitrate, now);
                if (entry.Current != null && entry.Current.Track.Id != track.Id && entry.Current.EndsAt - now <= AheadWindow && entry.Current.EndsAt > now)
                {
                    entry.Next = stream;
                }
                else
                {
                    entry.Previous = entry.Current ?? entry.Previous; // a skip: its History row still finds how it was served
                    entry.Current  = stream;
                    entry.Next     = null;
                    changed        = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary> The tracks streaming now, oldest first (expired entries are dropped). </summary>
    public IReadOnlyList<MusicListening> Snapshot()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var list = new List<MusicListening>();
        var changed = false;
        foreach (var (deviceId, entry) in _devices)
        {
            lock (entry)
            {
                changed |= Promote(entry, now);
                if (entry.Current == null || entry.Current.EndsAt + Linger <= now)
                {
                    changed |= entry.Current != null;
                    entry.Current = null;
                    entry.Next    = null;
                    _devices.TryRemove(new KeyValuePair<int, DeviceEntry>(deviceId, entry));
                    continue;
                }
                list.Add(entry.Current.View(now));
            }
        }
        if (changed) Changed?.Invoke();
        return list.OrderBy(item => item.StartedAt).ToList();
    }

    /// <summary> How the latest stream of <paramref name="trackId"/> to <paramref name="deviceId"/> was served, if it was seen. </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="trackId"> The track. </param>
    public MusicDelivery? DeliveryOf(int deviceId, int trackId)
    {
        if (!_devices.TryGetValue(deviceId, out var entry)) return null;
        lock (entry)
        {
            if (entry.Current?.Track.Id == trackId) return entry.Current.Delivery;
            if (entry.Next?.Track.Id == trackId) return entry.Next.Delivery;
            return entry.Previous?.Track.Id == trackId ? entry.Previous.Delivery : null;
        }
    }

    /// <summary> Number of devices listed (without dropping expired ones). </summary>
    public int Count => _devices.Count;

    /// <summary> Whether <paramref name="deviceId"/>'s current or next track is <paramref name="trackId"/> (a Range request needs no names). </summary>
    /// <param name="deviceId"> The device. </param>
    /// <param name="trackId"> The track. </param>
    public bool Lists(int deviceId, int trackId)
    {
        if (!_devices.TryGetValue(deviceId, out var entry)) return false;
        lock (entry) return entry.Current?.Track.Id == trackId || entry.Next?.Track.Id == trackId;
    }

    private bool Promote(DeviceEntry entry, DateTime now)
    {
        if (entry.Next == null || entry.Current == null || entry.Current.EndsAt > now) return false;
        entry.Previous = entry.Current;
        entry.Current  = entry.Next;
        entry.Next     = null;
        // It started when the one before ended, not when it was fetched ahead.
        entry.Current.StartedAt = entry.Previous.EndsAt;
        entry.Current.EndsAt    = entry.Current.StartedAt + entry.Current.Runtime;
        return true;
    }

    private StreamEntry NewStream(int userId, int deviceId, MusicTrackNames track, LibraryFile file, MusicDelivery delivery,
                                  IReadOnlyList<string>? clientCodecs, int? outputBitrate, DateTime now)
    {
        var audio   = StoredJson.DeserializeList<StoredAudioStream>(file.AudioStreamsJson).FirstOrDefault();
        var runtime = track.DurationSeconds is > 0 ? TimeSpan.FromSeconds(track.DurationSeconds.Value)
                    : file.DurationSeconds is > 0  ? TimeSpan.FromSeconds(file.DurationSeconds.Value)
                    : UnknownRuntime;
        var flac = string.Equals(audio?.Codec, "flac", StringComparison.OrdinalIgnoreCase) ? FlacFormatOf(file) : null;
        return new StreamEntry
        {
            UserId        = userId,
            DeviceId      = deviceId,
            Track         = track,
            FileId        = file.Id,
            Delivery      = delivery,
            ClientCodecs  = clientCodecs?.ToArray(),
            OutputBitrate = delivery == MusicDelivery.Aac ? outputBitrate : null,
            Container     = file.Container,
            Codec         = audio?.Codec,
            Profile       = audio?.Profile,
            Channels      = audio?.Channels is > 0 ? audio.Channels : flac?.Channels,
            Layout        = audio?.Layout,
            Bitrate       = audio?.Bitrate ?? file.Bitrate,
            SampleRate    = flac?.SampleRate,
            BitsPerSample = flac?.BitsPerSample,
            Size          = file.Size,
            Runtime       = runtime,
            StartedAt     = now,
            EndsAt        = now + runtime,
            LastRequestAt = now,
        };
    }

    /// <summary> A FLAC file's sample rate, bit depth and channels from its STREAMINFO block (read once per file). </summary>
    private FlacFormat? FlacFormatOf(LibraryFile file)
    {
        var key = file.Id + ":" + file.Size + ":" + file.Mtime;
        if (_flacFormats.TryGetValue(key, out var known)) return known;
        var format = FlacFormat.Read(file.Path);
        if (_flacFormats.Count > 4096) _flacFormats.Clear();
        _flacFormats[key] = format;
        return format;
    }

    private sealed class DeviceEntry
    {
        public StreamEntry? Previous;
        public StreamEntry? Current;
        public StreamEntry? Next;
    }

    private sealed class StreamEntry
    {
        public required int UserId { get; init; }
        public required int DeviceId { get; init; }
        public required MusicTrackNames Track { get; init; }
        public required int FileId { get; init; }
        public required MusicDelivery Delivery { get; init; }
        public string[]? ClientCodecs { get; init; }
        public int? OutputBitrate { get; init; }
        public string? Container { get; init; }
        public string? Codec { get; init; }
        public string? Profile { get; init; }
        public int? Channels { get; init; }
        public string? Layout { get; init; }
        public long? Bitrate { get; init; }
        public int? SampleRate { get; init; }
        public int? BitsPerSample { get; init; }
        public long Size { get; init; }
        public required TimeSpan Runtime { get; init; }
        public DateTime StartedAt { get; set; }
        public DateTime EndsAt { get; set; }
        public DateTime LastRequestAt { get; set; }

        public MusicListening View(DateTime now) => new()
        {
            UserId              = UserId,
            DeviceId            = DeviceId,
            ItemId              = Track.Id,
            Title               = Track.Title,
            Artist              = Track.Artist,
            Album               = Track.Album,
            DurationSeconds     = Runtime.TotalSeconds,
            ElapsedSeconds      = Math.Min(Runtime.TotalSeconds, Math.Max(0, (now - StartedAt).TotalSeconds)),
            StartedAt           = StartedAt,
            Delivery            = Delivery switch { MusicDelivery.Flac => "flac", MusicDelivery.Aac => "aac", _ => "original" },
            OutputCodec         = Delivery switch { MusicDelivery.Flac => "flac", MusicDelivery.Aac => "aac", _ => Codec },
            OutputBitrate       = OutputBitrate,
            ClientCodecs        = ClientCodecs,
            Container           = Container,
            Codec               = Codec,
            Profile             = Profile,
            Channels            = Channels,
            Layout              = Layout,
            Bitrate             = Bitrate,
            SampleRate          = SampleRate,
            BitsPerSample       = BitsPerSample,
            Size                = Size,
        };
    }
}

/// <summary> A track's names for the control panel (read with the stream request). </summary>
/// <param name="Id"> Track id. </param>
/// <param name="Title"> Track title. </param>
/// <param name="Artist"> Artist (the album's), if known. </param>
/// <param name="Album"> Album title, if known. </param>
/// <param name="DurationSeconds"> Runtime, if known. </param>
public sealed record MusicTrackNames(int Id, string Title, string? Artist, string? Album, double? DurationSeconds);

/// <summary> One device's music stream as the control panel shows it (<c>GET /api/media-server/sessions</c> <c>music[]</c>). </summary>
public sealed record MusicListening
{
    /// <summary> The profile. </summary>
    public int UserId { get; init; }

    /// <summary> The device. </summary>
    public int DeviceId { get; init; }

    /// <summary> Profile name (filled in by the controller). </summary>
    public string? ProfileName { get; init; }

    /// <summary> Device name (filled in by the controller). </summary>
    public string? DeviceName { get; init; }

    /// <summary> Track id. </summary>
    public int ItemId { get; init; }

    /// <summary> Track title. </summary>
    public string Title { get; init; } = "";

    /// <summary> Artist. </summary>
    public string? Artist { get; init; }

    /// <summary> Album. </summary>
    public string? Album { get; init; }

    /// <summary> Runtime in seconds. </summary>
    public double DurationSeconds { get; init; }

    /// <summary> Seconds since the stream started (an estimate: a pause is not seen), at most the runtime. </summary>
    public double ElapsedSeconds { get; init; }

    /// <summary> When the stream started (UTC). </summary>
    public DateTime StartedAt { get; init; }

    /// <summary> <c>original</c> (the file as it is), <c>flac</c> or <c>aac</c> (a transcode). </summary>
    public string Delivery { get; init; } = "original";

    /// <summary> The codec the client receives. </summary>
    public string? OutputCodec { get; init; }

    /// <summary> The bitrate the client receives when it is a fixed-rate transcode (bits/s). </summary>
    public int? OutputBitrate { get; init; }

    /// <summary> The codecs the client said it plays (<c>?codecs=</c>); null when it listed none. </summary>
    public IReadOnlyList<string>? ClientCodecs { get; init; }

    /// <summary> Source container. </summary>
    public string? Container { get; init; }

    /// <summary> Source audio codec. </summary>
    public string? Codec { get; init; }

    /// <summary> Source codec profile. </summary>
    public string? Profile { get; init; }

    /// <summary> Source channels. </summary>
    public int? Channels { get; init; }

    /// <summary> Source channel layout. </summary>
    public string? Layout { get; init; }

    /// <summary> Source bitrate (bits/s). </summary>
    public long? Bitrate { get; init; }

    /// <summary> Source sample rate (Hz; FLAC only). </summary>
    public int? SampleRate { get; init; }

    /// <summary> Source bit depth (FLAC only). </summary>
    public int? BitsPerSample { get; init; }

    /// <summary> File size in bytes. </summary>
    public long Size { get; init; }
}

/// <summary> A FLAC file's STREAMINFO facts. </summary>
/// <param name="SampleRate"> Hz. </param>
/// <param name="Channels"> Channel count. </param>
/// <param name="BitsPerSample"> Bit depth. </param>
public sealed record FlacFormat(int SampleRate, int Channels, int BitsPerSample)
{
    /// <summary> Reads the STREAMINFO block at the start of a FLAC file (42 bytes); null when it is not one or cannot be read. </summary>
    /// <param name="path"> The file. </param>
    public static FlacFormat? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64);
            Span<byte> head = stackalloc byte[42];
            if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return null;
            return Parse(head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary> Parses <c>fLaC</c> + the STREAMINFO block header and body. </summary>
    /// <param name="head"> The file's first 42 bytes. </param>
    public static FlacFormat? Parse(ReadOnlySpan<byte> head)
    {
        if (head.Length < 42 || head[0] != (byte)'f' || head[1] != (byte)'L' || head[2] != (byte)'a' || head[3] != (byte)'C') return null;
        if ((head[4] & 0x7F) != 0) return null; // the first metadata block is always STREAMINFO (type 0)
        // STREAMINFO body at 8: min/max block (4), min/max frame (6), then 20 bits rate, 3 bits channels-1, 5 bits bps-1.
        var b = head[18..];
        var rate     = (b[0] << 12) | (b[1] << 4) | (b[2] >> 4);
        var channels = ((b[2] >> 1) & 0x07) + 1;
        var bits     = (((b[2] & 0x01) << 4) | (b[3] >> 4)) + 1;
        return rate > 0 ? new FlacFormat(rate, channels, bits) : null;
    }
}
