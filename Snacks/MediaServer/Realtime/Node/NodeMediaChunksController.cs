using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Playback.Engine;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     The node's playback chunk routes, cluster-internal: the master posts a transcode
///     chunk, pulls its init and segments (each a long-poll of at most 20 s, answered streamed from the node's file), reads its
///     outcome and cancels it. Behind the node playback gate (<see cref="NodePlaybackEndpointAttribute"/>: a plain <c>404</c>
///     while it is closed, ahead of the secret check) and <see cref="ClusterAuthFilter"/> (<c>X-Snacks-Secret</c>). Chunk ids
///     and segment indexes are validated before anything touches the filesystem; no path, token or secret is ever echoed.
/// </summary>
/// <remarks>
///     Status scheme (shared with the master's <see cref="NodeChunkClient"/> through <see cref="NodeChunkErrors"/>):
///     <c>200</c> the file, streamed, with <see cref="NodeChunkHeaders"/>; <c>204</c> + <c>Retry-After: 0</c> not yet within
///     the wait; <c>400 bad_request</c>; <c>404 not_found</c> unknown chunk or a segment outside it; <c>409 failed |
///     source_changed</c>, <c>410 stopped</c>, <c>422 unavailable</c> when the chunk ended without it (body carries the
///     outcome).
/// </remarks>
[Route("api/cluster/media-chunks")]
[NodePlaybackEndpoint]
[ServiceFilter(typeof(ClusterAuthFilter))]
public sealed class NodeMediaChunksController : ControllerBase
{
    private readonly NodeChunkService _chunks;

    /// <summary> Creates the controller. </summary>
    /// <param name="chunks"> The node's chunk executor. </param>
    public NodeMediaChunksController(NodeChunkService chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        _chunks = chunks;
    }

