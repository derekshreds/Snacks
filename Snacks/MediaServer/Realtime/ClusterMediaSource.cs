using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Scanning;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime;

/******************************************************************
 *  Options and catalog
 ******************************************************************/

/// <summary> Tunables of <see cref="ClusterMediaSourceTokens"/>. </summary>
public sealed class MediaSourceTokenOptions
{
    /// <summary> How long a token outlives its chunk's deadline (≤ deadline + 120 s). </summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary> The longest deadline a token is issued for (a longer one is clamped). </summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary> Most live tokens (one per running remote chunk; far above any real cluster). </summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary> Window of <see cref="MediaSourceEgressMeter.BitsPerSecond"/>. </summary>
    public TimeSpan EgressWindow { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary> Test hook: the clock. </summary>
    internal Func<DateTime>? Clock { get; set; }
}

/// <summary> A library file as the media-source check needs it. </summary>
/// <param name="Path"> Its absolute path. </param>
/// <param name="Size"> Size at the last scan. </param>
/// <param name="Mtime"> Last-write time (UTC ticks) at the last scan. </param>
/// <param name="Missing"> Whether the library marked it missing. </param>
/// <param name="LibraryRoots"> The root folders of every library it belongs to. </param>
public sealed record MediaSourceCatalogFile(string Path, long Size, long Mtime, bool Missing, IReadOnlyList<string> LibraryRoots);

/// <summary> Looks up library files for media-source tokens (the media server's database; a fake in tests). </summary>
public interface IMediaSourceCatalog
{
    /// <summary> The file with id <paramref name="fileId"/>, or null. </summary>
    /// <param name="fileId"> A <c>LibraryFile</c> id. </param>
    /// <param name="cancellationToken"> Cancels the lookup. </param>
    Task<MediaSourceCatalogFile?> FindAsync(int fileId, CancellationToken cancellationToken);
}

/// <summary> <see cref="IMediaSourceCatalog"/> over <c>mediaserver.db</c> (one indexed row + its libraries' folders). </summary>
public sealed class MediaServerSourceCatalog : IMediaSourceCatalog
{
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;

    /// <summary> Creates the catalog. </summary>
    /// <param name="contexts"> The media server's context factory. </param>
    public MediaServerSourceCatalog(IDbContextFactory<MediaServerDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    /// <inheritdoc/>
    public async Task<MediaSourceCatalogFile?> FindAsync(int fileId, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var file = await db.LibraryFiles.AsNoTracking().Where(f => f.Id == fileId)
                           .Select(f => new { f.Path, f.Size, f.Mtime, f.MissingSince, f.IsExternalOutput })
                           .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (file == null) return null;
        var folders = await (from member in db.LibraryFileMembers
                             join library in db.Libraries on member.LibraryId equals library.Id
                             where member.LibraryFileId == fileId
                             select library.FoldersJson).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new MediaSourceCatalogFile(file.Path, file.Size, file.Mtime, file.MissingSince != null || file.IsExternalOutput,
                                          folders.SelectMany(LibraryFolders.Parse).Distinct(StringComparer.Ordinal).ToList());
    }
}

/******************************************************************
 *  Tokens
 ******************************************************************/

/// <summary> Why a media-source token was not issued. </summary>
public enum MediaSourceIssueFailure
{
    /// <summary> Issued. </summary>
    None,

    /// <summary> No such playable library file (unknown, missing, or another path than the row's). </summary>
    NotFound,

    /// <summary> The path is outside every library root of the file or the transcoder's path allowlist. </summary>
    NotAllowed,

    /// <summary> The file on disk (or the library row) is not the version the work names. </summary>
    SourceChanged,

