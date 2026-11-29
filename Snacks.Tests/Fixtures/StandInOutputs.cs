using Snacks.Models;

namespace Snacks.Tests.Fixtures;

/// <summary>
///     For placement tests whose "encoded output" is a stand-in text file: the test is about where the file
///     lands, the events, rescans or playback leases — not about output validation — so the output duration
///     check, which would rightly refuse a file with no media in it, is turned off. Output validation itself is
///     covered on real media by <c>OutputCheckPlacementTests</c> and the music placement tests.
/// </summary>
internal static class StandInOutputs
{
    /// <summary> Turns off the output duration check for a stand-in output; returns the same options. </summary>
    public static EncoderOptions WithStandInOutput(this EncoderOptions options)
    {
        options.CheckOutputDuration = false;
        return options;
    }
}
