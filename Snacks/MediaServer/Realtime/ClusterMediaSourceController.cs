using System.Buffers;
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime;

/// <summary>
///     <c>GET|HEAD /api/cluster/media-source/{token}</c>: the bytes of one library file version for a
///     cluster node's ffmpeg, authorized by a media-source capability token (<see cref="ClusterMediaSourceTokens"/>) instead
///     of the cluster secret. One byte range per request (<c>bytes=a-b</c>, <c>bytes=a-</c>, <c>bytes=-n</c>; anything else,
///     a multi-range included, is <c>416</c>), opened read-only with <c>FileShare.ReadWrite | Delete</c> so a reader never
///     blocks the transcoder, the file's playback lease held while the response reads it, its size and mtime re-checked on
///     every request through the open handle (<c>409 source_changed</c>, which revokes the file's tokens; they keep answering
///     <c>409</c> until they expire). Every other token failure — unknown, expired, a request from another address than the
///     node's — is the same <c>404</c>; no path or token is ever echoed or logged
///     (tokens appear as <c>tok_…{last 4}</c>), and no exception leaves the action.
/// </summary>
[Route("api/cluster/media-source")]
[ClusterMediaSourceEndpoint]
public sealed class ClusterMediaSourceController : ControllerBase
{
    private const int CopyBuffer = 128 * 1024;

    private readonly ClusterMediaSourceTokens _tokens;
    private readonly IPlaybackLeaseRegistry _leases;
    private readonly ILogger<ClusterMediaSourceController>? _logger;

    /// <summary> Creates the controller. </summary>
    /// <param name="tokens"> The token table. </param>
    /// <param name="leases"> Playback leases (the transcoder defers replacing a leased file). </param>
    /// <param name="logger"> Logger. </param>
    public ClusterMediaSourceController(ClusterMediaSourceTokens tokens, IPlaybackLeaseRegistry leases, ILogger<ClusterMediaSourceController>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(leases);
        _tokens = tokens;
        _leases = leases;
        _logger = logger;
    }

