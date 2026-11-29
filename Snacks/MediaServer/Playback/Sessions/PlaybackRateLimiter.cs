namespace Snacks.MediaServer.Playback.Sessions;

/// <summary> What a profile does that the <see cref="PlaybackRateLimiter"/> meters. </summary>
public enum PlaybackRateKind
{
    /// <summary> <c>POST /playback/sessions</c>. </summary>
    Create,

    /// <summary> <c>PATCH /playback/sessions/{id}</c>. </summary>
    Patch,
}

/// <summary> How <see cref="PlaybackSessionManager.Register"/> ended. </summary>
public enum PlaybackRegistration
{
    /// <summary> The session is live. </summary>
    Registered,

    /// <summary> The media server was turned off meanwhile. </summary>
    Disabled,

    /// <summary> The profile's or device's credentials changed while the session was being created (it would outlive them). </summary>
    Revoked,
}

/// <summary>
///     Per-profile token buckets for session creates and PATCHes: each create or PATCH opens engine
///     work (a stream set, ffmpeg priming, a source lease), so a profile that loops them is slowed down — generously, so
///     a viewer zapping between titles or tracks never notices. Thread-safe; state for idle profiles is dropped.
/// </summary>
public sealed class PlaybackRateLimiter
{
    private readonly object _sync = new();
    private readonly Dictionary<(int UserId, PlaybackRateKind Kind), Bucket> _buckets = new();
    private readonly TimeProvider _clock;

    /// <summary> Creates the limiter. </summary>
    /// <param name="clock"> Time source. </param>
    public PlaybackRateLimiter(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    /// <summary> Burst and refill (tokens per second) of each kind. </summary>
    private static (double Burst, double PerSecond) Limits(PlaybackRateKind kind) => kind switch
    {
        PlaybackRateKind.Create => (20, 1),
        _                       => (30, 2),
    };

    /// <summary> Takes one token for <paramref name="userId"/>; false (and how long to wait) when the bucket is empty. </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="kind"> Create or PATCH. </param>
    /// <param name="retryAfter"> When a token is available again (zero on success). </param>
    public bool TryTake(int userId, PlaybackRateKind kind, out TimeSpan retryAfter)
    {
        var (burst, perSecond) = Limits(kind);
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            if (_buckets.Count > 4096) Prune(now);
            if (!_buckets.TryGetValue((userId, kind), out var bucket)) _buckets[(userId, kind)] = bucket = new Bucket { Tokens = burst, At = now };
            var elapsed = Math.Max(0, (now - bucket.At).TotalSeconds);
            bucket.Tokens = Math.Min(burst, bucket.Tokens + elapsed * perSecond);
            bucket.At     = now;
            if (bucket.Tokens >= 1)
            {
                bucket.Tokens -= 1;
                retryAfter = TimeSpan.Zero;
                return true;
            }
            retryAfter = TimeSpan.FromSeconds((1 - bucket.Tokens) / perSecond);
            return false;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, bucket) in _buckets.ToList())
            if (now - bucket.At > TimeSpan.FromMinutes(5)) _buckets.Remove(key);
    }

    private sealed class Bucket
    {
        public double Tokens { get; set; }
        public DateTimeOffset At { get; set; }
    }
}
