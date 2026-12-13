namespace Snacks.Services;

using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
///     Handles chunked file transfers (upload and download) between cluster nodes
///     with SHA256 verification, resume support, and SignalR progress broadcasting.
/// </summary>
public sealed class ClusterFileTransferService
{
    /// <summary>
    ///     The <c>X-Duration</c> header's text — the work item's length in seconds, round-trip and culture-invariant
    ///     (<c>1234.5</c> on a decimal-comma host too). The node parses it invariant (<c>ClusterController.ReceiveFile</c>).
    /// </summary>
    /// <param name="seconds"> The length. </param>
    internal static string DurationHeaderValue(double seconds) => seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    /******************************************************************
     *  Constants
     ******************************************************************/

    /// <summary>
    ///     Default chunk size used when no <see cref="Cluster.TransferThrottle"/>
    ///     is supplied. The throttle's user-configurable chunk size overrides
    ///     this when one is wired in by <c>ClusterService</c>.
    /// </summary>
    internal const int ChunkSize = 50 * 1024 * 1024;

    /// <summary>How long the worker and master allow unavailable scratch storage to return.</summary>
    internal static readonly TimeSpan WorkerStorageGrace = TimeSpan.FromMinutes(2);

    /******************************************************************
     *  Dependencies
     ******************************************************************/

