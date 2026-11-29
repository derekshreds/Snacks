using FluentAssertions;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Video;

/// <summary>
///     <see cref="FfmpegCapabilityService.GetFiltersAsync"/>'s parser: the optional media server capability-detects
///     <c>zscale</c>/<c>tonemap</c> (the Homebrew build lacks libzimg) from <c>ffmpeg -filters</c>. The transcoder never
///     calls it, so its behaviour is unchanged.
/// </summary>
public sealed class FfmpegFilterInventoryTests
{
    [Fact]
    public void Filter_rows_of_ffmpeg_8_and_older_three_flag_builds_are_parsed()
    {
        const string listing = """
            Filters:
              T.. = Timeline support
              .S. = Slice threading
              A = Audio input/output
              V = Video input/output
              N = Dynamic number and/or type of input/output
              | = Source or sink filter
             ... abench            A->A       Benchmark part of a filtergraph.
             TS overlay           VV->V      Overlay a video source on top of the input.
             .. scale_vt          V->V       Scale Videotoolbox frames
             .S tonemap           V->V       Conversion to/from different dynamic ranges.
             .S zscale            V->V       Apply resizing, colorspace and bit depth conversion.
             TSC colorspace       V->V       Convert between colorspaces.
             ... amix              N->A       Audio mixing.
             ... testsrc2          |->V       Generate another test pattern.
            """;

        var filters = FfmpegCapabilityService.ParseFilterList(listing);

        filters.Should().BeEquivalentTo(["abench", "overlay", "scale_vt", "tonemap", "zscale", "colorspace", "amix", "testsrc2"]);
        FfmpegCapabilityService.ParseFilterList("").Should().BeEmpty();
        FfmpegCapabilityService.ParseFilterList("ffmpeg: command not found").Should().BeEmpty();
    }
}
