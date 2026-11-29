using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Realtime;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Playback encoders for the control panel's "Encoders" page (<c>GET /api/media-server/encoders</c>): this
///     server's encoders with their forced-IDR self-tests, the tone-mapper validations of its ffmpeg build, the measured
///     encode speeds admission books with, and what every cluster node that accepts playback chunks reported. The page's
///     "Re-test" button is the existing <c>POST /api/media-server/encoders/retest</c>. Memory only (no database, nothing
///     started); answers <c>404 server_disabled</c> while the media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/encoders")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaEncodersController : ControllerBase
{
    /// <summary> Longest the route waits for the (cached) ffmpeg environment probe right after start. </summary>
    public static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(3);

    private readonly PlaybackEncoderRegistry _encoders;
    private readonly ClusterChunkPlacement? _placement;

    /// <summary> Creates the controller. </summary>
    /// <param name="encoders"> Self-tests, tone mappers and speeds. </param>
    /// <param name="placement"> Cluster chunk placement (node names and states); absent in hosts composed without the Realtime area. </param>
    public MediaEncodersController(PlaybackEncoderRegistry encoders, ClusterChunkPlacement? placement = null)
    {
        ArgumentNullException.ThrowIfNull(encoders);
        _encoders  = encoders;
        _placement = placement;
    }

    /// <summary>
    ///     <c>{probed, buildHash, h264Encoder, hevcEncoder, zscaleFilter, overlayFilter, benchmarking, encoders:[{encoder,
    ///     signatureId, device, role, testing, selfTest}], toneMappers:[ToneMapperValidation], speeds:[{signatureId, encoder,
    ///     producer, sourceClass, rungClass, pipeline, speed, samples, updatedAt}], nodes:[{nodeId, name, state, encoders,
    ///     selfTests}]}</c>. A cluster producer's speeds name the node and its encoder (<c>producer</c>); this server's name
    ///     <c>encoder</c>.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var report = await _encoders.ReportAsync(ProbeWait, HttpContext.RequestAborted);
        var cluster = _placement?.Describe().Nodes ?? [];
        var names = cluster.ToDictionary(n => n.NodeId, n => n.Name, StringComparer.Ordinal);
        // A node's speeds are keyed by its producer id (node + signature): name them by node and encoder.
        var producers = report.Nodes.ToDictionary(n => ClusterPlaybackProtocol.ProducerId(n.NodeId, n.Result.SignatureId),
                                                  n => $"{names.GetValueOrDefault(n.NodeId, n.NodeId)} · {n.Result.Encoder}", StringComparer.Ordinal);
        var nodeIds = cluster.Select(n => n.NodeId).Concat(report.Nodes.Select(n => n.NodeId)).Distinct(StringComparer.Ordinal);
        return Ok(new
        {
            report.Probed, report.BuildHash, report.H264Encoder, report.HevcEncoder, report.ZscaleFilter, report.OverlayFilter, report.Benchmarking,
            report.Encoders,
            report.ToneMappers,
            speeds = report.Speeds.Select(s => new
            {
                s.SignatureId, s.Encoder, producer = s.Encoder == null ? producers.GetValueOrDefault(s.SignatureId) : null,
                s.SourceClass, s.RungClass, s.Pipeline, s.Speed, s.Samples, s.UpdatedAt,
            }),
            nodes = nodeIds.Select(id =>
            {
                var view = cluster.FirstOrDefault(n => n.NodeId == id);
                return new
                {
                    nodeId    = id,
                    name      = view?.Name ?? id,
                    state     = view?.State ?? "unknown",
                    encoders  = view?.Encoders ?? [],
                    selfTests = report.Nodes.Where(n => n.NodeId == id).Select(n => n.Result).ToList(),
                };
            }).OrderBy(n => n.name, StringComparer.OrdinalIgnoreCase),
        });
    }
}
