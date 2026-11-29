using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Encoders;

/******************************************************************
 *  Report records (admin "Encoders" page)
 ******************************************************************/

/// <summary> What this host's playback encoders, tone mappers and measured speeds look like now (admin "Encoders" page). </summary>
/// <param name="Probed"> Whether the ffmpeg environment is known yet (false right after start: everything else is empty). </param>
/// <param name="BuildHash"> The ffmpeg build the results belong to (results of another build are tested again). </param>
/// <param name="H264Encoder"> The H.264 encoder rungs use now (null = none; libx264 while a GPU vendor's is not offered). </param>
/// <param name="HevcEncoder"> The hardware HEVC encoder rungs use now (null = none). </param>
/// <param name="ZscaleFilter"> Whether ffmpeg has <c>zscale</c> (the CPU tone mapper's filter). </param>
/// <param name="OverlayFilter"> Whether ffmpeg has <c>overlay</c> (image-subtitle burn-in). </param>
/// <param name="Benchmarking"> Whether the startup micro-benchmark (or a re-test) runs now. </param>
/// <param name="Encoders"> This host's encoders with their self-tests. </param>
/// <param name="ToneMappers"> Every tone-mapper validation of this build. </param>
/// <param name="Speeds"> Measured speeds of this host's encoders and of cluster producers. </param>
/// <param name="Nodes"> Self-tests cluster nodes reported, per node and encoder signature. </param>
public sealed record PlaybackEncoderReport(bool Probed, string? BuildHash, string? H264Encoder, string? HevcEncoder, bool ZscaleFilter, bool OverlayFilter,
                                           bool Benchmarking, IReadOnlyList<PlaybackEncoderEntry> Encoders, IReadOnlyList<ToneMapperValidation> ToneMappers,
                                           IReadOnlyList<PlaybackSpeedEntry> Speeds, IReadOnlyList<PlaybackNodeSelfTest> Nodes);

/// <summary> One encoder of this host. </summary>
/// <param name="Encoder"> Encoder name. </param>
/// <param name="SignatureId"> <see cref="EncoderSignature.Id"/> on this build. </param>
/// <param name="Device"> <see cref="PlaybackEncoderRegistry.DeviceOf"/>. </param>
/// <param name="Role"> <c>h264</c> (the rungs' encoder), <c>hevc</c> (1080-class HEVC rungs) or <c>fallback</c> (libx264). </param>
/// <param name="Testing"> Whether its self-test runs now. </param>
/// <param name="SelfTest"> Its cached self-test; null while untested (assumed reliable until then). </param>
/// <param name="Offered">
///     Whether rungs may use it now — a GPU vendor's encoder only once its self-test passed
///     (<see cref="PlaybackEncoderRegistry.Offers"/>).
/// </param>
/// <param name="HdrSelfTest">
///     An HEVC encoder's HDR self-test (Main10 PQ; HDR rungs need it passed); null while untested or for H.264.
/// </param>
public sealed record PlaybackEncoderEntry(string Encoder, string SignatureId, string Device, string Role, bool Testing, EncoderSelfTest? SelfTest, bool Offered = true,
                                          EncoderSelfTest? HdrSelfTest = null);

/// <summary> One measured speed. </summary>
/// <param name="SignatureId"> This host's encoder signature, or a cluster producer's id. </param>
/// <param name="Encoder"> The encoder when <paramref name="SignatureId"/> is one of this host's; null for a producer id. </param>
/// <param name="SourceClass"> <see cref="PlaybackEncoderRegistry.SourceClassOf"/> (<c>synthetic</c> for benchmark seeds). </param>
/// <param name="RungClass"> <see cref="PlaybackEncoderRegistry.RungClassOf"/>. </param>
/// <param name="Pipeline"> <see cref="PlaybackEncoderRegistry.PipelineOf"/>. </param>
/// <param name="Speed"> × realtime, the device alone (EWMA). </param>
/// <param name="Samples"> Chunks averaged. </param>
/// <param name="UpdatedAt"> Last update (UTC). </param>
public sealed record PlaybackSpeedEntry(string SignatureId, string? Encoder, string SourceClass, string RungClass, string Pipeline, double Speed, int Samples,
                                        DateTime UpdatedAt);

