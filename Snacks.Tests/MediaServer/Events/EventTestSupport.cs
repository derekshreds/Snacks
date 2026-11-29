using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Snacks.Tests.MediaServer.Events;

/******************************************************************
 *  Event-stream test support: an SSE reader over HttpClient, a
 *  capture stream for the connection's writer and a TimeProvider
 *  whose timers fire only when the test advances it.
 ******************************************************************/

/// <summary> One parsed SSE frame: a comment (<c>:ok</c>, <c>:ping</c>) or a named event with its data. </summary>
internal sealed record SseFrame(string? Comment, string? Event, string? Data)
{
    public bool IsPing => Comment == "ping";

    public JsonNode? Json => Data == null ? null : JsonNode.Parse(Data);

    public override string ToString() => Comment != null ? $":{Comment}" : $"{Event} {Data}";
}

/// <summary> Incremental SSE parser (same rules as the player's <c>createSseParser</c>, but comments are kept). </summary>
internal sealed class SseParser
{
    private string? _event;
    private readonly List<string> _data = new();

    /// <summary> Feeds one line (without its line end); returns a frame when one completes. </summary>
    public SseFrame? Line(string line)
    {
        if (line.Length == 0)
        {
            if (_data.Count == 0 && _event == null) return null;
            var frame = new SseFrame(null, _event ?? "message", string.Join('\n', _data));
            _event = null;
            _data.Clear();
            return frame;
        }
        if (line.StartsWith(':')) return new SseFrame(line[1..].Trim(), null, null);
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
        if (field == "event") _event = value;
        else if (field == "data") _data.Add(value);
        return null;
    }

    /// <summary> Every frame of a complete stream text. </summary>
    public static List<SseFrame> ParseAll(string text)
    {
        var parser = new SseParser();
        var frames = new List<SseFrame>();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var frame = parser.Line(line);
            if (frame != null) frames.Add(frame);
        }
        return frames;
    }
}

/// <summary>
///     An open <c>GET /api/media/v1/events</c> response read in the background: frames arrive in <see cref="NextAsync"/>,
///     and <see cref="Ended"/> completes when the server closes the stream.
/// </summary>
internal sealed class EventStreamClient : IAsyncDisposable
{
    private readonly HttpClient              _client;
    private readonly HttpResponseMessage     _response;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<SseFrame>       _frames = Channel.CreateUnbounded<SseFrame>();
    private readonly List<SseFrame>          _all = new();

    private EventStreamClient(HttpClient client, HttpResponseMessage response, bool read)
    {
        _client   = client;
        _response = response;
        Ended     = read ? Task.Run(PumpAsync) : Task.CompletedTask;
    }

    public HttpResponseMessage Response => _response;

    /// <summary> Completes when the server ended the stream (or the client stopped reading it). </summary>
    public Task Ended { get; }

    /// <summary> Every frame received so far. </summary>
    public IReadOnlyList<SseFrame> All
    {
        get { lock (_all) return _all.ToList(); }
    }

    /// <summary> Opens a stream with <paramref name="bearer"/>; <paramref name="read"/> = false leaves it unread (a slow consumer). </summary>
    public static async Task<EventStreamClient> OpenAsync(Uri baseAddress, string? bearer, bool read = true, string? forwardedFor = null)
    {
        var client  = new HttpClient { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan };
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/media/v1/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (forwardedFor != null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return new EventStreamClient(client, response, read && response.IsSuccessStatusCode);
    }

    /// <summary> The next frame matching <paramref name="match"/> (others are skipped), or <see langword="null"/> after <paramref name="timeout"/>. </summary>
    public async Task<SseFrame?> NextAsync(Func<SseFrame, bool> match, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (await _frames.Reader.WaitToReadAsync(cts.Token))
            {
                while (_frames.Reader.TryRead(out var frame))
                {
                    if (match(frame)) return frame;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        return null;
    }

    /// <summary> The next named event (pings skipped). </summary>
    public Task<SseFrame?> NextEventAsync(TimeSpan timeout) => NextAsync(f => f.Event != null, timeout);

    /// <summary> Named events received within <paramref name="window"/> (pings skipped). </summary>
    public async Task<List<SseFrame>> EventsWithinAsync(TimeSpan window)
    {
        var events   = new List<SseFrame>();
        var deadline = DateTime.UtcNow + window;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return events;
            var frame = await NextEventAsync(left);
            if (frame == null) return events;
            events.Add(frame);
        }
    }

    /// <summary> Whether the server ends the stream within <paramref name="timeout"/>. </summary>
    public async Task<bool> EndsWithinAsync(TimeSpan timeout) => await Task.WhenAny(Ended, Task.Delay(timeout)) == Ended;

    private async Task PumpAsync()
    {
        try
        {
            await using var stream = await _response.Content.ReadAsStreamAsync(_stop.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var parser = new SseParser();
            while (true)
            {
                var line = await reader.ReadLineAsync(_stop.Token);
                if (line == null) break;
                var frame = parser.Line(line);
                if (frame == null) continue;
                lock (_all) _all.Add(frame);
                _frames.Writer.TryWrite(frame);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException or ArgumentException)
        {
            // Stopped by the test (the response may be disposed before the reader opened it) or the connection was reset:
            // the stream ended either way.
        }
        finally
        {
            _frames.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _response.Dispose();
        try { await Ended.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }
        _client.Dispose();
        _stop.Dispose();
    }
}

/// <summary>
///     A response-body stand-in for <see cref="Snacks.MediaServer.Events.PlayerEventConnection"/>: records every write
///     and can block writes (a client that stopped reading) until <see cref="Release"/>.
/// </summary>
internal sealed class CaptureStream : Stream
{
    private readonly StringBuilder _text = new();
    private TaskCompletionSource _gate = CompletedGate();
    private readonly SemaphoreSlim _changed = new(0);

    public string Text
    {
        get { lock (_text) return _text.ToString(); }
    }

    public List<SseFrame> Frames => SseParser.ParseAll(Text);

    public int Writes { get; private set; }

    /// <summary> Makes every later write wait until <see cref="Release"/> (or the write's token fires). </summary>
    public void Block()
    {
        lock (_text) _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release()
    {
        TaskCompletionSource gate;
        lock (_text) gate = _gate;
        gate.TrySetResult();
    }

    /// <summary> Waits until the captured text satisfies <paramref name="condition"/>. </summary>
    public async Task<bool> WaitForAsync(Func<string, bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition(Text))
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            await _changed.WaitAsync(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50));
        }
        return true;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Task gate;
        lock (_text) gate = _gate.Task;
        await gate.WaitAsync(cancellationToken);
        lock (_text)
        {
            _text.Append(Encoding.UTF8.GetString(buffer.Span));
            Writes++;
        }
        _changed.Release();
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Flush() { }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    private static TaskCompletionSource CompletedGate()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        return gate;
    }
}

/// <summary> A <see cref="TimeProvider"/> whose clock and timers move only when the test calls <see cref="Advance"/>. </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object            _sync = new();
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync) return _now + _wallOffset;
    }

