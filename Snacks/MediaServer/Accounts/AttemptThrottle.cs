namespace Snacks.MediaServer.Accounts;

/// <summary> Curve and bounds of an <see cref="AttemptThrottle"/>. </summary>
public sealed class AttemptThrottleOptions
{
    /// <summary>
    ///     Failures allowed before the first lock: the <see cref="FreeFailures"/>th failure locks for <see cref="InitialLock"/>. 0 means 1:
    ///     the first failure locks for <see cref="InitialLock"/>, not twice that (one doubling too many would contradict the
    ///     settings text "First lock … each further wrong PIN doubles it").
    /// </summary>
    public int FreeFailures { get; set; } = 3;

    /// <summary> First lock (after <see cref="FreeFailures"/> failures); each further failure doubles it. </summary>
    public TimeSpan InitialLock { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary> Longest lock. </summary>
    public TimeSpan MaxLock { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary> A key that never reached a lock starts over after this long without an attempt. </summary>
    public TimeSpan ForgetAfter { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     A key that reached a lock (at least <see cref="FreeFailures"/> failures) is kept this long after its last attempt,
    ///     so a patient guesser who pauses for an hour does not get the free attempts back (a 4-digit PIN would otherwise
    ///     fall in half the time).
    /// </summary>
    public TimeSpan EscalatedForgetAfter { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    ///     Keys tracked at most. Beyond it, idle keys and then the least recently attempted keys below a lock are dropped;
    ///     then client-address keys (<see cref="AttemptThrottle.AddressKeyPrefix"/>), least recently attempted first, even
    ///     ones that reached a lock. Account and PIN keys that reached a lock are never dropped, and neither are the keys of
    ///     the attempt being made — when the table is full of them, an attempt that needs a new key is refused
    ///     (<see cref="FullTableRetryAfter"/>) instead of resetting someone's counter.
    /// </summary>
    public int MaxKeys { get; init; } = 20_000;

    /// <summary> Wait reported when the table is full of locked-out account or PIN keys and an attempt needs a new one. </summary>
    public TimeSpan FullTableRetryAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary> A copy (the PIN throttle's own, which follows the settings' PIN lockout). </summary>
    public AttemptThrottleOptions Copy() => new()
    {
        FreeFailures = FreeFailures, InitialLock = InitialLock, MaxLock = MaxLock, ForgetAfter = ForgetAfter,
        EscalatedForgetAfter = EscalatedForgetAfter, MaxKeys = MaxKeys, FullTableRetryAfter = FullTableRetryAfter,
    };
}

/// <summary> Outcome of <see cref="AttemptThrottle.TryBegin"/>. </summary>
/// <param name="Allowed"> Whether the attempt may proceed (it has been counted). </param>
/// <param name="RetryAfterSeconds"> When refused: seconds until the longest lock among the keys ends. </param>
public readonly record struct ThrottleDecision(bool Allowed, int RetryAfterSeconds);

/// <summary>
///     Exponential backoff for credential attempts, keyed by strings such as <c>login-ip:{address}</c>,
///     <c>login-user:{name}</c>, <c>pin:{device}:{profile}</c> and <c>pin-profile:{profile}</c>. The first
///     <see cref="AttemptThrottleOptions.FreeFailures"/> failures are free; the next locks the key for 5 s, and every
///     further failure doubles the lock up to 15 min.
///     <para>An attempt is <b>reserved before it is verified</b> (<see cref="TryBegin"/> counts it as a failure at once),
///     so concurrent attempts cannot all slip past the check before any failure is recorded. A success
///     clears the key (<see cref="Succeeded"/>) or gives back just its own reservation (<see cref="Cancel"/>, also used
///     when the attempt never ran, e.g. the hash gate had no capacity).</para>
///     In-memory: a restart forgets the counters (acceptable — the per-key curve resumes within a few attempts). The module
///     keeps one instance for sign-in keys and another for PIN keys, so a flood of sign-in attempts cannot crowd PIN
///     counters out of the table.
///     <para>A full table gives up client-address counters before anything else that reached a lock: an address is the
///     cheap part of an attempt to change (and IPv6 clients are keyed by their /64, so even that costs a real network),
///     while the account and PIN counters are what stop guessing. Without that, a table filled with locked-out address
///     keys would refuse every new sign-in for a day.</para>
/// </summary>
public sealed class AttemptThrottle
{
    /// <summary>
    ///     Prefix of client-address keys (<c>login-ip:{address}</c>, the address from
    ///     <c>ClientNetwork.GetTrustedClientKey</c>) — the only keys that reached a lock which a full table may evict.
    /// </summary>
    public const string AddressKeyPrefix = "login-ip:";

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock                      _lock    = new();
    private readonly AttemptThrottleOptions    _options;
    private readonly TimeProvider              _clock;

    /// <summary> Creates the throttle. </summary>
    /// <param name="options"> Curve and bounds. </param>
    /// <param name="clock"> Time source. </param>
    public AttemptThrottle(AttemptThrottleOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        _options = options;
        _clock   = clock;
    }

    /// <summary>
    ///     Refuses while any key is locked; otherwise counts one (pessimistic) failure on every key and lets the attempt
    ///     proceed. Report the outcome with <see cref="Succeeded"/> / <see cref="Cancel"/>; a failure needs no call.
    /// </summary>
    /// <param name="keys"> The keys this attempt counts against. </param>
    public ThrottleDecision TryBegin(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var now = _clock.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var wait = TimeSpan.Zero;
            foreach (var key in keys)
            {
                var entry = Current(key, now);
                if (entry != null && entry.LockedUntil > now && entry.LockedUntil - now > wait) wait = entry.LockedUntil - now;
            }
            if (wait > TimeSpan.Zero) return new ThrottleDecision(false, Seconds(wait));

            var newKeys = keys.Distinct(StringComparer.Ordinal).Count(key => !_entries.ContainsKey(key));
            if (newKeys > 0 && _entries.Count + newKeys > _options.MaxKeys)
            {
                Prune(now, newKeys, keys);
                if (_entries.Count + newKeys > _options.MaxKeys) return new ThrottleDecision(false, Seconds(_options.FullTableRetryAfter));
            }
            foreach (var key in keys)
            {
                var entry = Current(key, now) ?? (_entries[key] = new Entry());
                entry.Failures++;
                entry.LastAttempt = now;
                entry.LockedUntil = entry.Failures >= LockAt ? now + LockFor(entry.Failures) : DateTime.MinValue;
            }
            return new ThrottleDecision(true, 0);
        }
    }

    /// <summary> Seconds until every key is unlocked (0 when none is locked). </summary>
    /// <param name="keys"> The keys. </param>
    public int RetryAfterSeconds(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var now = _clock.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var wait = TimeSpan.Zero;
            foreach (var key in keys)
            {
                var entry = Current(key, now);
                if (entry != null && entry.LockedUntil - now > wait) wait = entry.LockedUntil - now;
            }
            return wait > TimeSpan.Zero ? Seconds(wait) : 0;
        }
    }

    /// <summary> The attempt succeeded: forget these keys. </summary>
    /// <param name="keys"> The keys to clear. </param>
    public void Succeeded(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_lock)
            foreach (var key in keys) _entries.Remove(key);
    }

    /// <summary> Gives back one reserved attempt on each key (the attempt did not count). </summary>
    /// <param name="keys"> The keys. </param>
    public void Cancel(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_lock)
        {
            foreach (var key in keys)
            {
                if (!_entries.TryGetValue(key, out var entry)) continue;
                entry.Failures = Math.Max(0, entry.Failures - 1);
                if (entry.Failures == 0) { _entries.Remove(key); continue; }
                entry.LockedUntil = entry.Failures >= LockAt ? entry.LastAttempt + LockFor(entry.Failures) : DateTime.MinValue;
            }
        }
    }

