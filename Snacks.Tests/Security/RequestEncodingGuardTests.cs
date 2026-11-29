using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Security;

/// <summary>
///     The pre-routing Content-Encoding guard: encoded request bodies are refused with 415 before any
///     middleware could decode them. Player API paths (<c>/api/media/v1</c>) get the player error
///     envelope; every other path keeps the transcoder's bare 415; plain or <c>identity</c> bodies pass.
/// </summary>
public sealed class RequestEncodingGuardTests
{
    [Theory]
    [InlineData("/api/settings")]
    [InlineData("/api/media-server/settings")]
    [InlineData("/")]
    public async Task Encoded_bodies_outside_the_player_api_get_a_bare_415(string path)
    {
        var (ctx, nextCalled) = await Run(path, "br");

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        ctx.Response.Body.Length.Should().Be(0);
    }

    [Theory]
    [InlineData("/api/media/v1/server")]
    [InlineData("/API/Media/V1/items/7")]
    public async Task Encoded_bodies_under_the_player_api_get_the_envelope(string path)
    {
        var (ctx, nextCalled) = await Run(path, "gzip");

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        ctx.Response.ContentType.Should().StartWith("application/json");
        ctx.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.GetProperty("error").GetString().Should().Be(PlayerApiErrorResponse.UnsupportedMediaTypeCode);
        doc.RootElement.GetProperty("message").GetString().Should().Be(RequestEncodingGuard.EncodedBodyMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("identity")]
    [InlineData("IDENTITY")]
    public async Task Plain_bodies_pass_through(string? encoding)
    {
        var (ctx, nextCalled) = await Run("/api/media/v1/server", encoding);

        nextCalled.Should().BeTrue();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public void A_media_v1_lookalike_prefix_is_not_the_player_api()
    {
        PlayerApiErrorResponse.IsPlayerApiPath("/api/media/v10/server").Should().BeFalse();
        PlayerApiErrorResponse.IsPlayerApiPath("/api/media/v1").Should().BeTrue();
    }

    private static async Task<(DefaultHttpContext Context, bool NextCalled)> Run(string path, string? encoding)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path   = path;
        if (encoding != null) ctx.Request.Headers.ContentEncoding = encoding;
        ctx.Response.Body = new MemoryStream();

        var nextCalled = false;
        await RequestEncodingGuard.InvokeAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        return (ctx, nextCalled);
    }
}