    private readonly long _frequency;

    /// <summary>
    ///     The timestamp runs at <paramref name="timestampFrequency"/> per second, by default the
    ///     production 1,000,000,000 (the monotonic clock's nanoseconds on macOS and Linux), not <see cref="TimeSpan.TicksPerSecond"/>: at a
    ///     frequency of TicksPerSecond a missing timestamp-to-ticks conversion is a factor of 1 and no test can see it.
    /// </summary>
    public ManualTimeProvider(long timestampFrequency = ProductionTimestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);
        _frequency = timestampFrequency;
    }

    /// <summary> The production timestamp frequency (<see cref="System.Diagnostics.Stopwatch.Frequency"/> on macOS and Linux). </summary>
    public const long ProductionTimestampFrequency = 1_000_000_000;

    // The timestamp moves with the clock (TimeProvider.System's is the monotonic Stopwatch; this one's ticks of the manual clock), so code
    // that times on GetTimestamp/GetElapsedTime sees the manual time, never the real Stopwatch. Counted from the Unix epoch and scaled to
    // the frequency (2026 is ≈ 1.8e18 ns, inside a long; UtcTicks × 100 is not).
    /// <inheritdoc/>
    public override long TimestampFrequency => _frequency;

    /// <inheritdoc/>
    public override long GetTimestamp()
    {
        lock (_sync) return (long)((Int128)(_now.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * _frequency / TimeSpan.TicksPerSecond);
    }

    private TimeSpan _wallOffset;

    /// <summary>
    ///     Steps the WALL clock alone (<see cref="GetUtcNow"/>) by <paramref name="by"/>, as an NTP correction
    ///     does — the timestamp and the timers do not move.
    /// </summary>
    public void StepWallClock(TimeSpan by)
    {
        lock (_sync) _wallOffset += by;
    }

    /// <summary> Timers created and not disposed. </summary>
    public int ActiveTimers
    {
        get { lock (_sync) return _timers.Count(t => !t.Disposed); }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_sync)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Schedule(_now, dueTime, period);
            _timers.Add(timer);
            return timer;
        }
    }

    /// <summary> Moves the clock and fires every timer that came due, in order (periodic timers may fire several times). </summary>
    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_sync) target = _now + by;
        while (true)
        {
            ManualTimer? next;
            lock (_sync)
            {
                next = _timers.Where(t => !t.Disposed && t.DueAt <= target).MinBy(t => t.DueAt);
                if (next == null)
                {
                    _now = target;
                    return;
                }
                _now = next.DueAt!.Value;
                next.Advanced();
            }
            next.Fire();
        }
    }

    internal sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; private set; }
        public TimeSpan Period { get; private set; }
        public bool Disposed { get; private set; }

        public void Schedule(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
        {
            Period = period;
            DueAt  = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
        }

        public void Advanced() => DueAt = Period > TimeSpan.Zero && Period != Timeout.InfiniteTimeSpan ? DueAt + Period : null;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._sync) Schedule(owner._now, dueTime, period);
            return true;
        }

        public void Dispose()
        {
            lock (owner._sync) Disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
