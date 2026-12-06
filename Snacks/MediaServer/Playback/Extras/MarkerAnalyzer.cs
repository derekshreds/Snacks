using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Markers;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> Tunables and test seams of <see cref="MarkerAnalyzer"/>. </summary>
public sealed class MarkerOptions
{
    /// <summary> Test seam: replaces the metadata path. </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary> A leftover file this young is never swept (a job may still be writing it). </summary>
    public TimeSpan SweepGrace { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
///     Automatic intro and end-credits markers for TV episodes (<see cref="EpisodeMarkers"/>). Background work of the
///     media-job service, one <see cref="MediaAssetKind.Markers"/> asset per episode file:
///     <list type="number">
///         <item>The job fingerprints the file's sound (<see cref="AudioFingerprint"/>): its opening and its ending, decoded
///               by ffmpeg at the lowest priority, about a second of work for an episode. The fingerprints are kept on disk
///               (<c>{metadata}/markers/</c>, about 60 KB an episode).</item>
///         <item>Once one is ready, its season is matched (<see cref="ReadyAsync"/>): the episode against its nearest
///               fingerprinted episodes, and again every episode of the season matched with too few partners so far. What
///               was found is stored in each asset's parameters (<c>intro</c>, <c>credits</c>, <c>partners</c>).</item>
///         <item>A session reads them (<see cref="ForFileAsync"/>): a file's own chapters still win for the credits; a
///               detected intro wins over an Intro chapter (two episodes agreeing on it beat a chapter title).</item>
///     </list>
///     Films are never analyzed: their credits cannot be found from shared sound, and the picture alone proved unsafe
///     (credits called minutes early). Idle backfill takes episode files newest first.
/// </summary>
public sealed class MarkerAnalyzer : IMediaJobHandler, IMediaJobVersioned, IMediaJobSettled, IMediaJobBackfill
{
    /// <summary> The analysis version (a new one analyzes every episode again). </summary>
    public const int Version = 1;

    /// <summary> Siblings matched with fewer partners than this are matched again when an episode of their season is ready. </summary>
    public const int StablePartners = 4;

    /// <summary> An ffmpeg that writes no sound for this long is stopped (a file on a share that stopped answering). </summary>
    public static readonly TimeSpan DecodeIdleLimit = TimeSpan.FromSeconds(60);

    /// <summary> Share of the asked sound a decode must give (less is a file cut short or out of reach). </summary>
    public const double MinDecodedShare = 0.95;

    /// <summary> Titles added this recently are backfilled at the recent priority. </summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromDays(14);

    private const uint Magic = 0x4B4D4E53; // "SNMK"
    private const int FileVersion = 1;

    private readonly MediaServerPaths? _paths;
    private readonly MediaServerSettingsStore? _settings;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly MarkerOptions _options;
    private readonly ILogger<MarkerAnalyzer>? _logger;
    private readonly SemaphoreSlim _seasons = new(1, 1);

    /// <summary> Creates the analyzer (DI). </summary>
    /// <param name="paths"> Storage paths. </param>
    /// <param name="settings"> Settings (metadata path). </param>
    /// <param name="contexts"> Database contexts. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    public MarkerAnalyzer(MediaServerPaths paths, MediaServerSettingsStore settings, IDbContextFactory<MediaServerDbContext> contexts, MarkerOptions options,
                          ILogger<MarkerAnalyzer>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        _paths    = paths;
        _settings = settings;
        _contexts = contexts;
        _options  = options;
        _logger   = logger;
    }

    /// <summary> Test constructor: fingerprints under <see cref="MarkerOptions.MetadataPathOverride"/>, no settings. </summary>
    /// <param name="contexts"> Database contexts. </param>
    /// <param name="options"> Tunables (the metadata path override is required). </param>
    internal MarkerAnalyzer(IDbContextFactory<MediaServerDbContext> contexts, MarkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.MetadataPathOverride);
        _contexts = contexts;
        _options  = options;
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.Markers;

    /// <inheritdoc/>
    public int GeneratorVersion => Version;

    /// <summary> Folder of every fingerprint file. </summary>
    public string Root => Path.Combine(_options.MetadataPathOverride ?? _paths!.ResolveMetadataPath(_settings!.Current), "markers");

    /// <summary> Where the fingerprints of the asset with URL key <paramref name="urlKey"/> live (the key is validated hex). </summary>
    /// <param name="urlKey"> 64 lower-case hex. </param>
    public string PrintPath(string urlKey)
    {
        if (!IsKey(urlKey)) throw new ArgumentException("Not a URL key.", nameof(urlKey));
        return Path.Combine(Root, urlKey[..2], urlKey + ".fp");
    }

    /******************************************************************
     *  Requests
     ******************************************************************/

    /// <summary> The content key of <paramref name="file"/>'s analysis (its version, size and mtime, the analysis version). </summary>
    /// <param name="file"> The file. </param>
    public static string ContentKey(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var text = string.Create(CultureInfo.InvariantCulture, $"markers|{Version}|{file.Id}|{file.Size}|{file.Mtime}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary> A request to analyze <paramref name="file"/>. </summary>
    /// <param name="file"> The file. </param>
    /// <param name="priority"> Its priority. </param>
    public static MediaJobRequest Request(LibraryFile file, MediaJobPriority priority)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new MediaJobRequest
        {
            Kind = MediaAssetKind.Markers, ContentKey = ContentKey(file), LibraryFileId = file.Id, FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = Version, ParamsJson = "{}", Units = 2, Priority = priority,
        };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MediaJobRequest>> NextAsync(MediaServerDbContext db, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var minimum = EpisodeMarkers.MinDuration;
        // Episode files of a library covering one episode of a season, not yet analyzed in this version (a file in no library
        // loses its assets at maintenance: asking for it would never end).
        var files = await db.LibraryFiles.AsNoTracking()
                            .Where(f => f.Kind == LibraryFileKind.Video && f.MissingSince == null && f.DurationSeconds >= minimum
                                        && db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id)
                                        && db.CatalogItemFiles.Count(l => l.LibraryFileId == f.Id) == 1
                                        && db.CatalogItemFiles.Any(l => l.LibraryFileId == f.Id
                                                                        && db.CatalogItems.Any(i => i.Id == l.CatalogItemId && i.Type == CatalogItemType.Episode && i.ParentId != null))
                                        && !db.MediaAssets.Any(a => a.LibraryFileId == f.Id && a.Kind == MediaAssetKind.Markers && a.FileSize == f.Size
                                                                    && a.FileMtime == f.Mtime && a.GeneratorVersion == Version))
                            .OrderByDescending(f => f.AddedAt).ThenByDescending(f => f.Id)
                            .Take(Math.Max(1, max)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var recent = DateTime.UtcNow - RecentWindow;
        return files.Select(f => Request(f, f.AddedAt >= recent ? MediaJobPriority.Recent : MediaJobPriority.Backfill)).ToList();
    }

    /******************************************************************
     *  The job: fingerprints
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var file = context.File;
        if (file.DurationSeconds is not { } duration || duration < EpisodeMarkers.MinDuration) return MediaJobResult.Unavailable("too short to analyze");
        if (AudioOf(file) is not { } audio) return MediaJobResult.Unavailable("no audio track");
        if (context.Asset.UrlKey is not { } urlKey || !IsKey(urlKey)) return MediaJobResult.Failure("no URL key");

        var headSeconds = EpisodeMarkers.HeadSeconds(duration);
        var tailSeconds = EpisodeMarkers.TailSeconds(duration);
        var tailFrom = Math.Max(0, duration - tailSeconds);
        uint[] head, tail;
        try
        {
            head = AudioFingerprint.Compute(await DecodeAsync(context, file.Path, audio.Index, 0, headSeconds, headSeconds, cancellationToken).ConfigureAwait(false));
            await context.StepAsync(1, 0, cancellationToken).ConfigureAwait(false);
            tail = AudioFingerprint.Compute(await DecodeAsync(context, file.Path, audio.Index, tailFrom, tailSeconds + 5, tailSeconds, cancellationToken).ConfigureAwait(false));
        }
        catch (InvalidDataException ex)
        {
            return MediaJobResult.Failure(ex.Message);
        }
        if (head.Length == 0 || tail.Length == 0) return MediaJobResult.Failure("no sound could be decoded");

        var bytes = Write(PrintPath(urlKey), tailFrom, duration, head, tail);
        await context.StepAsync(2, bytes, cancellationToken).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["v"] = Version,
            ["start"] = Math.Round(file.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0, 3),
        };
        return MediaJobResult.Done(bytes, null, parameters.ToJsonString());
    }

    /// <summary> The track whose sound is fingerprinted: the default audio track, else the first. </summary>
    /// <param name="file"> The file. </param>
    internal static StoredAudioStream? AudioOf(LibraryFile file)
    {
        var streams = StoredJson.DeserializeList<StoredAudioStream>(file.AudioStreamsJson);
        return streams.FirstOrDefault(a => a.Default) ?? streams.FirstOrDefault();
    }

    /// <summary>
    ///     Mono PCM at <see cref="AudioFingerprint.SampleRate"/> of <paramref name="seconds"/> from <paramref name="from"/>, at
    ///     least <see cref="MinDecodedShare"/> of <paramref name="expected"/> seconds of it. A file out of reach (or an ffmpeg
    ///     writing nothing for <see cref="DecodeIdleLimit"/>) defers the job, as the other jobs do; anything else short is
    ///     <see cref="InvalidDataException"/>.
    /// </summary>
    private static async Task<short[]> DecodeAsync(IMediaJobContext context, string path, int streamIndex, double from, double seconds, double expected,
                                                   CancellationToken cancellationToken)
    {
        var sightings = context.FileUnreachableSightings();
        var info = new ProcessStartInfo(context.FfmpegPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-nostdin", "-ss", from.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                     "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture),
                     "-vn", "-sn", "-dn", "-ac", "1", "-ar", AudioFingerprint.SampleRate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1",
                 })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start.");
        context.Adopt(process);
        var limit = (long)(seconds * AudioFingerprint.SampleRate * 2 * 1.1) + 65536;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(idle.Token);
        using var pcm = new MemoryStream();
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                idle.CancelAfter(DecodeIdleLimit);
                var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (pcm.Length + read <= limit) pcm.Write(buffer, 0, read);
            }
            idle.CancelAfter(DecodeIdleLimit);
            await process.WaitForExitAsync(idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already gone */ }
            throw new MediaJobInterruptedException(MediaJobInterruption.Deferred, "its ffmpeg made no progress for too long (starved of CPU or blocked on its file)");
        }
        var error = await errors.ConfigureAwait(false);
        var decoded = pcm.Length / 2.0 / AudioFingerprint.SampleRate;
        if (decoded < expected * MinDecodedShare)
        {
            if (context.FileUnreachableSightings(lookNow: true) != sightings)
                throw new MediaJobInterruptedException(MediaJobInterruption.Deferred, "its file could not be read part way (moved or out of reach)");
            var why = process.ExitCode != 0 ? (error.Length > 300 ? error[..300] : error).Trim() : "the file ended early";
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"only {decoded:0.#} s of {expected:0.#} s of sound could be decoded: {why}"));
        }
        var data = pcm.GetBuffer();
        var samples = new short[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i * 2, 2));
        return samples;
    }

    /// <summary> Writes the fingerprints (a temporary file first, then moved into place); returns the bytes written. </summary>
    internal static long Write(string path, double tailFrom, double duration, uint[] head, uint[] tail)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var bytes = new byte[4 + 4 + 8 + 8 + 4 + 4 + (head.Length + tail.Length) * 4];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], FileVersion);
        BinaryPrimitives.WriteDoubleLittleEndian(span[8..], tailFrom);
        BinaryPrimitives.WriteDoubleLittleEndian(span[16..], duration);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], head.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], tail.Length);
        var offset = 32;
        foreach (var hash in head.Concat(tail))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], hash);
            offset += 4;
        }
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
        return bytes.Length;
    }

    /// <summary> The fingerprints at <paramref name="path"/>, or null (missing, unreadable, another format). </summary>
    internal static (double TailFrom, double Duration, uint[] Head, uint[] Tail)? Read(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 32) return null;
            var span = bytes.AsSpan();
            if (BinaryPrimitives.ReadUInt32LittleEndian(span) != Magic || BinaryPrimitives.ReadInt32LittleEndian(span[4..]) != FileVersion) return null;
            var tailFrom = BinaryPrimitives.ReadDoubleLittleEndian(span[8..]);
            var duration = BinaryPrimitives.ReadDoubleLittleEndian(span[16..]);
            var headCount = BinaryPrimitives.ReadInt32LittleEndian(span[24..]);
            var tailCount = BinaryPrimitives.ReadInt32LittleEndian(span[28..]);
            if (headCount < 0 || tailCount < 0 || 32L + (headCount + (long)tailCount) * 4 != bytes.Length) return null;
            var head = new uint[headCount];
            var tail = new uint[tailCount];
            for (var i = 0; i < headCount; i++) head[i] = BinaryPrimitives.ReadUInt32LittleEndian(span[(32 + i * 4)..]);
            for (var i = 0; i < tailCount; i++) tail[i] = BinaryPrimitives.ReadUInt32LittleEndian(span[(32 + (headCount + i) * 4)..]);
            return (tailFrom, duration, head, tail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /******************************************************************
     *  The season: matching
     ******************************************************************/

    /// <inheritdoc/>
    public Task ReadyAsync(MediaAsset asset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return asset.Kind == MediaAssetKind.Markers ? MatchSeasonAsync(asset.LibraryFileId, cancellationToken) : Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task DroppedAsync(MediaAsset asset, MediaAssetState wasState, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    ///     Matches the season of the episode file <paramref name="fileId"/>: that episode against its nearest fingerprinted
    ///     episodes, and every episode of the season matched with fewer than <see cref="StablePartners"/> partners so far.
    ///     One season at a time.
    /// </summary>
    /// <param name="fileId"> The file whose analysis became ready. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task MatchSeasonAsync(int fileId, CancellationToken cancellationToken)
    {
        await _seasons.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var seasonId = await (from l in db.CatalogItemFiles
                                  join i in db.CatalogItems on l.CatalogItemId equals i.Id
                                  where l.LibraryFileId == fileId && i.Type == CatalogItemType.Episode
                                  select i.ParentId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (seasonId is not { } season) return;
            var episodes = await db.CatalogItems.AsNoTracking().Where(i => i.ParentId == season && i.Type == CatalogItemType.Episode)
                                   .Select(i => new { i.Id, i.Index }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var episodeIds = episodes.Select(e => e.Id).ToList();
            var links = await db.CatalogItemFiles.AsNoTracking().Where(l => episodeIds.Contains(l.CatalogItemId))
                                .Select(l => new { l.CatalogItemId, l.LibraryFileId }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var fileIds = links.Select(l => l.LibraryFileId).Distinct().ToList();
            // A file covering several episodes is never matched (its opening and ending are not one episode's).
            var multi = await db.CatalogItemFiles.AsNoTracking().Where(l => fileIds.Contains(l.LibraryFileId)).GroupBy(l => l.LibraryFileId)
                                .Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync(cancellationToken).ConfigureAwait(false);
            var assets = await (from a in db.MediaAssets.AsNoTracking()
                                join f in db.LibraryFiles.AsNoTracking() on a.LibraryFileId equals f.Id
                                where fileIds.Contains(a.LibraryFileId) && a.Kind == MediaAssetKind.Markers && a.State == MediaAssetState.Ready
                                      && a.GeneratorVersion == Version && a.FileSize == f.Size && a.FileMtime == f.Mtime && a.UrlKey != null
                                select new { a.Id, a.LibraryFileId, a.UrlKey, a.ParamsJson }).ToListAsync(cancellationToken).ConfigureAwait(false);

            // Who is matched and with whom is chosen from the rows (episode numbers); only their fingerprints are read.
            var rows = assets.Where(a => !multi.Contains(a.LibraryFileId)).Select(a =>
            {
                var episodeId = links.First(l => l.LibraryFileId == a.LibraryFileId).CatalogItemId;
                var stub = new EpisodePrint(a.LibraryFileId, episodeId, episodes.First(e => e.Id == episodeId).Index, 0, 0, [], 0, []);
                return (Stub: stub, a.Id, UrlKey: a.UrlKey!, a.ParamsJson);
            }).ToList();
            var stubs = rows.Select(r => r.Stub).ToList();
            var loaded = new Dictionary<int, EpisodePrint?>();
            EpisodePrint? Load((EpisodePrint Stub, int Id, string UrlKey, string ParamsJson) row)
            {
                if (loaded.TryGetValue(row.Stub.FileId, out var known)) return known;
                var read = Read(PrintPath(row.UrlKey));
                var print = read is { } r ? row.Stub with { Duration = r.Duration, Head = r.Head, TailFrom = r.TailFrom, Tail = r.Tail } : null;
                loaded[row.Stub.FileId] = print;
                return print;
            }
            var updated = 0;
            var targets = rows.Where(r => r.Stub.FileId == fileId || EpisodeMarkers.FromJson(r.ParamsJson) is not { Partners: >= StablePartners }).ToList();
            foreach (var row in targets)
            {
                var (assetId, parameters) = (row.Id, row.ParamsJson);
                if (Load(row) is not { } print) continue;
                var partners = EpisodeMarkers.PartnersOf(row.Stub, stubs)
                                             .Select(stub => Load(rows.First(r => r.Stub.FileId == stub.FileId)))
                                             .OfType<EpisodePrint>().ToList();
                var markers = EpisodeMarkers.Detect(print, partners);
                var root = JsonNode.Parse(string.IsNullOrWhiteSpace(parameters) ? "{}" : parameters) as JsonObject ?? new JsonObject();
                var json = EpisodeMarkers.ToJson(markers, root);
                if (json == parameters || json.Length > 4096) continue;
                updated += await db.MediaAssets.Where(a => a.Id == assetId && a.State == MediaAssetState.Ready)
                                   .ExecuteUpdateAsync(set => set.SetProperty(a => a.ParamsJson, json), cancellationToken).ConfigureAwait(false);
            }
            if (updated > 0) _logger?.LogDebug("Markers: season {Season} matched ({Updated} of {Count} episodes updated, {Read} fingerprints read)", season, updated, rows.Count, loaded.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Markers: a season could not be matched");
        }
        finally
        {
            _seasons.Release();
        }
    }

    /******************************************************************
     *  Sessions
     ******************************************************************/

    /// <summary>
    ///     The detected markers of <paramref name="file"/> in source timestamps (like its chapters), or null when it has
    ///     not been analyzed and matched in this version.
    /// </summary>
    /// <param name="db"> A context. </param>
    /// <param name="file"> The file a session plays. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<DetectedMarkers?> ForFileAsync(MediaServerDbContext db, LibraryFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(file);
        var key = ContentKey(file);
        var json = await db.MediaAssets.AsNoTracking().Where(a => a.ContentKey == key && a.State == MediaAssetState.Ready)
                           .Select(a => a.ParamsJson).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (EpisodeMarkers.FromJson(json) is not { } markers) return null;
        // Decoded from the file's start (ffmpeg's -ss 0): the source timestamp adds the container's start time.
        var start = JsonNode.Parse(json!)?["start"] is JsonValue value && value.TryGetValue<double>(out var s) && double.IsFinite(s) ? s : 0;
        return start == 0 ? markers : markers with
        {
            IntroStart = markers.IntroStart + start, IntroEnd = markers.IntroEnd + start, CreditsStart = markers.CreditsStart + start,
        };
    }

    /******************************************************************
     *  Housekeeping
     ******************************************************************/

    /// <inheritdoc/>
    public long Delete(MediaAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.UrlKey is not { } key || !IsKey(key)) return 0;
        try
        {
            var info = new FileInfo(PrintPath(key));
            if (!info.Exists) return 0;
            var length = info.Length;
            info.Delete();
            return length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Markers: a fingerprint file could not be deleted (the next sweep retries)");
            return 0;
        }
    }

    /// <inheritdoc/>
    public int Sweep(IReadOnlyCollection<MediaAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var root = Root;
        if (!Directory.Exists(root)) return 0;
        var named = new HashSet<string>(assets.Select(a => a.UrlKey).OfType<string>(), StringComparer.Ordinal);
        var deleted = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (name.Length != 2 || !name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) continue;
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                var fileName = Path.GetFileName(path);
                var orphan = fileName.EndsWith(".tmp", StringComparison.Ordinal)
                             || (fileName.EndsWith(".fp", StringComparison.Ordinal) && IsKey(fileName[..^3]) && !named.Contains(fileName[..^3]));
                if (!orphan) continue;                               // never a file this analyzer did not name
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < _options.SweepGrace) continue;
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogDebug(ex, "Markers: an orphaned fingerprint file could not be deleted");
                }
            }
        }
        return deleted;
    }

    private static bool IsKey(string? key) => key is { Length: 64 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