    /// <summary> Too many live tokens. </summary>
    Busy,
}

/// <summary> A media-source capability: the token (43 base64url characters, 256 random bits) and when it expires. </summary>
/// <param name="Token"> The token (never logged: use <see cref="Redacted"/>). </param>
/// <param name="ExpiresAt"> UTC expiry (≤ deadline + grace). </param>
public sealed record MediaSourceGrant(string Token, DateTime ExpiresAt)
{
    /// <summary> <c>tok_…</c> + the last 4 characters: what log lines show. </summary>
    public string Redacted => MediaSourceTokenText.Short(Token);

    /// <inheritdoc/>
    public override string ToString() => Redacted;
}

/// <summary> The result of <see cref="ClusterMediaSourceTokens.IssueAsync"/>. </summary>
/// <param name="Grant"> The token, when issued. </param>
/// <param name="Failure"> Why not. </param>
/// <param name="Detail"> A log-safe reason (no path, no token). </param>
public sealed record MediaSourceIssue(MediaSourceGrant? Grant, MediaSourceIssueFailure Failure, string? Detail = null);

/// <summary> One live token: the single file version it opens, for which node, until when. </summary>
internal sealed class MediaSourceEntry
{
    public required string Key { get; init; }
    public required string Redacted { get; init; }
    public required int FileId { get; init; }
    public required long Size { get; init; }
    public required long Mtime { get; init; }
    public required string Path { get; init; }
    public required string NodeId { get; init; }

    /// <summary> The addresses the node may read from (empty = no peer check). </summary>
    public IReadOnlyList<IPAddress> Peers { get; init; } = [];

    public required DateTime ExpiresAt { get; init; }
    public long BytesServed;

    /// <summary>
    ///     The file changed under this token (a <c>409</c> was answered on one of the file's tokens). The entry
    ///     stays — answering <c>409 source_changed</c> — until it expires or its chunk revokes it, so the node's own check after its
    ///     failed run hears "changed", not "unknown".
    /// </summary>
    public volatile bool Changed;

    /// <summary> 1 once a request from another address was logged (one warning per token). </summary>
    public int MismatchLogged;
}

/// <summary>
///     The last media-source read of a node that came from another address than the one its token
///     was bound to — what the node card and the operation log name (master side, administrators only).
/// </summary>
/// <param name="Observed"> The address the read came from. </param>
/// <param name="Expected"> The addresses the node is registered at (its token's peers). </param>
/// <param name="At"> When (UTC). </param>
public sealed record MediaSourceMismatch(string Observed, IReadOnlyList<string> Expected, DateTime At)
{
    /// <summary> <c>media source refused: connected from X, registered as Y</c>. </summary>
    public string Describe() => $"media source refused: connected from {Observed}, registered as {string.Join(" or ", Expected)}";
}

/// <summary> What a token lookup found. </summary>
internal enum MediaSourceLookupFailure
{
    None,
    NotFound,
    Expired,
    PeerMismatch,

    /// <summary> The token's file changed (<see cref="MediaSourceEntry.Changed"/>). </summary>
    Changed,
}

/// <summary>
///     The master's media-source capability tokens: an in-memory table of 256-bit random tokens, each
///     scoped to one file version (<c>fileId</c>, size, mtime), one node (and optionally that node's address) and a lifetime
///     of at most the chunk's deadline + 120 s. The remote executor issues one per HTTP-range chunk and revokes it when
///     the chunk ends; <c>GET|HEAD /api/cluster/media-source/{token}</c> serves the file's bytes to the node's ffmpeg.
/// </summary>
/// <remarks>
///     <para>The path is resolved and checked once, when the token is issued — the library row of the file id, under one of
///     its libraries' roots and the transcoder's path allowlist (<see cref="FileService.IsFilePathAllowed"/>), the file on
///     disk equal to the version — and kept in the entry, so the hot path never queries the database; each
///     request only re-checks the file's size and mtime (<c>409 source_changed</c>, which also revokes the file's tokens).</para>
///     <para>The table is keyed by the SHA-256 of the token: a lookup never compares a raw token, and the raw token exists
///     only in the issuer's hands and the node's argv. Log lines name tokens only as <c>tok_…{last 4}</c>.</para>
/// </remarks>
public sealed class ClusterMediaSourceTokens
{
    private readonly IMediaSourceCatalog _catalog;
    private readonly FileService _files;
    private readonly MediaSourceTokenOptions _options;
    private readonly ILogger<ClusterMediaSourceTokens>? _logger;
    private readonly ConcurrentDictionary<string, MediaSourceEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _unchecked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MediaSourceMismatch> _mismatches = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (IReadOnlyList<IPAddress>? Peers, long At)> Resolved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Creates the table (DI). </summary>
    /// <param name="catalog"> Library file lookups. </param>
    /// <param name="files"> The transcoder's path allowlist. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    public ClusterMediaSourceTokens(IMediaSourceCatalog catalog, FileService files, MediaSourceTokenOptions options, ILogger<ClusterMediaSourceTokens>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        _catalog = catalog;
        _files   = files;
        _options = options;
        _logger  = logger;
        Egress   = new MediaSourceEgressMeter(options.EgressWindow, () => Now);
    }

