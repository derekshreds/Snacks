using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace Snacks.MediaServer.Catalog.Providers;

/// <summary> How long a cached provider response lives. </summary>
/// <param name="Found"> Lifetime of a successful response. </param>
/// <param name="NotFound"> Lifetime of a "does not exist" (404) answer. </param>
internal sealed record ProviderCachePolicy(TimeSpan Found, TimeSpan NotFound);

/// <summary> Result of one provider fetch: the mapped value (<see langword="null"/> = not found) and its approximate size. </summary>
/// <typeparam name="T"> The mapped result type. </typeparam>
/// <param name="Value"> The value, or <see langword="null"/> when the resource does not exist. </param>
/// <param name="SizeBytes"> Approximate memory cost (the response length). </param>
internal sealed record ProviderFetch<T>(T? Value, long SizeBytes) where T : class;

/// <summary>
///     In-memory response cache with single-flight for provider lookups (a Refresh bypasses it).
///     <list type="bullet">
///         <item>Keys never contain credentials: callers include a SHA-256 fingerprint of the credential, so a changed
///         key never reads another key's answers.</item>
///         <item>Concurrent callers of one key share one fetch. The fetch runs on its own deadline, not on the first
///         caller's token, so one caller giving up does not fail the others; each caller stops waiting when its own
///         token is canceled.</item>
///         <item><b>Bypass</b> (admin Refresh) skips cached answers — it still joins a fetch already in flight, which is
///         fresh by definition — and its result replaces the cached one.</item>
///         <item>Configuration failures (rejected credentials) are remembered for a minute so a bad key is not hammered;
///         transient failures are not cached (the <see cref="ProviderRequestLimiter"/> cooldown handles them).</item>
///     </list>
/// </summary>
internal sealed class ProviderResponseCache : IDisposable
{
    private static readonly TimeSpan FetchDeadline = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ConfigurationFailureLifetime = TimeSpan.FromMinutes(1);

    private readonly MemoryCache _cache;
    private readonly ConcurrentDictionary<string, Lazy<Task<Entry>>> _inflight = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposed = new();

    private sealed record Entry(object? Value, MetadataProviderException? Failure);

    /// <summary> Creates the cache. </summary>
    /// <param name="sizeLimitBytes"> Approximate memory budget. </param>
    public ProviderResponseCache(long sizeLimitBytes)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = sizeLimitBytes });
    }

    /// <summary> Fetches calls that went to the network (tests). </summary>
    internal int Fetches;

    /// <summary>
    ///     Returns the cached value for <paramref name="key"/>, or runs <paramref name="fetch"/> (single-flighted) and
    ///     caches its result per <paramref name="policy"/>.
    /// </summary>
    /// <typeparam name="T"> Result type. </typeparam>
    /// <param name="key"> Cache key (credential fingerprint + request path + language). </param>
    /// <param name="policy"> Lifetimes. </param>
    /// <param name="bypass"> Skip cached answers (admin Refresh). </param>
    /// <param name="fetch"> Performs the request; receives the fetch's own deadline token. </param>
    /// <param name="cancellationToken"> Stops this caller waiting. </param>
    public async Task<T?> GetOrFetchAsync<T>(
        string key, ProviderCachePolicy policy, bool bypass, Func<CancellationToken, Task<ProviderFetch<T>>> fetch,
        CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!bypass && _cache.TryGetValue(key, out Entry? cached) && cached != null)
            return Unwrap<T>(cached);

        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<Entry>>(
            () => RunAsync(key, policy, async token => { var result = await fetch(token).ConfigureAwait(false); return (result.Value, result.SizeBytes); }),
            LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        // Retire this flight once it completes (value-checked, so a newer flight for the key is never removed).
        _ = task.ContinueWith(_ => _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<Entry>>>(key, lazy)),
                              CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var entry = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return Unwrap<T>(entry);
    }

    /// <summary> Drops every cached answer (credentials or language changed). </summary>
    public void Clear() => _cache.Compact(1.0);

    /// <inheritdoc/>
    public void Dispose()
    {
        _disposed.Cancel();
        _cache.Dispose();
        _disposed.Dispose();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<Entry> RunAsync(string key, ProviderCachePolicy policy, Func<CancellationToken, Task<(object? Value, long Size)>> fetch)
    {
        Interlocked.Increment(ref Fetches);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
        deadline.CancelAfter(FetchDeadline);
        Entry entry;
        try
        {
            var (value, size) = await fetch(deadline.Token).ConfigureAwait(false);
            entry = new Entry(value, null);
            Store(key, entry, value == null ? policy.NotFound : policy.Found, Math.Max(256, size));
        }
        catch (MetadataProviderException ex) when (ex.Kind == MetadataErrorKind.Configuration)
        {
            entry = new Entry(null, ex);
            Store(key, entry, ConfigurationFailureLifetime, 256);
        }
        return entry;
    }

    private void Store(string key, Entry entry, TimeSpan lifetime, long size)
    {
        if (lifetime <= TimeSpan.Zero || _disposed.IsCancellationRequested) return;
        try
        {
            _cache.Set(key, entry, new MemoryCacheEntryOptions { Size = size, AbsoluteExpirationRelativeToNow = lifetime });
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private static T? Unwrap<T>(Entry entry) where T : class
    {
        if (entry.Failure is { } failure)
            throw new MetadataProviderException(failure.Provider, failure.Kind, failure.Message, failure.StatusCode, failure.RetryAfter);
        return entry.Value as T;
    }
}
