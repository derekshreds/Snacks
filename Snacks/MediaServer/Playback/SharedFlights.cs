namespace Snacks.MediaServer.Playback;

/// <summary>
///     Single-flight work with reference-counted waiters: concurrent callers of one key share one run, and the run is
///     cancelled once every caller has stopped waiting (a client that aborts its request takes the work it started with
///     it, unless someone else still waits for it). Bounded: beyond <c>maxFlights</c> distinct keys in flight a new key is
///     refused. Used for keyframe-index builds, WebVTT conversions and music transcodes.
/// </summary>
/// <typeparam name="TKey"> Identity of a piece of work. </typeparam>
/// <typeparam name="TResult"> Its result. </typeparam>
internal sealed class SharedFlights<TKey, TResult> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, Flight> _flights;

    /// <summary> Creates the table. </summary>
    /// <param name="comparer"> Key comparer, if not the default. </param>
    public SharedFlights(IEqualityComparer<TKey>? comparer = null) => _flights = new Dictionary<TKey, Flight>(comparer);

    /// <summary> Keys in flight (running or waiting for a slot). </summary>
    public int Count
    {
        get { lock (_sync) return _flights.Count; }
    }

    /// <summary>
    ///     Joins the run of <paramref name="key"/>, or starts <paramref name="work"/> for it. The work's token is cancelled
    ///     when <paramref name="lifetime"/> is, or when the last waiter's <paramref name="waiterToken"/> is.
    /// </summary>
    /// <param name="key"> The work's identity. </param>
    /// <param name="work"> The work (runs on the thread pool). </param>
    /// <param name="waiterToken"> This caller's wait. </param>
    /// <param name="lifetime"> Cancels the work regardless of waiters (module off, shutdown). </param>
    /// <param name="maxFlights"> Most keys in flight; a new key beyond it throws <paramref name="busy"/>'s exception. </param>
    /// <param name="busy"> The exception for a full table. </param>
    public Task<TResult> RunAsync(TKey key, Func<CancellationToken, Task<TResult>> work, CancellationToken waiterToken, CancellationToken lifetime,
                                  int maxFlights = int.MaxValue, Func<Exception>? busy = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        waiterToken.ThrowIfCancellationRequested();
        Flight flight;
        lock (_sync)
        {
            if (!_flights.TryGetValue(key, out flight!) || flight.Abandoned)
            {
                if (_flights.Count >= maxFlights && !_flights.ContainsKey(key)) throw busy?.Invoke() ?? new InvalidOperationException("Too much work in flight.");
                var created = new Flight(CancellationTokenSource.CreateLinkedTokenSource(lifetime));
                _flights[key] = created;
                var token = created.Cancel.Token;
                created.Task = Task.Run(() => work(token), CancellationToken.None);
                _ = created.Task.ContinueWith(_ =>
                {
                    lock (_sync)
                    {
                        if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, created)) _flights.Remove(key);
                    }
                    created.Cancel.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                flight = created;
            }
            flight.Waiters++;
        }
        return WaitAsync(flight, waiterToken);
    }

    private async Task<TResult> WaitAsync(Flight flight, CancellationToken waiterToken)
    {
        try
        {
            return await flight.Task.WaitAsync(waiterToken).ConfigureAwait(false);
        }
        finally
        {
            var abandon = false;
            lock (_sync)
            {
                if (--flight.Waiters == 0 && !flight.Task.IsCompleted)
                {
                    flight.Abandoned = true;
                    abandon = true;
                }
            }
            // Outside the lock: cancellation callbacks (process kills) run synchronously.
            if (abandon)
            {
                try { flight.Cancel.Cancel(); }
                catch (ObjectDisposedException) { /* finished meanwhile */ }
            }
        }
    }

    private sealed class Flight(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;
        public Task<TResult> Task { get; set; } = null!;
        public int Waiters { get; set; }
        public bool Abandoned { get; set; }
    }
}