    /// <summary> Bytes served to nodes (admission adds this to the master's egress budget). </summary>
    public MediaSourceEgressMeter Egress { get; }

    /// <summary> Live tokens (a token whose file changed is no longer live). </summary>
    public int Count
    {
        get
        {
            Prune();
            return _entries.Values.Count(e => !e.Changed);
        }
    }

    /// <summary>
    ///     The addresses a node's media-source reads may come from, from its address as the master registered it —
    ///     that address when it is an IP, else the host name resolved now (cached for a minute; a node added by name that never
    ///     handshakes back keeps its name). Null when there is none or it does not resolve: the token then has no peer check.
    /// </summary>
    /// <param name="address"> <c>ClusterNode.IpAddress</c>. </param>
    /// <param name="cancellationToken"> Cancels the lookup. </param>
    public static async Task<IReadOnlyList<IPAddress>?> PeersOfAsync(string? address, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        if (IPAddress.TryParse(address, out var ip)) return [Normalize(ip)!];
        var now = Environment.TickCount64;
        if (Resolved.TryGetValue(address, out var cached) && now - cached.At < 60_000) return cached.Peers;
        IReadOnlyList<IPAddress>? peers = null;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(TimeSpan.FromSeconds(2));
            var addresses = await Dns.GetHostAddressesAsync(address, bound.Token).ConfigureAwait(false);
            peers = addresses.Select(a => Normalize(a)!).Distinct().ToList();
            if (peers.Count == 0) peers = null;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (Resolved.Count > 1024) Resolved.Clear();
        Resolved[address] = (peers, now);
        return peers;
    }

    /// <summary> <see cref="IssueAsync(PlaybackInput, string, IReadOnlyList{IPAddress}?, DateTime, CancellationToken)"/> with one peer address (or none). </summary>
    /// <param name="input"> The source. </param>
    /// <param name="nodeId"> The node the chunk runs on. </param>
    /// <param name="expectedPeer"> The node's address, or null to skip the check. </param>
    /// <param name="deadlineUtc"> The chunk's deadline (master clock). </param>
    /// <param name="cancellationToken"> Cancels the lookup. </param>
    public Task<MediaSourceIssue> IssueAsync(PlaybackInput input, string nodeId, IPAddress? expectedPeer, DateTime deadlineUtc, CancellationToken cancellationToken)
        => IssueAsync(input, nodeId, expectedPeer == null ? null : [expectedPeer], deadlineUtc, cancellationToken);

    private DateTime Now => _options.Clock?.Invoke() ?? DateTime.UtcNow;