    private readonly IHubContext<TranscodingHub> _hubContext;
    private readonly IHttpClientFactory          _httpClientFactory;
    private readonly Cluster.TransferThrottle?   _throttle;
    private readonly JsonSerializerOptions       _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented               = false,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase
    };

    /******************************************************************
     *  Constructor
     ******************************************************************/

    /// <summary> Creates a new <see cref="ClusterFileTransferService"/> with the required dependencies. </summary>
    /// <param name="hubContext"> SignalR hub context for broadcasting progress updates to connected clients. </param>
    /// <param name="httpClientFactory"> Factory for creating <see cref="HttpClient"/> instances. </param>
    /// <param name="throttle">
    ///     Optional bandwidth/concurrency gate. When <see langword="null"/>
    ///     (e.g. on slave nodes that don't dispatch), transfers run at full
    ///     speed with the constant <see cref="ChunkSize"/>. Master-side
    ///     callers pass the configured throttle so user-set bandwidth caps
    ///     and chunk size apply.
    /// </param>
    public ClusterFileTransferService(
        IHubContext<TranscodingHub> hubContext,
        IHttpClientFactory httpClientFactory,
        Cluster.TransferThrottle? throttle = null)
    {
        _hubContext        = hubContext;
        _httpClientFactory = httpClientFactory;
        _throttle          = throttle;
    }

    /******************************************************************
     *  Public API — Upload
     ******************************************************************/

    /// <summary>
    ///     Registers job metadata on the worker node before uploading begins.
    ///     Called once before the first chunk so the worker knows what encoding
    ///     options to apply once the upload completes.
    ///     <para>The node responds with a <see cref="MetadataAck"/> indicating whether
    ///     it accepted shared-storage mode (<c>"shared"</c>) or wants the regular
    ///     upload (<c>"upload"</c>). Older nodes reply with a plain <c>{ registered: true }</c>
    ///     body which is treated as <c>"upload"</c> for back-compat.</para>
    /// </summary>
    public async Task<MetadataAck> RegisterMetadataAsync(HttpClient client, string baseUrl, JobMetadata metadata, CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(metadata, _jsonOptions), Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"{baseUrl}/api/cluster/files/{metadata.JobId}/metadata", content, ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        var ack = TryParseAck(body);
        Log.Information($"Cluster: Registered metadata for job {metadata.JobId} — node mode={ack.Mode}" +
            (ack.Reason != null ? $" ({ack.Reason})" : ""));
        return ack;
    }

    private MetadataAck TryParseAck(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return new MetadataAck { Mode = "upload" };
        try
        {
            var ack = JsonSerializer.Deserialize<MetadataAck>(body, _jsonOptions);
            if (ack == null || string.IsNullOrEmpty(ack.Mode)) return new MetadataAck { Mode = "upload" };
            return ack;
        }
        catch
        {
            return new MetadataAck { Mode = "upload" };
        }
    }

    /// <summary>
    ///     Uploads a source file to a worker node in 50 MB chunks with SHA256 verification.
    ///     Supports resume from the last chunk-aligned byte offset reported by the node.
    ///     Pure binary upload — metadata is registered separately via <see cref="RegisterMetadataAsync"/>.
    /// </summary>
    public async Task UploadFileToNodeAsync(
        HttpClient client, string baseUrl, WorkItem workItem, CancellationToken ct = default)
    {
        var totalSize = workItem.Size;
        // The throttle's chunk size is user-configurable (Networking tab);
        // fall back to the historical 50MB constant when no throttle is wired.
        int chunkSize = _throttle?.ChunkSizeBytes ?? ChunkSize;
        Log.Information(
            $"Cluster: Uploading {workItem.FileName} ({totalSize / 1048576}MB) to " +
            $"{workItem.AssignedNodeName} in {chunkSize / 1048576}MB chunks...");

        long rawOffset = await GetNodeReceivedBytesAsync(client, baseUrl, workItem.Id);
        long offset    = (rawOffset / chunkSize) * chunkSize;

        if (rawOffset >= totalSize)
        {
            Log.Information("Cluster: Node already has the complete file — sending completion signal");

            // The node has the file but encoding may not have started (e.g., master
            // crashed after the previous upload). Re-send the last chunk as a zero-offset
            // PUT with the correct headers so ReceiveFile triggers autonomous encoding.
            var signal = new ByteArrayContent(Array.Empty<byte>());
            signal.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var request = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/api/cluster/files/{workItem.Id}");
            request.Content = signal;
            request.Headers.Add("X-Original-FileName", Uri.EscapeDataString(workItem.FileName ?? ""));
            request.Headers.Add("X-Total-Size",        totalSize.ToString());
            request.Headers.Add("X-Bitrate",           workItem.Bitrate.ToString());
            request.Headers.Add("X-Duration",          DurationHeaderValue(workItem.Length));   // one wire format for every node's culture
            request.Headers.Add("Range",               $"bytes={totalSize}-");

            try
            {
                var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                    Log.Information($"Cluster: Completion signal returned {(int)response.StatusCode}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Cluster: Completion signal failed: {ex.Message}");
            }

            return;
        }

        if (offset > 0)
            Log.Information(
                $"Cluster: Resuming upload at {offset / 1048576}MB (aligned from {rawOffset / 1048576}MB)");

        int       consecutiveFailures    = 0;
        const int MaxConsecutiveFailures = 60;

        using var fileStream = new FileStream(
            workItem.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        fileStream.Seek(offset, SeekOrigin.Begin);

        // One buffer for the whole transfer — chunk size is fixed per upload, and
        // a fresh large-object-heap allocation per chunk causes serious GC churn
        // on multi-GB transfers.
        var chunkBuffer = new byte[chunkSize];

        while (offset < totalSize)
        {
            ct.ThrowIfCancellationRequested();

            var chunkLength = (int)Math.Min(chunkSize, totalSize - offset);
            var bytesRead   = 0;

            while (bytesRead < chunkLength)
            {
                var read = await fileStream.ReadAsync(
                    chunkBuffer.AsMemory(bytesRead, chunkLength - bytesRead), ct);
                if (read == 0) break;
                bytesRead += read;
            }

            // EOF before the expected length means the source shrank on disk after
            // scan time (re-muxed / replaced / truncated by another process). With
            // bytesRead == 0 the offset never advances — without this check the
            // loop would spin PUTting empty chunks at full network speed forever,
            // because the requests all succeed and never trip the failure counter.
            if (bytesRead == 0)
                throw new InvalidOperationException(
                    $"Source file truncated during upload: expected {totalSize} bytes but hit EOF at {offset}. " +
                    "The file changed on disk after it was scanned — it will be re-evaluated on the next scan.");

            // Bandwidth gate: wait for enough tokens to send this chunk's
            // bytes through the cluster-wide and per-node upload buckets.
            // No-op when the user hasn't set a cap.
            if (_throttle != null && !string.IsNullOrEmpty(workItem.AssignedNodeId))
                await _throttle.AcquireUploadBandwidthAsync(workItem.AssignedNodeId, bytesRead, ct);

            var chunkHash = Convert.ToHexString(
                SHA256.HashData(chunkBuffer.AsSpan(0, bytesRead))).ToLower();

            while (true)
            {
                try
                {
                    var chunkContent = new ByteArrayContent(chunkBuffer, 0, bytesRead);
                    chunkContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                    var request = new HttpRequestMessage(
                        HttpMethod.Put, $"{baseUrl}/api/cluster/files/{workItem.Id}");
                    request.Content = chunkContent;
                    request.Headers.Add("X-Original-FileName", Uri.EscapeDataString(workItem.FileName ?? ""));
                    request.Headers.Add("X-Total-Size",        totalSize.ToString());
                    request.Headers.Add("X-Bitrate",           workItem.Bitrate.ToString());
                    request.Headers.Add("X-Duration",          DurationHeaderValue(workItem.Length));   // one wire format for every node's culture
                    request.Headers.Add("Range",               $"bytes={offset}-");
                    request.Headers.Add("X-Chunk-Hash",        chunkHash);

                    var response = await client.SendAsync(request, ct);

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorBody = await response.Content.ReadAsStringAsync(ct);
                        var statusCode = (int)response.StatusCode;

                        // 409 = offset mismatch — node's file is shorter than our offset.
                        // Re-align by seeking back to the node's actual position.
                        if (statusCode == 409)
                        {
                            var realOffset = await GetNodeReceivedBytesAsync(client, baseUrl, workItem.Id);
                            var aligned = (realOffset / chunkSize) * chunkSize;
                            Log.Information(
                                $"Cluster: Offset mismatch at {offset / 1048576}MB — " +
                                $"node has {realOffset / 1048576}MB, re-aligning to {aligned / 1048576}MB");
                            offset = aligned;
                            fileStream.Seek(offset, SeekOrigin.Begin);
                            consecutiveFailures = 0;
                            break; // break inner retry, re-read chunk from new offset in outer loop
                        }

                        // 503 = node rejected encoding after upload completed (paused, busy, etc.)
                        // 400 = bad request — don't retry, it won't fix itself
                        if (statusCode is 503 or 400)
                            throw new InvalidOperationException($"HTTP {statusCode}: {errorBody}");

                        throw new Exception($"HTTP {statusCode}: {errorBody}");
                    }

                    if (response.Headers.TryGetValues("X-Hash-Match", out var hashMatch) &&
                        hashMatch.FirstOrDefault() == "false")
                    {
                        throw new Exception("Chunk hash mismatch — data corrupted in transit");
                    }

                    // Check if the node detected file corruption after this chunk
                    if (response.Headers.TryGetValues("X-Header-Corrupt", out var corruptFlag) &&
                        corruptFlag.FirstOrDefault() == "true")
                    {
                        var fileHeader = response.Headers.TryGetValues("X-File-Header", out var hdrVals)
                            ? hdrVals.FirstOrDefault() : "unknown";
                        throw new InvalidOperationException(
                            $"File header corrupted after writing chunk at offset {offset}. " +
                            $"File header bytes: 0x{fileHeader}. " +
                            $"This chunk was {bytesRead} bytes. " +
                            $"The node's file has been damaged during transfer.");
                    }

                    offset              += bytesRead;
                    consecutiveFailures  = 0;

                    // Reassert RemoteJobPhase inside the Status guard so concurrent writers
                    // can't leave it stale between chunks — the UI picks transfer vs encode
                    // progress off the phase, and a null phase flips the bar to workItem.Progress.
                    // Status itself is sticky against terminal→active via its setter, so this
                    // doesn't reintroduce the cancel race the original guard was added to fix.
                    workItem.TransferProgress = (int)(offset * 100 / totalSize);
                    workItem.ErrorMessage     = null;
                    if (workItem.Status == WorkItemStatus.Uploading)
                    {
                        workItem.RemoteJobPhase = "Uploading";
                        await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem, ct);
                    }

                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (InvalidOperationException)
                {
                    // Non-retryable error (node rejected the request) — fail immediately
                    throw;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    var delay = 5;

                    Log.Information(
                        $"Cluster: Upload chunk failed at {offset / 1048576}MB " +
                        $"(failure {consecutiveFailures}/{MaxConsecutiveFailures}): " +
                        $"{ex.Message} — retrying in {delay}s...");

                    workItem.ErrorMessage = $"Upload retry {consecutiveFailures} — {ex.Message}";
                    await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem, ct);

                    if (consecutiveFailures >= MaxConsecutiveFailures)
                        throw new Exception(
                            $"Upload failed at {offset / 1048576}MB after " +
                            $"{MaxConsecutiveFailures} consecutive failures");

                    await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                }
            }
        }

        var finalSize = await GetNodeReceivedBytesAsync(client, baseUrl, workItem.Id);

        if (finalSize != totalSize)
            throw new Exception(
                $"Upload size mismatch — sent {totalSize}, node has {finalSize}");

        Log.Information(
            $"Cluster: Upload of {workItem.FileName} complete ({totalSize / 1048576}MB)");
    }

    /******************************************************************
     *  Public API — Download
     ******************************************************************/

    /// <summary>
    ///     Downloads an encoded output file from a worker node in 50 MB chunks with SHA256 verification.
    ///     Supports resume from the last chunk-aligned byte offset of the partial file on disk.
    /// </summary>
    /// <param name="client"> An already-authenticated <see cref="HttpClient"/>. </param>
    /// <param name="nodeBaseUrl"> The base URL of the source worker node. </param>
    /// <param name="jobId"> The unique job identifier used to locate the output on the node. </param>
    /// <param name="outputPath"> Local path where the downloaded file will be written. </param>
    /// <param name="workItem"> The work item being downloaded (used for progress updates). </param>
    /// <param name="ct"> Cancellation token. </param>
    public async Task DownloadFileFromNodeAsync(
        HttpClient client, string nodeBaseUrl, string jobId, string outputPath,
        WorkItem workItem, CancellationToken ct = default)
    {
        int chunkSize = _throttle?.ChunkSizeBytes ?? ChunkSize;
        long   offset                    = 0;
        long   totalSize                 = 0;
        int    consecutiveFailures       = 0;
        const int MaxConsecutiveFailures = 120;

        // Re-read the last chunk even at an exact boundary. A restart at 100% would
        // otherwise request bytes beyond EOF and older workers return chunk zero.
        long ResumeOffset() => File.Exists(outputPath)
            ? Math.Max(0, new FileInfo(outputPath).Length - 1) / chunkSize * chunkSize
            : 0;
        if (File.Exists(outputPath))
        {
            long rawOffset = new FileInfo(outputPath).Length;
            offset = ResumeOffset();
            if (offset > 0)
            {
                Log.Information(
                    $"Cluster: Resuming download at {offset / 1048576}MB " +
                    $"(aligned from {rawOffset / 1048576}MB)");
            }
        }

        while (true)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, $"{nodeBaseUrl}/api/cluster/files/{jobId}/output");
                if (offset > 0)
                    request.Headers.Add("Range", $"bytes={offset}-");

                using var response = await client.SendAsync(request, ct);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(ct);
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {errorBody}", null, response.StatusCode);
                }

                var range = response.Content.Headers.ContentRange;
                if (range?.From == 0 && offset > 0) offset = 0; // worker restarted the response at byte zero
                if (range?.From is long start && start != offset)
                    throw new InvalidDataException($"Download requested byte {offset}, received {start}");

                // A published output cannot grow during transfer.
                var declaredSize = range?.Length ?? 0;
                if (response.Headers.TryGetValues("X-Total-Size", out var sizeValues) &&
                    long.TryParse(sizeValues.FirstOrDefault(), out var ts))
                    declaredSize = ts;
                if (declaredSize <= 0 || (totalSize > 0 && totalSize != declaredSize))
                    throw new InvalidDataException("Missing or changing output size");
                totalSize = declaredSize;

                // Get chunk hash for verification
                string? expectedHash = null;
                if (response.Headers.TryGetValues("X-Chunk-Hash", out var hashValues))
                    expectedHash = hashValues.FirstOrDefault();

                var chunkData = await response.Content.ReadAsByteArrayAsync(ct);
                if (chunkData.Length == 0 || chunkData.Length > totalSize - offset ||
                    (range?.To is long end && end != offset + chunkData.Length - 1))
                    throw new InvalidDataException("Output chunk does not match the requested range");

                // Bandwidth gate: account for bytes pulled across the wire.
                // Symmetric with the upload-side gate. Master-side only — when
                // the throttle is null (slave-only deployments) this is a no-op.
                if (_throttle != null && !string.IsNullOrEmpty(workItem.AssignedNodeId))
                    await _throttle.AcquireDownloadBandwidthAsync(workItem.AssignedNodeId, chunkData.Length, ct);

                // Verify chunk hash
                if (!string.IsNullOrEmpty(expectedHash))
                {
                    var actualHash = Convert.ToHexString(
                        SHA256.HashData(chunkData)).ToLower();
                    if (actualHash != expectedHash)
                        throw new Exception("Chunk hash mismatch during download");
                }

                // Write chunk to disk
                // Keep the partial intact across failed range requests. Only discard its
                // tail when the worker has actually returned a verified replacement chunk.
                var mode = offset > 0 ? FileMode.Open : FileMode.Create;
                using (var fs = new FileStream(outputPath, mode, FileAccess.Write))
                {
                    if (offset > 0)
                    {
                        if (fs.Length < offset) throw new IOException("Partial download changed during resume");
                        fs.SetLength(offset);
                        fs.Seek(offset, SeekOrigin.Begin);
                    }
                    await fs.WriteAsync(chunkData, ct);
                }

                offset              += chunkData.Length;
                consecutiveFailures  = 0;

                // Always Touch — the watchdog's orphan-threshold gate keys off LastUpdatedAt,
                // and a download that is making progress but can't compute a percent (no
                // X-Total-Size header, or status not Downloading) was previously invisible
                // to the watchdog and could be reaped while still active.
                workItem.Touch();

                // Update progress. Reassert RemoteJobPhase so concurrent writers can't
                // leave it stale — the UI picks transfer vs encode progress off the phase,
                // and a null phase flips the bar to workItem.Progress.
                if (totalSize > 0 && workItem.Status == WorkItemStatus.Downloading)
                {
                    workItem.TransferProgress = (int)(offset * 100 / totalSize);
                    workItem.RemoteJobPhase   = "Downloading";
                    await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem, ct);
                }

                // Check if we've downloaded everything
                if (totalSize > 0 && offset >= totalSize) break;
            }
            // The coordinator handles missing or temporarily unavailable output separately
            // from network retries and releases the transfer permit between storage checks.
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException
                   { StatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable })
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                var delay = Math.Min(consecutiveFailures * 10, 60);

                Log.Information(
                    $"Cluster: Download chunk failed at {offset / 1048576}MB " +
                    $"(failure {consecutiveFailures}/{MaxConsecutiveFailures}): " +
                    $"{ex.Message} — retrying in {delay}s...");

                workItem.ErrorMessage = $"Download retry {consecutiveFailures} — {ex.Message}";
                // Touch on retry too: a long backoff (12+ failures × 60s = 12+ minutes) would
                // otherwise let the watchdog's freshness window expire on a download that's
                // still actively retrying.
                workItem.Touch();
                await _hubContext.Clients.All.SendAsync("WorkItemUpdated", workItem, ct);

                if (consecutiveFailures >= MaxConsecutiveFailures)
                    throw new Exception(
                        $"Download failed after {MaxConsecutiveFailures} consecutive failures " +
                        $"at {offset / 1048576}MB");

                await Task.Delay(TimeSpan.FromSeconds(delay), ct);

                // Re-check if partial file still exists (could have been cleaned up).
                // Align to chunk boundary to discard any partially-written chunk.
                offset = ResumeOffset();
            }
        }

        // Per-chunk SHA256 verification during download guarantees integrity,
        // so no full-file hash check is needed here.
        workItem.ErrorMessage = null;
        Log.Information($"Cluster: Download of result complete ({offset / 1048576}MB)");
    }

    /******************************************************************
     *  Public API — Queries
     ******************************************************************/

    /// <summary>
    ///     Checks how many bytes of a file have been received by a node via a HEAD request.
    ///     Used for resume support and upload verification.
    /// </summary>
    /// <param name="client"> An already-authenticated <see cref="HttpClient"/>. </param>
    /// <param name="baseUrl"> The base URL of the target worker node. </param>
    /// <param name="jobId"> The unique job identifier. </param>
    /// <returns> The number of bytes the node reports having received, or <c>0</c> on failure. </returns>
    public async Task<long> GetNodeReceivedBytesAsync(
        HttpClient client, string baseUrl, string jobId)
    {
        try
        {
            var headRequest = new HttpRequestMessage(
                HttpMethod.Head, $"{baseUrl}/api/cluster/files/{jobId}");
            var response = await client.SendAsync(headRequest);

            if (response.IsSuccessStatusCode &&
                response.Headers.TryGetValues("X-Received-Bytes", out var values) &&
                long.TryParse(values.FirstOrDefault(), out var received))
            {
                return received;
            }

            // The master treats "0" as "node has nothing — start fresh." If we silently
            // degrade here when the node actually has data, the next PUT will arrive at
            // offset 0 with FileMode.Create and truncate the worker's existing file. Log
            // the reason so a stuck loop is diagnosable instead of invisible.
            var headerValue = response.Headers.TryGetValues("X-Received-Bytes", out var hv)
                ? hv.FirstOrDefault() ?? "<missing>"
                : "<missing>";
            Log.Information(
                $"Cluster: GetNodeReceivedBytesAsync({jobId}) degraded to 0 — " +
                $"status={(int)response.StatusCode}, X-Received-Bytes={headerValue}");
        }
        catch (Exception ex)
        {
            Log.Warning($"Cluster: GetNodeReceivedBytesAsync({jobId}) failed: {ex.Message}");
        }

        return 0;
    }

    /******************************************************************
     *  Public API — Client
     ******************************************************************/

    /// <summary>
    ///     Creates an <see cref="HttpClient"/> pre-configured with the cluster shared secret header
    ///     and a generous timeout suitable for large file transfers over slow networks.
    /// </summary>
    /// <param name="sharedSecret"> The cluster shared secret used for authentication. </param>
    /// <returns> A configured <see cref="HttpClient"/> ready for cluster API calls. </returns>
    public HttpClient CreateAuthenticatedClient(string sharedSecret)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(30);
        client.DefaultRequestHeaders.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(sharedSecret));
        return client;
    }
}

