using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Playback.Decisions;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary>
///     Which request of a playback session a start-timeline stamp or a <c>503 capacity</c> answer belongs to.
/// </summary>
public enum StartRequest
{
    /// <summary> The master playlist. </summary>
    Master,

    /// <summary> The session's video (main) rendition: its init, the init of segment n, its media segments. </summary>
    Video,

    /// <summary> An audio rendition: its init and segments. </summary>
    Audio,
}

/// <summary>
///     When each step of a playback session's start happened — the create received, the playback decided,
///     the create answered, the first master playlist served, the first init served, the first media byte served (an HLS segment, or a
///     Direct Play range) — in milliseconds from the create, with the <c>503 capacity</c> answers before that first byte. It writes one
///     Information line per session: at its first media byte, or when the session ends without one. That line is what attributes a slow
///     start (the server's create, its first segment, or the client) without a probe. It carries the session id and the path kind only:
///     no token, no profile, no title, no path.
///     <para>"init" and "first media byte" are the session's <b>video</b> (main) rendition's — an audio
///     rendition's init and segments, which hls.js loads in parallel and usually first, stamp nothing (they would report the audio's
///     first byte as the start's) — and "503s before it" counts every <c>503 capacity</c> answered to the session's master, video and audio
///     requests before that first video byte, and nothing else (a <c>422</c> or a <c>410</c> is no capacity answer), with its share per
///     request kind.</para>
/// </summary>
public sealed class PlaybackStartTimeline
{
    private readonly object _sync = new();
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly long _received;
    private readonly long _decided;
    private long? _created, _master, _init, _firstByte;
    private string? _producer;
    private int _capacityAnswers;
    private int _masterCapacity, _videoCapacity, _audioCapacity;
    private bool _written;

    /// <summary> Starts the timeline of <paramref name="sessionId"/>. </summary>
    /// <param name="logger"> Where its line goes (null: nowhere). </param>
    /// <param name="sessionId"> The session (<c>ps_…</c>). </param>
    /// <param name="method"> How it plays (the path kind). </param>
    /// <param name="received"> <see cref="Stopwatch.GetTimestamp"/> when the create arrived. </param>
    /// <param name="decided"> <see cref="Stopwatch.GetTimestamp"/> when its playback was decided and planned. </param>
    public PlaybackStartTimeline(Microsoft.Extensions.Logging.ILogger? logger, string sessionId, PlaybackMethod method, long received, long decided)
    {
        _logger   = logger;
        SessionId = sessionId;
        Method    = method;
        _received = received;
        _decided  = decided;
    }

    /// <summary> The session. </summary>
    public string SessionId { get; }

    /// <summary> How it plays. </summary>
    public PlaybackMethod Method { get; }

    /// <summary> Whether its line was written. </summary>
    public bool Written
    {
        get { lock (_sync) return _written; }
    }

    /// <summary> The create was answered. </summary>
    public void Created() => Mark(ref _created);

    /// <summary> A master playlist was served (the first one counts). </summary>
    public void Master() => Mark(ref _master);

    /// <summary> The video rendition's init segment was served (the first one counts). </summary>
    public void Init() => Mark(ref _init);

    /// <summary> A <c>503 capacity</c> answered the session's <paramref name="kind"/> request; counted while no video byte was served. </summary>
    /// <param name="kind"> The master, the video rendition, or an audio rendition. </param>
    public void CapacityAnswer(StartRequest kind)
    {
        lock (_sync)
        {
            if (_firstByte != null) return;
            _capacityAnswers++;
            switch (kind)
            {
                case StartRequest.Master: _masterCapacity++; break;
                case StartRequest.Audio:  _audioCapacity++; break;
                default:                  _videoCapacity++; break;
            }
        }
    }

    /// <summary> The video's first media byte was served (an HLS video segment, a Direct Play range): writes the line. </summary>
    /// <param name="producer"> Who made it (<c>local</c>, an opaque node label; null: a file read or unknown). </param>
    public void FirstByte(string? producer = null)
    {
        lock (_sync)
        {
            if (_firstByte != null) return;
            _firstByte = Stopwatch.GetTimestamp();
            _producer  = producer;
        }
        Write(ended: false);
    }

    /// <summary> The session ended: writes the line if no media byte was ever served. </summary>
    public void Ended() => Write(ended: true);

    /// <summary> The line's text (also what a test reads). </summary>
    public string Describe()
    {
        lock (_sync)
            return string.Create(CultureInfo.InvariantCulture,
                $"create {Ms(_created)} (decided {Ms(_decided)}) · master {Ms(_master)} · init {Ms(_init)} · first media byte {Ms(_firstByte)}{(_producer is { } who ? " from " + who : "")} · 503s before it {_capacityAnswers} (master {_masterCapacity}, video {_videoCapacity}, audio {_audioCapacity})");
    }

    private void Mark(ref long? stage)
    {
        lock (_sync) stage ??= Stopwatch.GetTimestamp();
    }

    private string Ms(long? at) => at is { } t ? Math.Round(Stopwatch.GetElapsedTime(_received, t).TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + " ms" : "-";

    private void Write(bool ended)
    {
        string text;
        lock (_sync)
        {
            if (_written) return;
            _written = true;
            text = Describe();
        }
        if (ended) _logger?.LogInformation("Playback start {SessionId} ({Method}), ended with no media served: {Timeline}", SessionId, Method, text);
        else _logger?.LogInformation("Playback start {SessionId} ({Method}): {Timeline}", SessionId, Method, text);
    }
}