    /// <summary>
    ///     Issues a token for <paramref name="input"/>'s file version, for <paramref name="nodeId"/>, until
    ///     <paramref name="deadlineUtc"/> + <see cref="MediaSourceTokenOptions.Grace"/> (the deadline is clamped to
    ///     <see cref="MediaSourceTokenOptions.MaxLifetime"/> from now).
    /// </summary>
    /// <param name="input"> The source (version + path, from a library row the session may play). </param>
    /// <param name="nodeId"> The node the chunk runs on. </param>
    /// <param name="expectedPeers">
    ///     The addresses the node reaches the master from as far as the master knows (<see cref="PeersOfAsync"/>), or null to skip
    ///     the check (logged once per node).
    /// </param>
    /// <param name="deadlineUtc"> The chunk's deadline (master clock). </param>
    /// <param name="cancellationToken"> Cancels the lookup. </param>
    public async Task<MediaSourceIssue> IssueAsync(PlaybackInput input, string nodeId, IReadOnlyList<IPAddress>? expectedPeers, DateTime deadlineUtc,
                                                   CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        if (!Path.IsPathFullyQualified(input.Path)) return new MediaSourceIssue(null, MediaSourceIssueFailure.NotFound, "the source path is not absolute");
        var file = await _catalog.FindAsync(input.Version.FileId, cancellationToken).ConfigureAwait(false);
        if (file == null || file.Missing || !string.Equals(file.Path, input.Path, StringComparison.Ordinal))
            return new MediaSourceIssue(null, MediaSourceIssueFailure.NotFound, "no playable library file with this id and path");
        if (file.Size != input.Version.Size || file.Mtime != input.Version.Mtime)
            return new MediaSourceIssue(null, MediaSourceIssueFailure.SourceChanged, "the library has another version of the file");
        if (!file.LibraryRoots.Any(root => LibraryFolders.Contains(root, input.Path)) || !_files.IsFilePathAllowed(input.Path))
            return new MediaSourceIssue(null, MediaSourceIssueFailure.NotAllowed, "the file is outside its libraries' roots or the path allowlist");
        if (LocalChunkExecutor.SourceDiffers(input) != null)
            return new MediaSourceIssue(null, MediaSourceIssueFailure.SourceChanged, "the file on disk is not the version the work names");

        Prune();
        if (_entries.Count >= _options.MaxTokens) return new MediaSourceIssue(null, MediaSourceIssueFailure.Busy, "too many live media-source tokens");
        var now      = Now;
        var deadline = deadlineUtc < now ? now : deadlineUtc > now + _options.MaxLifetime ? now + _options.MaxLifetime : deadlineUtc;
        var token    = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var entry = new MediaSourceEntry
        {
            Key       = KeyOf(token),
            Redacted  = MediaSourceTokenText.Short(token),
            FileId    = input.Version.FileId,
            Size      = input.Version.Size,
            Mtime     = input.Version.Mtime,
            Path      = input.Path,
            NodeId    = nodeId,
            Peers     = (expectedPeers ?? []).Select(Normalize).OfType<IPAddress>().Distinct().ToList(),
            ExpiresAt = deadline + _options.Grace,
        };
        if (entry.Peers.Count == 0 && _unchecked.TryAdd(nodeId, 0))
            _logger?.LogInformation("Cluster playback: node {NodeId}'s address is not known as an IP address (it was added by a name that does not resolve here): "
                                    + "its media-source tokens are not tied to an address", nodeId);
        _entries[entry.Key] = entry;
        _logger?.LogDebug("Cluster playback: media-source token {Token} issued for file {FileId} to node {NodeId} until {ExpiresAt:O}",
                          entry.Redacted, entry.FileId, nodeId, entry.ExpiresAt);
        return new MediaSourceIssue(new MediaSourceGrant(token, entry.ExpiresAt), MediaSourceIssueFailure.None);
    }

    /// <summary> Revokes a token (the chunk ended or was cancelled). Unknown tokens are no-ops. </summary>
    /// <param name="token"> The token. </param>
    public bool Revoke(string? token)
    {
        if (!NodeChunkWire.IsTokenShape(token)) return false;
        return _entries.TryRemove(KeyOf(token!), out _);
    }