    /// <summary> Number of keys tracked (tests, diagnostics). </summary>
    internal int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary>
    ///     The failure that locks first — <see cref="AttemptThrottleOptions.FreeFailures"/>, at least the
    ///     first: it locks for <see cref="AttemptThrottleOptions.InitialLock"/>, and each failure after it doubles the lock.
    /// </summary>
    private int LockAt => Math.Max(1, _options.FreeFailures);

    private TimeSpan LockFor(int failures)
    {
        var doublings = Math.Min(30, failures - LockAt);
        var ticks     = _options.InitialLock.Ticks * Math.Pow(2, doublings);
        return ticks >= _options.MaxLock.Ticks ? _options.MaxLock : TimeSpan.FromTicks((long)ticks);
    }

    private Entry? Current(string key, DateTime now)
    {
        if (!_entries.TryGetValue(key, out var entry)) return null;
        if (IsIdle(entry, now))
        {
            _entries.Remove(key);
            return null;
        }
        return entry;
    }

    /// <summary> Unlocked and quiet for long enough to start over (longer once it ever reached a lock). </summary>
    private bool IsIdle(Entry entry, DateTime now)
        => entry.LockedUntil <= now
           && now - entry.LastAttempt >= (entry.Failures >= LockAt ? _options.EscalatedForgetAfter : _options.ForgetAfter);

