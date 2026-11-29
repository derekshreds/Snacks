using System.Net;
using System.Text;
using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Response bodies that stall or break after the headers: responses are read with
///     <c>ResponseHeadersRead</c>, so <c>HttpClient.Timeout</c> ends at the headers. A body that stalls must end on the
///     download's own deadline, and a body cut mid-way (an <see cref="HttpIOException"/>) must be a transient failure —
///     never a hang, never a failed match. No network: the bodies are fake streams. Names are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ProviderBodyFailureTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    private static byte[] Jpeg() => TestImages.Solid(64, 96, SKColors.SteelBlue);

    /******************************************************************
     *  TMDB
     ******************************************************************/

    [Fact]
    public async Task A_TMDB_image_body_that_stalls_after_the_headers_ends_on_the_download_deadline_and_frees_its_transfer_permit()
    {
        using var tmdb = new TmdbHarness(request => request.RequestUri!.AbsolutePath.EndsWith("/ok.jpg", StringComparison.Ordinal)
            ? Responses.Image(Jpeg(), "image/jpeg")
            : FaultyBody.Response(Jpeg(), "image/jpeg", BodyFault.Stall));
        tmdb.Provider.ImageDownloadTimeout = TimeSpan.FromMilliseconds(300);

        // More stalled downloads than the bucket has transfer permits (3): each must end and give its permit back.
        for (var i = 0; i < TmdbMetadataProvider.ImageConcurrency + 1; i++)
        {
            var failure = await FluentActions.Awaiting(() => tmdb.Provider.FetchImageAsync(TmdbImages.Ref($"/stall-{i}.jpg", MetadataImageKind.Poster)!, default)
                                                                 .WaitAsync(Bound))
                                             .Should().ThrowAsync<MetadataProviderException>();
            failure.Which.Kind.Should().Be(MetadataErrorKind.Transient, "a stalled download is retried later, never held for ever");
        }

        var image = await tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/ok.jpg", MetadataImageKind.Poster)!, default).WaitAsync(Bound);
        image!.Bytes.Should().Equal(Jpeg(), "the stalled downloads released every transfer permit");
    }

    [Fact]
    public async Task A_TMDB_image_or_details_body_cut_mid_way_is_a_transient_failure()
    {
        using var tmdb = new TmdbHarness(request => request.RequestUri!.Host == "image.tmdb.org"
            ? FaultyBody.Response(Jpeg(), "image/jpeg", BodyFault.Reset)
            : FaultyBody.Response(Encoding.UTF8.GetBytes(CatalogFixtures.Tmdb("movie-9001.json")), "application/json", BodyFault.Reset));

        var image = await FluentActions.Awaiting(() => tmdb.Provider.FetchImageAsync(TmdbImages.Ref("/cut.jpg", MetadataImageKind.Backdrop)!, default)
                                                           .WaitAsync(Bound))
                                       .Should().ThrowAsync<MetadataProviderException>();
        image.Which.Kind.Should().Be(MetadataErrorKind.Transient);
        image.Which.Message.Should().NotContain(TmdbHarness.V3Key);

        var details = await FluentActions.Awaiting(() => tmdb.Provider.GetMovieAsync(9001, MetadataRequestOptions.Default, default).WaitAsync(Bound))
                                         .Should().ThrowAsync<MetadataProviderException>();
        details.Which.Kind.Should().Be(MetadataErrorKind.Transient, "a connection reset mid-body is the network's fault, not the title's");
        details.Which.Message.Should().NotContain(TmdbHarness.V3Key);
    }

    /******************************************************************
     *  Sonarr / Radarr
     ******************************************************************/

    private static (ArrIdentityCatalog Catalog, RecordingHandler Handler) Radarr(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new RecordingHandler(respond);
        var integrations = new FakeIntegrations
        {
            Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://radarr.test:7878", ApiKey = "radarr-synthetic-key" },
        };
        return (new ArrIdentityCatalog(integrations, new HandlerFactory(handler), new ProviderRequestLimiter(), TimeProvider.System), handler);
    }

    private const string Movies = """
        [{"id":4,"title":"The Long Field","year":2020,"path":"/movies/The Long Field (2020)","tmdbId":1234,
          "movieFile":{"id":44,"relativePath":"The Long Field (2020).mkv"}}]
        """;

    [Fact]
    public async Task A_Radarr_list_that_stalls_mid_body_ends_on_the_request_deadline_and_backs_off()
    {
        var (catalog, handler) = Radarr(_ => FaultyBody.Response(Encoding.UTF8.GetBytes(Movies), "application/json", BodyFault.Stall));
        catalog.RequestTimeout = TimeSpan.FromMilliseconds(300);

        await catalog.RefreshDueAsync(force: true, default).WaitAsync(Bound);

        var status = catalog.GetStatus(ArrSource.Radarr);
        status.LastError.Should().Contain("took too long").And.NotContain("radarr-synthetic-key");
        status.NextAttemptAt.Should().NotBeNull("a failed refresh backs off instead of pulling the list again every minute");
        var requests = handler.Count;
        await catalog.RefreshDueAsync(force: true, default).WaitAsync(Bound);
        handler.Count.Should().Be(requests, "the backoff holds");
    }

    [Fact]
    public async Task A_Radarr_list_cut_mid_body_is_a_transient_failure_that_backs_off()
    {
        var (catalog, handler) = Radarr(_ => FaultyBody.Response(Encoding.UTF8.GetBytes(Movies), "application/json", BodyFault.Reset));

        await catalog.RefreshDueAsync(force: true, default).WaitAsync(Bound);

        var status = catalog.GetStatus(ArrSource.Radarr);
        status.LastError.Should().Contain("interrupted");
        status.NextAttemptAt.Should().NotBeNull();
        var requests = handler.Count;
        await catalog.RefreshDueAsync(force: true, default).WaitAsync(Bound);
        handler.Count.Should().Be(requests, "no full re-pull on every tick while the proxy keeps cutting the list");
    }
}