    /// <summary>
    ///     Revokes every token of a file (its source changed). They stay as tombstones answering
    ///     <c>409 source_changed</c> (<see cref="MediaSourceEntry.Changed"/>) until they expire or their chunk revokes them.
    /// </summary>
    /// <param name="fileId"> A library file id. </param>
    /// <returns> How many live tokens it revoked. </returns>
    public int RevokeFile(int fileId)
    {
        var revoked = 0;
        foreach (var entry in _entries.Values)
        {
            if (entry.FileId != fileId || entry.Changed) continue;
            entry.Changed = true;
            revoked++;
        }
        return revoked;
    }

    /// <summary> Revokes every token of a node (it left or failed). </summary>
    /// <param name="nodeId"> A node id. </param>
    public int RevokeNode(string nodeId) => RevokeWhere(e => string.Equals(e.NodeId, nodeId, StringComparison.Ordinal));

    /// <summary> Bytes served through <paramref name="token"/> so far (0 when unknown). </summary>
    /// <param name="token"> The token. </param>
    public long BytesServed(string token)
        => NodeChunkWire.IsTokenShape(token) && _entries.TryGetValue(KeyOf(token), out var entry) ? Interlocked.Read(ref entry.BytesServed) : 0;

    /// <summary> The live entry of <paramref name="token"/> for a request from <paramref name="remote"/>, or why not. </summary>
    internal (MediaSourceEntry? Entry, MediaSourceLookupFailure Failure) Lookup(string token, IPAddress? remote)
    {
        if (!NodeChunkWire.IsTokenShape(token)) return (null, MediaSourceLookupFailure.NotFound);
        var key = KeyOf(token);
        if (!_entries.TryGetValue(key, out var entry)) return (null, MediaSourceLookupFailure.NotFound);
        if (Now > entry.ExpiresAt)
        {
            _entries.TryRemove(key, out _);
            return (null, MediaSourceLookupFailure.Expired);
        }
        var peer = Normalize(remote);
        if (entry.Peers.Count > 0 && (peer == null || !entry.Peers.Contains(peer))) return (entry, MediaSourceLookupFailure.PeerMismatch);
        if (entry.Changed) return (entry, MediaSourceLookupFailure.Changed);
        return (entry, MediaSourceLookupFailure.None);
    }

    /// <summary> Whether a request from another address than <paramref name="entry"/>'s node should be logged (once per token). </summary>
    internal static bool FirstMismatch(MediaSourceEntry entry) => Interlocked.Exchange(ref entry.MismatchLogged, 1) == 0;

    /// <summary>
    ///     Records a read of <paramref name="entry"/> from <paramref name="observed"/>, another address than its
    ///     node's, for the node card (<see cref="LastMismatch"/>) and returns it.
    /// </summary>
    /// <param name="entry"> The token's entry. </param>
    /// <param name="observed"> The address the read came from (null: unknown). </param>
    internal MediaSourceMismatch RecordMismatch(MediaSourceEntry entry, IPAddress? observed)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var mismatch = new MediaSourceMismatch(Normalize(observed)?.ToString() ?? "an unknown address", entry.Peers.Select(p => p.ToString()).ToList(), Now);
        if (_mismatches.Count >= 1024) _mismatches.Clear();
        _mismatches[entry.NodeId] = mismatch;
        return mismatch;
    }

    /// <summary>
    ///     The last read of a token of <paramref name="nodeId"/> that came from another address than the node's,
    ///     within <paramref name="within"/>, or null.
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <param name="within"> How recent it must be. </param>
    public MediaSourceMismatch? LastMismatch(string nodeId, TimeSpan within)
        => !string.IsNullOrEmpty(nodeId) && _mismatches.TryGetValue(nodeId, out var mismatch) && Now - mismatch.At <= within ? mismatch : null;

    /// <summary> Records <paramref name="bytes"/> sent through <paramref name="entry"/>. </summary>
    internal void Served(MediaSourceEntry entry, long bytes)
    {
        Interlocked.Add(ref entry.BytesServed, bytes);
        Egress.Add(entry.NodeId, bytes);
    }