/// <summary>
///     A read-only stream wrapper that reports upload progress as data is read.
///     Tracks bytes read and invokes a callback at most once per second when the
///     completion percentage changes.
/// </summary>
internal sealed class ProgressStream : System.IO.Stream
{
    private readonly System.IO.Stream _inner;
    private readonly long             _totalLength;
    private readonly Func<int, Task>  _onProgress;
    private long                      _bytesRead;
    private int                       _lastPercent;
    private DateTime                  _lastReport = DateTime.MinValue;

    /// <summary>
    ///     Wraps <paramref name="inner"/> and reports read progress through <paramref name="onProgress"/>.
    /// </summary>
    /// <param name="inner"> The underlying stream to read from. </param>
    /// <param name="totalLength"> Total byte length used to compute percentage. </param>
    /// <param name="onProgress"> Async callback receiving the current completion percentage (0–100). </param>
    /// <param name="initialOffset"> Bytes already transferred before this stream started (for resume support). </param>
    public ProgressStream(
        System.IO.Stream inner, long totalLength, Func<int, Task> onProgress, long initialOffset = 0)
    {
        _inner       = inner;
        _totalLength = totalLength;
        _onProgress  = onProgress;
        _bytesRead   = initialOffset;
    }

    /// <inheritdoc/>
    public override async Task<int> ReadAsync(
        byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int read = await _inner.ReadAsync(buffer, offset, count, cancellationToken);
        _bytesRead += read;
        await ReportProgressAsync();
        return read;
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await _inner.ReadAsync(buffer, cancellationToken);
        _bytesRead += read;
        await ReportProgressAsync();
        return read;
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = _inner.Read(buffer, offset, count);
        _bytesRead += read;
        return read;
    }

    /// <summary>
    ///     Fires the progress callback when the completion percentage changes,
    ///     rate-limited to at most once per second.
    /// </summary>
    private async Task ReportProgressAsync()
    {
        if (_totalLength <= 0) return;

        int percent = (int)(_bytesRead * 100 / _totalLength);
        var now     = DateTime.UtcNow;

        if (percent != _lastPercent && (now - _lastReport).TotalSeconds >= 1)
        {
            _lastPercent = percent;
            _lastReport  = now;
            await _onProgress(percent);
        }
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => _inner.CanSeek;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => _totalLength;

    /// <inheritdoc/>
    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync();
        await base.DisposeAsync();
    }

    /// <inheritdoc/>
    public override void Flush() => _inner.Flush();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