    /// <summary> Makes room for <paramref name="needed"/> new keys if it can (never one of <paramref name="attempt"/>'s own keys). </summary>
    private void Prune(DateTime now, int needed, string[] attempt)
    {
        foreach (var key in _entries.Where(pair => IsIdle(pair.Value, now)).Select(pair => pair.Key).ToList())
            _entries.Remove(key);
        if (_entries.Count + needed <= _options.MaxKeys) return;
        // Still full: drop the least recently attempted half of the keys that never reached a lock.
        var below = _entries.Where(pair => pair.Value.Failures < LockAt && !attempt.Contains(pair.Key, StringComparer.Ordinal)).ToList();
        foreach (var key in below.OrderBy(pair => pair.Value.LastAttempt)
                                 .Take(Math.Max(1, below.Count / 2))
                                 .Select(pair => pair.Key).ToList())
            _entries.Remove(key);
        if (_entries.Count + needed <= _options.MaxKeys) return;
        // Still full of keys that reached a lock: give up the least recently attempted client-address keys — enough for
        // this attempt, in batches of 1 % so a flood does not sort the table on every request. Account and PIN keys are
        // what the throttle is for and are never evicted (TryBegin refuses the new key instead).
        var excess    = _entries.Count + needed - _options.MaxKeys;
        var addresses = _entries.Where(pair => pair.Key.StartsWith(AddressKeyPrefix, StringComparison.Ordinal)
                                               && !attempt.Contains(pair.Key, StringComparer.Ordinal)).ToList();
        foreach (var key in addresses.OrderBy(pair => pair.Value.LastAttempt)
                                     .Take(Math.Max(excess, _options.MaxKeys / 100))
                                     .Select(pair => pair.Key).ToList())
            _entries.Remove(key);
    }

    private static int Seconds(TimeSpan wait) => (int)Math.Ceiling(wait.TotalSeconds);

    private sealed class Entry
    {
        public int      Failures;
        public DateTime LastAttempt;
        public DateTime LockedUntil = DateTime.MinValue;
    }
}

/******************************************************************
 *  Rate Buckets
 ******************************************************************/

/// <summary> Size and refill of a <see cref="RateBuckets"/>. </summary>
/// <param name="Capacity"> Requests a key may make in a burst. </param>
/// <param name="RefillEvery"> One more request becomes available this often. </param>
/// <param name="MaxKeys"> Keys tracked at most (full buckets — no different from an unknown key — are dropped first). </param>
public sealed record RateBucketOptions(int Capacity, TimeSpan RefillEvery, int MaxKeys = 20_000);

