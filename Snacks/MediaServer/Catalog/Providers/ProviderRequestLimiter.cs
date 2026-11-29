using System.Net;
using System.Net.Http.Headers;

namespace Snacks.MediaServer.Catalog.Providers;

/// <summary>
///     Per-provider request pacing, bounded queues, transfer concurrency and shared upstream cooldowns, for every
///     outbound metadata request (TMDB API and images, Sonarr/Radarr). One singleton is shared by all callers, so
///     the matcher's throughput is bounded here rather than by a fixed batch rate.
///     <list type="bullet">
///         <item><b>Pacing:</b> at most <c>requestsPerSecond</c> request starts per provider key, shared by all callers.</item>
///         <item><b>Concurrency:</b> at most <c>maxConcurrent</c> requests in flight, including the response-body
///         download — the permit is released when the returned response is disposed.</item>
///         <item><b>Cooldown:</b> a 429/503 (with or without <c>Retry-After</c>) or a network error starts a shared
///         cooldown. Short ones (≤ 2 s) are waited out and retried (3 attempts in total); a longer one is returned to
///         the caller as the response, and later calls fail fast with <see cref="ProviderRateLimitException"/> until
///         it ends instead of tying up a request.</item>
///         <item><b>Bounded queue:</b> more than 64 waiting callers per provider fail fast.</item>
///     </list>
/// </summary>
/// <param name="clock"> Time source (tests); <see langword="null"/> = system clock. </param>
public sealed class ProviderRequestLimiter(TimeProvider? clock = null)
{
    private sealed class ProviderState(int concurrency)
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Transfers = new(concurrency, concurrency);
        public DateTimeOffset NextRequest;
        public DateTimeOffset Cooldown;
        public int Pending;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _providersGate = new();
    private readonly Dictionary<string, ProviderState> _providers = new(StringComparer.Ordinal);
    private const int MaximumPending = 64;
    private const int MaximumProviders = 128;
    private static readonly TimeSpan MaximumInlineWait = TimeSpan.FromSeconds(2);

    /******************************************************************
     *  Public API
     ******************************************************************/