    /// <summary> The token's file version (one range, or all of it). </summary>
    /// <param name="token"> A media-source token (43 base64url characters). </param>
    [HttpGet("{token}")]
    [HttpHead("{token}")]
    public async Task<IActionResult> Source(string token)
    {
        try
        {
            return await ServeAsync(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never let an exception reach the host's handler (it would log the request path, i.e. the token).
            _logger?.LogWarning("Cluster playback: the media source failed for {Token}: {Error}", MediaSourceTokenText.Short(token), ex.GetType().Name);
            if (Response.HasStarted)
            {
                HttpContext.Abort();
                return new EmptyResult();
            }
            return Error(StatusCodes.Status500InternalServerError, "server_error");
        }
    }

    private async Task<IActionResult> ServeAsync(string token)
    {
        Response.Headers.CacheControl = "no-store";
        // The node's address as the handshake recorded it: the socket peer, or the address a reverse proxy listed in
        // SNACKS_TRUSTED_PROXIES forwarded (a node reading through the proxy in front of an HTTPS master).
        var remote = ClientNetwork.ForwardedClientAddress(HttpContext, trustLoopback: false);
        var (entry, failure) = _tokens.Lookup(token, remote);
        if (failure == MediaSourceLookupFailure.PeerMismatch)
        {
            // Both addresses, once per token, and the node card names them too (it is kept off this route for
            // a while after its pre-flight is refused). Cluster addresses only: no token, path or secret.
            var mismatch = _tokens.RecordMismatch(entry!, remote);
            if (ClusterMediaSourceTokens.FirstMismatch(entry!))
                _logger?.LogWarning("Cluster playback: media-source token {Token} of node {Node} was used from another address than its node's: from {Observed}, "
                                    + "registered as {Expected}; the read is refused (shared storage, or a node address that matches the one it reads from, avoids this)",
                                    entry!.Redacted, entry.NodeId, mismatch.Observed, string.Join(", ", mismatch.Expected));
        }
        if (failure == MediaSourceLookupFailure.Changed) return Error(StatusCodes.Status409Conflict, NodeChunkErrors.SourceChanged);
        if (entry == null || failure != MediaSourceLookupFailure.None) return Error(StatusCodes.Status404NotFound, NodeChunkErrors.NotFound);

        // Open first, then check the version through the handle — a file renamed over the path between a check
        // and an open would otherwise be served under the old version's length (and encoded under its key).
        FileStream stream;
        try
        {
            stream = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Changed(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Error(StatusCodes.Status404NotFound, NodeChunkErrors.NotFound);
        }
        await using (stream)
        {
            long size;
            DateTime written;
            try
            {
                size    = RandomAccess.GetLength(stream.SafeFileHandle);
                written = System.IO.File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Error(StatusCodes.Status404NotFound, NodeChunkErrors.NotFound);
            }
            if (size != entry.Size || written.Ticks != entry.Mtime) return Changed(entry);

            var length = entry.Size;
            if (!TryRange(Request.Headers.Range.ToString(), length, out var from, out var to, out var partial))
            {
                Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
                return Error(StatusCodes.Status416RangeNotSatisfiable, "range_not_satisfiable");
            }

            // Lease the version for as long as this response reads it.
            using var lease = _leases.Acquire(entry.Path, entry.Size, entry.Mtime);
            var count = to - from + 1;
            Response.StatusCode    = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            Response.ContentType   = "application/octet-stream";
            Response.ContentLength = count;
            Response.Headers.AcceptRanges = "bytes";
            if (partial)
                Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {from}-{to}/{length}");
            if (HttpMethods.IsHead(Request.Method) || count == 0) return new EmptyResult();

            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            // One pooled buffer per request (a fresh 128 KiB array per 256 KiB range would be large-object-heap garbage)
            // and positioned reads on the handle.
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBuffer);
            var left = count;
            var offset = from;
            try
            {
                while (left > 0)
                {
                    var read = await RandomAccess.ReadAsync(stream.SafeFileHandle, buffer.AsMemory(0, (int)Math.Min(CopyBuffer, left)), offset, HttpContext.RequestAborted);
                    if (read == 0) break;                                       // truncated meanwhile: the node's ffmpeg sees a short read
                    await Response.Body.WriteAsync(buffer.AsMemory(0, read), HttpContext.RequestAborted);
                    left   -= read;
                    offset += read;
                    _tokens.Served(entry, read);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // The node closed the connection (ffmpeg seeks by dropping a response): nothing to report.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return new EmptyResult();
        }
    }

    /// <summary> The token's file is not its version any more: <c>409 source_changed</c>, and every token of the file says so from now on. </summary>
    private JsonResult Changed(MediaSourceEntry entry)
    {
        var revoked = _tokens.RevokeFile(entry.FileId);
        if (revoked > 0)
            _logger?.LogInformation("Cluster playback: media source of file {FileId} changed on disk; {Count} token(s) revoked", entry.FileId, revoked);
        return Error(StatusCodes.Status409Conflict, NodeChunkErrors.SourceChanged);
    }

    /// <summary>
    ///     The single byte range of <paramref name="header"/> over <paramref name="length"/> bytes: no header = the whole file;
    ///     <c>bytes=a-b</c>, <c>bytes=a-</c>, <c>bytes=-n</c> = that range (b clamped to the end). False for anything else —
    ///     several ranges, another unit, malformed numbers, or a range outside the file.
    /// </summary>
    internal static bool TryRange(string? header, long length, out long from, out long to, out bool partial)
    {
        from = 0;
        to = length - 1;
        partial = false;
        if (string.IsNullOrWhiteSpace(header)) return true;
        partial = true;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var spec = header[6..].Trim();
        if (spec.Contains(',')) return false;
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;
        var start = spec[..dash].Trim();
        var end   = spec[(dash + 1)..].Trim();
        if (start.Length == 0)
        {
            // Suffix: the last n bytes.
            if (!long.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0 || length == 0) return false;
            from = Math.Max(0, length - suffix);
            to   = length - 1;
            return true;
        }
        if (!long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out from) || from >= length) return false;
        if (end.Length == 0)
        {
            to = length - 1;
            return true;
        }
        if (!long.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out to) || to < from) return false;
        to = Math.Min(to, length - 1);
        return true;
    }

    private static JsonResult Error(int status, string error)
        => new(new NodeChunkErrorBody { Error = error }, NodeChunkWire.Json) { StatusCode = status };
}