/// <summary>
///     Token buckets keyed by string, for successful operations that must not run in a loop — e.g. access tokens minted per
///     device, accounts signed in per username. Unlike <see cref="AttemptThrottle"/> (failures of a guessable secret),
///     these keys only exist after the caller proved a credential, so they cannot be minted at will by an anonymous client.
///     In-memory; a restart refills every bucket.
/// </summary>
public sealed class RateBuckets
{
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly Lock                       _lock    = new();
    private RateBucketOptions                   _options;
    private readonly TimeProvider               _clock;

    /// <summary> Creates the buckets. </summary>
    /// <param name="options"> Capacity and refill. </param>
    /// <param name="clock"> Time source. </param>
    public RateBuckets(RateBucketOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        if (options.Capacity < 1) throw new ArgumentOutOfRangeException(nameof(options), "Capacity must be at least 1.");
        if (options.RefillEvery <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "RefillEvery must be positive.");
        _options = options;
        _clock   = clock;
    }

    /// <summary>
    ///     Takes a new capacity and refill (a saved setting); a no-op when they are the same. Each bucket keeps
    ///     what it holds, never more than the new capacity.
    /// </summary>
    /// <param name="options"> The new capacity and refill. </param>
    public void Reconfigure(RateBucketOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Capacity < 1) throw new ArgumentOutOfRangeException(nameof(options), "Capacity must be at least 1.");
        if (options.RefillEvery <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "RefillEvery must be positive.");
        lock (_lock)
        {
            if (options == _options) return;
            _options = options;
            foreach (var bucket in _buckets.Values) bucket.Tokens = Math.Min(bucket.Tokens, options.Capacity);
        }
    }

    /// <summary> Spends one request of <paramref name="key"/>, or answers how long until one is available. </summary>
    /// <param name="key"> The key (e.g. <c>device:42</c>). </param>
    public ThrottleDecision TryTake(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var now = _clock.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var bucket = Current(key, now);
            if (bucket.Tokens < 1) return new ThrottleDecision(false, Wait(bucket));
            bucket.Tokens -= 1;
            if (!_buckets.ContainsKey(key))
            {
                if (_buckets.Count >= _options.MaxKeys) Prune(now);
                _buckets[key] = bucket;
            }
            return new ThrottleDecision(true, 0);
        }
    }

    /// <summary> Seconds until <paramref name="key"/> may make a request (0 when it may now); spends nothing. </summary>
    /// <param name="key"> The key. </param>
    public int RetryAfterSeconds(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var now = _clock.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var bucket = Current(key, now);
            return bucket.Tokens >= 1 ? 0 : Wait(bucket);
        }
    }

    /// <summary> Number of keys tracked (tests, diagnostics). </summary>
    internal int Count
    {
        get { lock (_lock) return _buckets.Count; }
    }

    private Bucket Current(string key, DateTime now)
    {
        if (!_buckets.TryGetValue(key, out var bucket)) return new Bucket { Tokens = _options.Capacity, Updated = now };
        if (now > bucket.Updated)
        {
            bucket.Tokens  = Math.Min(_options.Capacity, bucket.Tokens + (now - bucket.Updated).Ticks / (double)_options.RefillEvery.Ticks);
            bucket.Updated = now;
        }
        return bucket;
    }

    private int Wait(Bucket bucket) => Math.Max(1, (int)Math.Ceiling((1 - bucket.Tokens) * _options.RefillEvery.TotalSeconds));

    private void Prune(DateTime now)
    {
        // A full bucket is the same as no bucket.
        foreach (var key in _buckets.Where(pair => Current(pair.Key, now).Tokens >= _options.Capacity).Select(pair => pair.Key).ToList())
            _buckets.Remove(key);
        if (_buckets.Count < _options.MaxKeys) return;
        foreach (var key in _buckets.OrderBy(pair => pair.Value.Updated).Take(Math.Max(1, _buckets.Count / 4)).Select(pair => pair.Key).ToList())
            _buckets.Remove(key);
    }

    private sealed class Bucket
    {
        public double   Tokens;
        public DateTime Updated;
    }
}
