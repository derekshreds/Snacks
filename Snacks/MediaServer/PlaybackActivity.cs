namespace Snacks.MediaServer;

/// <summary>
///     Whether playback is starting or decoding a lead on this server — what background work yields to. The
///     playback engine marks it while a transcode producer runs without its first segment or a request is held (<see cref="Active"/>, every
///     scheduler tick), and a session create marks it for <see cref="CreateSeconds"/> (<see cref="Created"/>); it stays busy
///     <see cref="QuietSeconds"/> after the last mark. Background work that takes CPU (the artwork pre-render) waits while it is busy:
///     measured, the pre-render's backlog after a scan took ≈ 0.24 core from a stress-film lead that wanted 5.3 of 6 (+1.67 s to its first
///     picture) and 40–65 ms from a cluster start on one host — background work taking CPU from playback by design.
///     <para>A background render already running when playback turns busy gives its CPU back at once — it pauses between its steps
///     whenever playback is busy — and the next render does not start.</para>
///     <para>A local lead apart (<see cref="LeadActive"/>: a transcode
///     producer on this host before its first segment) — the starvation floor's render, which runs however busy playback is, still never runs
///     beside one: it waits for a moment between local leads (<see cref="LeadBusyFor"/>).</para>
/// </summary>
public sealed class PlaybackActivity
{
    /// <summary> How long after the last mark playback still counts as busy (3 s). </summary>
    public const double QuietSeconds = 3;

    /// <summary> How long a session create counts as playback starting (5 s; then <see cref="QuietSeconds"/>). </summary>
    public const double CreateSeconds = 5;

    /// <summary> How long after its last mark a local lead still counts (1 s: four scheduler ticks of 250 ms). </summary>
    public const double LeadQuietSeconds = 1;

    private readonly TimeProvider _time;
    private long _busyUntil = long.MinValue;
    private long _leadUntil = long.MinValue;
    private long _marks;

    /// <summary> Creates the tracker. </summary>
    /// <param name="time"> The clock its quiet time runs on (the system's; a test's). </param>
    public PlaybackActivity(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary> Playback is starting or decoding a lead now (a producer before its first segment, a held request). </summary>
    public void Active() => Extend(0);

    /// <summary>
    ///     A transcode producer on this host is decoding its lead (it has no first segment yet) — playback is busy
    ///     (<see cref="Active"/>) and a local lead runs (<see cref="LeadBusyFor"/>, <see cref="LeadQuietSeconds"/> after the last mark). A
    ///     producer on a cluster node is no local lead: it costs this host nothing.
    /// </summary>
    public void LeadActive()
    {
        Active();
        Raise(ref _leadUntil, _time.GetTimestamp() + (long)(LeadQuietSeconds * _time.TimestampFrequency));
    }

    /// <summary> How much longer a local lead counts as running if nothing marks it again (zero: none runs). </summary>
    public TimeSpan LeadBusyFor => Left(Interlocked.Read(ref _leadUntil));

    /// <summary> A session create arrived: playback is starting for the next <see cref="CreateSeconds"/>. </summary>
    public void Created() => Extend(CreateSeconds);

    /// <summary> Marks counted so far (a test reads it). </summary>
    public long Marks => Interlocked.Read(ref _marks);

    /// <summary> Whether playback is busy now (marked within <see cref="QuietSeconds"/>, or a create's time not over). </summary>
    public bool IsBusy => BusyFor > TimeSpan.Zero;

    /// <summary> How much longer playback stays busy if nothing marks it again (zero when it is quiet). </summary>
    public TimeSpan BusyFor => Left(Interlocked.Read(ref _busyUntil));

    private TimeSpan Left(long until)
    {
        if (until == long.MinValue) return TimeSpan.Zero;
        var left = until - _time.GetTimestamp();
        return left <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)left / _time.TimestampFrequency);
    }

    private void Extend(double seconds)
    {
        Interlocked.Increment(ref _marks);
        Raise(ref _busyUntil, _time.GetTimestamp() + (long)((seconds + QuietSeconds) * _time.TimestampFrequency));
    }

    private static void Raise(ref long field, long until)
    {
        var seen = Interlocked.Read(ref field);
        while (seen < until)
        {
            var was = Interlocked.CompareExchange(ref field, until, seen);
            if (was == seen) return;
            seen = was;
        }
    }
}