/// <summary> A self-test a cluster node reported. </summary>
/// <param name="NodeId"> The node's cluster id. </param>
/// <param name="Result"> Its result (the node's signature id). </param>
public sealed record PlaybackNodeSelfTest(string NodeId, EncoderSelfTest Result);

/// <summary> The admin report (<see cref="ReportAsync"/>). </summary>
public sealed partial class PlaybackEncoderRegistry
{
    /// <summary>
    ///     The admin "Encoders" page's view — this host's encoders and their self-tests, tone-mapper validations,
    ///     measured speeds and what cluster nodes reported. Reads memory only; when the ffmpeg environment is not known yet it
    ///     waits for the (cached, single-flight) probe at most <paramref name="wait"/> and then answers <c>Probed: false</c>, so
    ///     the route never hangs. Starts nothing: tests run when an encoder is first used, at media server start and on
    ///     <see cref="Retest"/>.
    /// </summary>
    /// <param name="wait"> Longest wait for the environment probe. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<PlaybackEncoderReport> ReportAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var env = _env;
        if (env == null)
        {
            try
            {
                env = _env ??= await _environment(cancellationToken).WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                env = null;
            }
        }
        if (env == null) return new PlaybackEncoderReport(false, null, null, null, false, false, Benchmarking, [], [], [], []);
        EnsureLoaded();

        var caps = env.Capabilities;
        var chosen = new List<(string Encoder, string Role)>();
        if (caps.H264Encoder is { } h264) chosen.Add((h264, "h264"));
        if (caps.HevcEncoder is { } hevc) chosen.Add((hevc, "hevc"));
        if (chosen.All(c => c.Encoder != PlaybackEncoders.Libx264)) chosen.Add((PlaybackEncoders.Libx264, "fallback"));
        var encoders = chosen.Select(c =>
        {
            var signature = env.SignatureOf(c.Encoder).Id;
            return new PlaybackEncoderEntry(c.Encoder, signature, DeviceOf(c.Encoder), c.Role, _running.ContainsKey(signature), Result(c.Encoder), Offers(c.Encoder),
                                            PlaybackEncoders.IsHevc(c.Encoder) ? HdrResult(c.Encoder) : null);
        }).ToList();
        // The summary names what rungs use now (libx264 while a GPU vendor's encoder is not offered).
        caps = Offered(caps, env.FallbackH264, startTests: false);
        var bySignature = encoders.ToDictionary(e => e.SignatureId, e => e.Encoder, StringComparer.Ordinal);

        List<PlaybackSpeedEntry> speeds;
        List<PlaybackNodeSelfTest> nodes;
        lock (_gate)
        {
            speeds = _speeds.Select(e => (Parts: e.Key.Split('|'), Entry: e.Value)).Where(e => e.Parts.Length == 4)
                            .Select(e => new PlaybackSpeedEntry(e.Parts[0], bySignature.GetValueOrDefault(e.Parts[0]), e.Parts[1], e.Parts[2], e.Parts[3],
                                                                Math.Round(e.Entry.Speed, 3), e.Entry.Samples, e.Entry.UpdatedAt))
                            .OrderBy(s => s.Encoder == null ? 1 : 0).ThenBy(s => s.Encoder ?? s.SignatureId, StringComparer.Ordinal)
                            .ThenBy(s => s.RungClass, StringComparer.Ordinal).ThenBy(s => s.Pipeline, StringComparer.Ordinal)
                            .ThenBy(s => s.SourceClass, StringComparer.Ordinal).ToList();
            nodes = _nodeTests.Select(e => new PlaybackNodeSelfTest(e.Key[..e.Key.IndexOf('\n', StringComparison.Ordinal)], e.Value))
                              .OrderBy(n => n.NodeId, StringComparer.Ordinal).ThenBy(n => n.Result.Encoder, StringComparer.Ordinal).ToList();
        }
        var mappers = ToneMapperResults.OrderBy(t => t.Mapper, StringComparer.Ordinal).ThenBy(t => t.Consumer, StringComparer.Ordinal).ToList();
        return new PlaybackEncoderReport(true, env.BuildHash, caps.H264Encoder, caps.HevcEncoder, env.Filters.Contains("zscale"), caps.Overlay,
                                         Benchmarking, encoders, mappers, speeds, nodes);
    }
}