    private int RevokeWhere(Func<MediaSourceEntry, bool> predicate)
    {
        var removed = 0;
        foreach (var (key, entry) in _entries)
            if (predicate(entry) && _entries.TryRemove(key, out _)) removed++;
        return removed;
    }

    private void Prune()
    {
        var now = Now;
        foreach (var (key, entry) in _entries)
            if (now > entry.ExpiresAt) _entries.TryRemove(key, out _);
    }

    private static string KeyOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static IPAddress? Normalize(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}

/// <summary>
///     Bytes the master's media source sent to nodes: totals per node and a sliding-window rate. Admission adds
///     <see cref="BitsPerSecond"/> to the client egress it budgets under <c>PlaybackEgressLimitMbps</c>.
/// </summary>
public sealed class MediaSourceEgressMeter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _perNode = new(StringComparer.Ordinal);
    private readonly long[] _buckets;
    private readonly Func<DateTime> _clock;
    private long _bucketSecond;
    private long _total;

    /// <summary> Creates the meter. </summary>
    /// <param name="window"> The rate's window (whole seconds, ≥ 1). </param>
    /// <param name="clock"> The clock. </param>
    public MediaSourceEgressMeter(TimeSpan window, Func<DateTime> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _buckets = new long[Math.Max(1, (int)Math.Ceiling(window.TotalSeconds))];
        _clock   = clock;
    }

    /// <summary> Bytes sent to nodes since start. </summary>
    public long TotalBytes
    {
        get { lock (_gate) return _total; }
    }

    /// <summary> Bytes sent to <paramref name="nodeId"/> since start. </summary>
    /// <param name="nodeId"> A node id. </param>
    public long BytesFor(string nodeId)
    {
        lock (_gate) return _perNode.GetValueOrDefault(nodeId);
    }

    /// <summary> Bits per second sent to nodes over the window. </summary>
    public double BitsPerSecond()
    {
        lock (_gate)
        {
            Advance();
            return _buckets.Sum() * 8.0 / _buckets.Length;
        }
    }

    /// <summary> Records bytes sent to a node. </summary>
    /// <param name="nodeId"> The node. </param>
    /// <param name="bytes"> Bytes. </param>
    public void Add(string nodeId, long bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            Advance();
            _buckets[_bucketSecond % _buckets.Length] += bytes;
            _total += bytes;
            _perNode[nodeId] = _perNode.GetValueOrDefault(nodeId) + bytes;
        }
    }

    private void Advance()
    {
        var second = _clock().Ticks / TimeSpan.TicksPerSecond;
        if (_bucketSecond == 0) _bucketSecond = second;
        var steps = Math.Min(second - _bucketSecond, _buckets.Length);
        for (var i = 1; i <= steps; i++) _buckets[(_bucketSecond + i) % _buckets.Length] = 0;
        if (second > _bucketSecond) _bucketSecond = second;
    }
}

/******************************************************************
 *  Endpoint gate
 ******************************************************************/

/// <summary>
///     The master's media-source route: answers only while the media server is enabled (a plain <c>404</c> otherwise,
///     like a closed node gate — so a transcoder-only install, or a node, never serves it). Authorized by the capability token
///     in the path, never by the cluster secret (ffmpeg on the node must not hold the secret).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class ClusterMediaSourceEndpointAttribute : Attribute, IAuthorizationFilter, IOrderedFilter, IClusterPlaybackEndpointMetadata
{
    /// <summary> Runs before the other filters. </summary>
    public int Order => -1000;

    /// <summary> 404 while the media server is off. </summary>
    /// <param name="context"> The authorization context. </param>
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var feature = context.HttpContext.RequestServices.GetService<MediaServerFeature>();
        if (feature is not { IsEnabled: true } || context.HttpContext.RequestServices.GetService<ClusterMediaSourceTokens>() == null)
            context.Result = new NotFoundResult();
    }
}