    /// <summary> Accepts a transcode chunk (<see cref="NodeChunkWork"/> v1) → <c>202 {chunkId, existing}</c>, or a refusal. </summary>
    [HttpPost]
    [RequestSizeLimit(NodeChunkLimits.MaxBodyBytes)]
    public async Task<IActionResult> Submit()
    {
        NodeChunkWork? work;
        try
        {
            var length = Request.ContentLength;
            if (length > NodeChunkLimits.MaxBodyBytes) return Error(413, NodeChunkErrors.TooLarge, "the work is over 4 MB");
            using var body = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await Request.Body.ReadAsync(buffer, HttpContext.RequestAborted)) > 0)
            {
                if (body.Length + read > NodeChunkLimits.MaxBodyBytes) return Error(413, NodeChunkErrors.TooLarge, "the work is over 4 MB");
                body.Write(buffer, 0, read);
            }
            work = body.Length == 0 ? null : JsonSerializer.Deserialize<NodeChunkWork>(body.GetBuffer().AsSpan(0, (int)body.Length), NodeChunkWire.Json);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Error(413, NodeChunkErrors.TooLarge, "the work is over 4 MB");
        }
        catch (JsonException)
        {
            return Error(400, NodeChunkErrors.BadRequest, "the body is not a chunk work JSON document");
        }
        var admission = await _chunks.SubmitAsync(work, HttpContext.RequestAborted);
        if (admission.Refusal is { } refusal)
        {
            if (refusal.Status == 503) Response.Headers.RetryAfter = "1";
            return Error(refusal.Status, refusal.Error, refusal.Detail, refusal.Reason);
        }
        return StatusCode(StatusCodes.Status202Accepted, new NodeChunkAccepted { ChunkId = work!.ChunkId, Existing = admission.Existing });
    }

    /// <summary> The chunk's status → <c>{chunkId, state, start, end, init, segments, outcome?}</c>; <c>?wait=s</c> waits for its end. </summary>
    /// <param name="chunkId"> <c>mc_</c> + 22 base62. </param>
    /// <param name="wait"> Seconds to wait for the chunk to end (0–20, default 0). </param>
    [HttpGet("{chunkId}")]
    public async Task<IActionResult> Status(string chunkId, [FromQuery] string? wait)
    {
        if (!NodeChunkWire.IsChunkId(chunkId)) return Error(400, NodeChunkErrors.BadRequest, "chunkId must be mc_ + 22 base62 characters");
        if (!TryWait(wait, TimeSpan.Zero, out var limit)) return Error(400, NodeChunkErrors.BadRequest, "wait must be 0–20 seconds");
        var status = await _chunks.StatusAsync(chunkId, limit, HttpContext.RequestAborted);
        if (status == null) return Error(404, NodeChunkErrors.NotFound, "no such chunk");
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(status, NodeChunkWire.Json);
    }

    /// <summary> The chunk's init (long-poll ≤ 20 s). </summary>
    /// <param name="chunkId"> <c>mc_</c> + 22 base62. </param>
    /// <param name="wait"> Seconds to wait (0–20, default 20). </param>
    [HttpGet("{chunkId}/init")]
    public async Task<IActionResult> Init(string chunkId, [FromQuery] string? wait)
    {
        if (!NodeChunkWire.IsChunkId(chunkId)) return Error(400, NodeChunkErrors.BadRequest, "chunkId must be mc_ + 22 base62 characters");
        if (!TryWait(wait, NodeChunkLimits.LongPoll, out var limit)) return Error(400, NodeChunkErrors.BadRequest, "wait must be 0–20 seconds");
        return Answer(await _chunks.ReadInitAsync(chunkId, limit, HttpContext.RequestAborted));
    }

    /// <summary> Segment <paramref name="n"/> of the chunk (long-poll ≤ 20 s). </summary>
    /// <param name="chunkId"> <c>mc_</c> + 22 base62. </param>
    /// <param name="n"> Plan segment index (decimal digits only). </param>
    /// <param name="wait"> Seconds to wait (0–20, default 20). </param>
    [HttpGet("{chunkId}/segments/{n}")]
    public async Task<IActionResult> Segment(string chunkId, string n, [FromQuery] string? wait)
    {
        if (!NodeChunkWire.IsChunkId(chunkId)) return Error(400, NodeChunkErrors.BadRequest, "chunkId must be mc_ + 22 base62 characters");
        if (n is not { Length: >= 1 and <= 6 } || !n.All(char.IsAsciiDigit) || !int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index >= NodeChunkLimits.MaxPlanSegments)
            return Error(400, NodeChunkErrors.BadRequest, "n must be a segment index");
        if (!TryWait(wait, NodeChunkLimits.LongPoll, out var limit)) return Error(400, NodeChunkErrors.BadRequest, "wait must be 0–20 seconds");
        return Answer(await _chunks.ReadSegmentAsync(chunkId, index, limit, HttpContext.RequestAborted));
    }

    /// <summary> Cancels the chunk (ffmpeg killed, outputs deleted) → <c>204</c> (also for an unknown chunk). </summary>
    /// <param name="chunkId"> <c>mc_</c> + 22 base62. </param>
    [HttpDelete("{chunkId}")]
    public async Task<IActionResult> Cancel(string chunkId)
    {
        if (!NodeChunkWire.IsChunkId(chunkId)) return Error(400, NodeChunkErrors.BadRequest, "chunkId must be mc_ + 22 base62 characters");
        await _chunks.CancelAsync(chunkId);
        return NoContent();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private IActionResult Answer(NodeChunkRead read)
    {
        Response.Headers.CacheControl = "no-store";
        switch (read.Kind)
        {
            case NodeChunkReadKind.Ready:
                var file = read.File!;
                FileStream stream;
                try
                {
                    stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024,
                                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Error(404, NodeChunkErrors.NotFound, "the file is gone");
                }
                Response.Headers[NodeChunkHeaders.ContentSha256] = file.Sha256;
                if (file.InitHash != null) Response.Headers[NodeChunkHeaders.InitHash] = file.InitHash;
                if (file.Info != null) Response.Headers[NodeChunkHeaders.SegmentInfo] = NodeChunkWire.SegmentInfoHeader(file.Info);
                // Never buffered: the response copies the file straight to the socket.
                HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                return File(stream, "video/mp4", enableRangeProcessing: false);
            case NodeChunkReadKind.NotYet:
                Response.Headers.RetryAfter = "0";
                return NoContent();
            case NodeChunkReadKind.NotFound:
                return Error(404, NodeChunkErrors.NotFound, "no such chunk or segment");
            default:
                var outcome = read.Outcome!;
                var (status, error) = outcome.Kind switch
                {
                    ChunkOutcomeKind.SourceChanged => (409, NodeChunkErrors.SourceChanged),
                    ChunkOutcomeKind.Unavailable   => (422, NodeChunkErrors.Unavailable),
                    ChunkOutcomeKind.Stopped       => (410, NodeChunkErrors.Stopped),
                    _                              => (409, NodeChunkErrors.Failed),
                };
                return Error(status, error, "the chunk ended without it", outcome: NodeChunkWire.ToDto(outcome));
        }
    }

    private static bool TryWait(string? text, TimeSpan fallback, out TimeSpan wait)
    {
        wait = fallback;
        if (text == null) return true;
        if (text.Length is 0 or > 2 || !text.All(char.IsAsciiDigit)) return false;
        var seconds = int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        if (seconds > NodeChunkLimits.LongPoll.TotalSeconds) return false;
        wait = TimeSpan.FromSeconds(seconds);
        return true;
    }

    private static JsonResult Error(int status, string error, string detail, string? reason = null, NodeChunkOutcomeDto? outcome = null)
        => new(new NodeChunkErrorBody { Error = error, Detail = detail, Reason = reason, Outcome = outcome }, NodeChunkWire.Json) { StatusCode = status };
}
