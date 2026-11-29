using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Snacks.MediaServer.Catalog.Providers;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary> Pacing, transfer permits, Retry-After cooldowns and bounded queues (ported from the prototype). </summary>
public sealed class ProviderRequestLimiterTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpRequestMessage Request() => new(HttpMethod.Get, "https://provider.invalid/item");

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("image bytes") };

    [Fact]
    public async Task Transfer_permit_is_held_until_response_disposal_and_cancelled_waiter_does_not_leak_it()
    {
        using var handler = new Handler(_ => Ok());
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();
        var first = await limiter.SendAsync(client, Request, "images", 20, 1);
        using var cancel = new CancellationTokenSource();
        var second = limiter.SendAsync(client, Request, "images", 20, 1, cancel.Token);

        second.IsCompleted.Should().BeFalse();
        handler.Calls.Should().Be(1);
        cancel.Cancel();
        await FluentActions.Awaiting(() => second).Should().ThrowAsync<OperationCanceledException>();
        first.Dispose();
        first.Dispose();

        using var third = await limiter.SendAsync(client, Request, "images", 20, 1);
        handler.Calls.Should().Be(2);
        (await third.Content.ReadAsStringAsync()).Should().Be("image bytes");
    }

    [Fact]
    public async Task Concurrent_callers_share_the_same_request_pacing()
    {
        var starts = new ConcurrentQueue<long>();
        var watch = Stopwatch.StartNew();
        using var handler = new Handler(_ => { starts.Enqueue(watch.ElapsedMilliseconds); return Ok(); });
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var result = await limiter.SendAsync(client, Request, "metadata", 10, 4);
        }));

        var times = starts.ToArray();
        times.Should().HaveCount(4);
        (times[^1] - times[0]).Should().BeGreaterThanOrEqualTo(270, "four requests at 10/s need about 300 ms");
    }

    [Fact]
    public async Task Long_retry_after_is_shared_and_does_not_send_more_requests()
    {
        using var handler = new Handler(_ =>
        {
            var result = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return result;
        });
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();

        using var first = await limiter.SendAsync(client, Request, "metadata", 20, 2);
        first.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        var failure = await FluentActions.Awaiting(() => limiter.SendAsync(client, Request, "metadata", 20, 2))
                                         .Should().ThrowAsync<ProviderRateLimitException>();
        failure.Which.RetryAfterSeconds.Should().BeInRange(110, 120);
        handler.Calls.Should().Be(1);
        limiter.CooldownRemaining("metadata").Should().BeGreaterThan(TimeSpan.FromSeconds(100));
        limiter.CooldownRemaining("other").Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task Retry_creates_a_fresh_request_and_stops_after_three_attempts()
    {
        var messages = new HashSet<HttpRequestMessage>();
        using var handler = new Handler(request =>
        {
            messages.Add(request).Should().BeTrue("every attempt must use a new request");
            var result = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(20));
            return result;
        });
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();

        using var response = await limiter.SendAsync(client, Request, "metadata", 20, 2);

        handler.Calls.Should().Be(3);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Pending_queue_is_bounded_and_cancellation_clears_waiters()
    {
        using var handler = new Handler(_ => Ok());
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();
        using var first = await limiter.SendAsync(client, Request, "images", 20, 1);
        using var cancel = new CancellationTokenSource();
        var pending = Enumerable.Range(0, 63).Select(_ => limiter.SendAsync(client, Request, "images", 20, 1, cancel.Token)).ToArray();

        await FluentActions.Awaiting(() => limiter.SendAsync(client, Request, "images", 20, 1)).Should().ThrowAsync<ProviderRateLimitException>();
        handler.Calls.Should().Be(1);
        cancel.Cancel();
        foreach (var task in pending)
            await FluentActions.Awaiting(() => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Retry_after_supports_delta_and_http_date_without_shortening_provider_delay()
    {
        var now = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
        var fallback = TimeSpan.FromSeconds(1);

        ProviderRequestLimiter.RetryDelay(new RetryConditionHeaderValue(TimeSpan.FromHours(3)), now, fallback).Should().Be(TimeSpan.FromHours(3));
        ProviderRequestLimiter.RetryDelay(new RetryConditionHeaderValue(now.AddMinutes(20)), now, fallback).Should().Be(TimeSpan.FromMinutes(20));
        ProviderRequestLimiter.RetryDelay(new RetryConditionHeaderValue(now.AddMinutes(-1)), now, fallback).Should().Be(fallback);
        ProviderRequestLimiter.RetryDelay(null, now, fallback).Should().Be(fallback);
    }

    [Fact]
    public async Task A_network_error_is_retried_with_a_fresh_request()
    {
        var calls = 0;
        using var handler = new Handler(_ => Interlocked.Increment(ref calls) == 1 ? throw new HttpRequestException("reset") : Ok());
        using var client = new HttpClient(handler);
        var limiter = new ProviderRequestLimiter();

        using var response = await limiter.SendAsync(client, Request, "metadata", 20, 2);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        calls.Should().Be(2);
    }
}