    /// <summary>
    ///     Sends a request through the provider's pacing, concurrency and cooldown. The factory must return a new
    ///     request for each attempt. Dispose the returned response to release its transfer permit: the limit
    ///     includes response-body downloads, not just headers. A long Retry-After is remembered and returned to the
    ///     caller (as the 429/503 response) instead of tying up its request.
    /// </summary>
    /// <param name="client"> The HTTP client. </param>
    /// <param name="requestFactory"> Creates a fresh request per attempt. </param>
    /// <param name="providerKey"> Pacing bucket (<c>tmdb-api</c>, <c>tmdb-images</c>, <c>arr:…</c>); never a client-controlled URL. </param>
    /// <param name="requestsPerSecond"> Request starts per second (1–20). </param>
    /// <param name="maxConcurrent"> Requests in flight (1–8); fixed by the first caller of a key. </param>
    /// <param name="cancellationToken"> Cancels waiting and the request. </param>
    /// <exception cref="ProviderRateLimitException"> The provider is cooling down or its queue is full. </exception>
    public Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> requestFactory,
        string providerKey, int requestsPerSecond, int maxConcurrent, CancellationToken cancellationToken = default)
    {
        if (requestsPerSecond is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(requestsPerSecond));
        return SendAsync(client, requestFactory, providerKey, TimeSpan.FromSeconds(1d / requestsPerSecond), maxConcurrent, cancellationToken);
    }

    /// <summary>
    ///     <see cref="SendAsync(HttpClient, Func{HttpRequestMessage}, string, int, int, CancellationToken)"/> paced by the
    ///     time between request starts instead: for providers whose limit is under one request per second or needs a margin
    ///     (MusicBrainz asks for at most one per second on average, so its bucket waits 1.1 s).
    /// </summary>
    /// <param name="client"> The HTTP client. </param>
    /// <param name="requestFactory"> Creates a fresh request per attempt. </param>
    /// <param name="providerKey"> Pacing bucket; never a client-controlled URL. </param>
    /// <param name="minimumInterval"> Least time between two request starts (50 ms – 10 s). </param>
    /// <param name="maxConcurrent"> Requests in flight (1–8); fixed by the first caller of a key. </param>
    /// <param name="cancellationToken"> Cancels waiting and the request. </param>
    /// <exception cref="ProviderRateLimitException"> The provider is cooling down or its queue is full. </exception>
    public async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> requestFactory,
        string providerKey, TimeSpan minimumInterval, int maxConcurrent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(requestFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        if (minimumInterval < TimeSpan.FromMilliseconds(50) || minimumInterval > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(minimumInterval));
        if (maxConcurrent is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));

        var state = StateFor(providerKey, maxConcurrent);
        lock (state.Sync)
        {
            var remaining = state.Cooldown - _clock.GetUtcNow();
            if (remaining > MaximumInlineWait) throw new ProviderRateLimitException(Seconds(remaining));
            if (state.Pending >= MaximumPending) throw new ProviderRateLimitException(5);
            state.Pending++;
        }

        bool acquired = false, handedOff = false;
        try
        {
            await state.Transfers.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            for (var attempt = 0; ; attempt++)
            {
                await WaitForTurnAsync(state, minimumInterval, cancellationToken).ConfigureAwait(false);
                using var request = requestFactory();
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < 2)
                {
                    SetCooldown(state, Backoff(attempt));
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    var delay = RetryDelay(response.Headers.RetryAfter, _clock.GetUtcNow(), Backoff(attempt));
                    SetCooldown(state, delay);
                    if (attempt < 2 && delay <= MaximumInlineWait)
                    {
                        response.Dispose();
                        continue;
                    }
                }

                response.Content = new TransferContent(response.Content, () =>
                {
                    state.Transfers.Release();
                    lock (state.Sync) state.Pending--;
                });
                handedOff = true;
                return response;
            }
        }
        finally
        {
            if (!handedOff)
            {
                if (acquired) state.Transfers.Release();
                lock (state.Sync) state.Pending--;
            }
        }
    }

    /// <summary>
    ///     Time left in <paramref name="providerKey"/>'s shared cooldown (zero when none). Workers use it to pause a
    ///     batch instead of failing every remaining item.
    /// </summary>
    /// <param name="providerKey"> The pacing bucket. </param>
    public TimeSpan CooldownRemaining(string providerKey)
    {
        ProviderState? state;
        lock (_providersGate) _providers.TryGetValue(providerKey, out state);
        if (state == null) return TimeSpan.Zero;
        lock (state.Sync)
        {
            var remaining = state.Cooldown - _clock.GetUtcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>
    ///     The delay a 429/503 asks for: <c>Retry-After</c> as a delta or an HTTP date (never shortened), else
    ///     <paramref name="fallback"/>.
    /// </summary>
    /// <param name="header"> The response's Retry-After header. </param>
    /// <param name="now"> Current time. </param>
    /// <param name="fallback"> Delay when the header is absent or in the past. </param>
    public static TimeSpan RetryDelay(RetryConditionHeaderValue? header, DateTimeOffset now, TimeSpan fallback)
    {
        if (header?.Delta is { } delta && delta > TimeSpan.Zero) return delta;
        if (header?.Date is { } date && date > now) return date - now;
        return fallback;
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private ProviderState StateFor(string providerKey, int maxConcurrent)
    {
        lock (_providersGate)
        {
            if (_providers.TryGetValue(providerKey, out var state)) return state;
            // Keys come from configured providers, never arbitrary client resource URLs.
            if (_providers.Count >= MaximumProviders) throw new ProviderRateLimitException(60);
            state = new ProviderState(maxConcurrent);
            _providers.Add(providerKey, state);
            return state;
        }
    }

    private async Task WaitForTurnAsync(ProviderState state, TimeSpan interval, CancellationToken token)
    {
        while (true)
        {
            TimeSpan wait;
            lock (state.Sync)
            {
                var now = _clock.GetUtcNow();
                var cooldown = state.Cooldown - now;
                if (cooldown > MaximumInlineWait) throw new ProviderRateLimitException(Seconds(cooldown));
                var ready = state.NextRequest > state.Cooldown ? state.NextRequest : state.Cooldown;
                wait = ready - now;
                if (wait <= TimeSpan.Zero)
                {
                    state.NextRequest = now + interval;
                    return;
                }
            }
            // Recheck the shared cooldown after waking: another in-flight response may have extended it.
            await Task.Delay(wait, _clock, token).ConfigureAwait(false);
        }
    }

    private void SetCooldown(ProviderState state, TimeSpan delay)
    {
        lock (state.Sync)
        {
            var now = _clock.GetUtcNow();
            var until = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
            if (until > state.Cooldown) state.Cooldown = until;
        }
    }

    private static TimeSpan Backoff(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(2000, 350 * Math.Pow(2, attempt)) + Random.Shared.Next(50, 151));

    private static int Seconds(TimeSpan span) => (int)Math.Clamp(Math.Ceiling(span.TotalSeconds), 1, int.MaxValue);

    /// <summary> Wraps a response body so disposing it releases the transfer permit exactly once. </summary>
    private sealed class TransferContent : HttpContent
    {
        private readonly HttpContent _inner;
        private Action? _release;

        public TransferContent(HttpContent inner, Action release)
        {
            _inner   = inner;
            _release = release;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(stream);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) => _inner.CopyToAsync(stream, token);
        protected override Task<Stream> CreateContentReadStreamAsync() => _inner.ReadAsStreamAsync();
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => _inner.ReadAsStreamAsync(token);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _inner.Dispose(); }
                finally { Interlocked.Exchange(ref _release, null)?.Invoke(); }
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary> The provider is cooling down (429/503/network errors) or its request queue is full. </summary>
/// <param name="retryAfterSeconds"> Seconds until a new request may be sent. </param>
public sealed class ProviderRateLimitException(int retryAfterSeconds)
    : Exception("The metadata provider is cooling down. Try again after the suggested delay.")
{
    /// <summary> Seconds until a new request may be sent. </summary>
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}
