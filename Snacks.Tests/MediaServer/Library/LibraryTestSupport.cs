using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/******************************************************************
 *  Library pipeline test support
 *
 *  Fake media files are small JSON documents (FakeMedia) the fake
 *  probe reads back, so scanner tests never need ffprobe. Every
 *  file carries a nonce, so two files only share a fingerprint when
 *  a test copies one onto the other.
 ******************************************************************/

/// <summary> Real media files made with ffmpeg for the probe tests (callers need <c>[FfmpegFact]</c>). </summary>
internal static class ProbeTestMedia
{
    /// <summary>
    ///     Writes a 30 s H.264/AAC Matroska with an SRT track whose last cue ends 10 hours in — its Segment Duration (and so
    ///     ffprobe's format duration) is 36 000 s, its video and audio DURATION tags 30 s. Returns the path.
    /// </summary>
    internal static string LongCueMkv(string directory)
    {
        var srt = Path.Combine(directory, "long.srt");
        File.WriteAllText(srt, "1\n00:00:02,000 --> 00:00:04,000\nFirst\n\n2\n00:00:25,000 --> 10:00:00,000\nNever ends\n\n");
        var path = Path.Combine(directory, "long-cue.mkv");
        Snacks.Tests.Pipeline.FfmpegTestSupport.Run("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=30", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=30",
                                    "-i", srt, "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-pix_fmt", "yuv420p",
                                    "-c:a", "aac", "-ac", "2", "-c:s", "srt", path);
        return path;
    }
}

/// <summary> What a fake media file "contains". </summary>
internal sealed record FakeMedia
{
    public double Duration { get; init; } = 120;
    public int? Width { get; init; } = 1920;
    public int? Height { get; init; } = 1080;
    public HdrFormat Hdr { get; init; } = HdrFormat.None;
    public long Bitrate { get; init; } = 8_000_000;
    public int Channels { get; init; } = 2;
    public MusicTrackTags? Tags { get; init; }
    public string Nonce { get; init; } = Guid.NewGuid().ToString("N");
}

/// <summary> <see cref="IMediaProbe"/> that reads <see cref="FakeMedia"/> files; can block or fail on demand. </summary>
internal sealed class FakeMediaProbe : IMediaProbe
{
    public ConcurrentQueue<string> Calls { get; } = new();

    public ConcurrentDictionary<string, string> Failures { get; } = new(StringComparer.Ordinal);

    /// <summary> When set, probes wait for it (phase-1-before-phase-2 tests). </summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary> When set, every probe goes to this (real) probe instead. </summary>
    public IMediaProbe? Delegate { get; set; }

    public async Task<MediaProbeOutcome> ProbeAsync(string path, LibraryFileKind kind, CancellationToken cancellationToken)
    {
        Calls.Enqueue(path);
        if (Delegate != null) return await Delegate.ProbeAsync(path, kind, cancellationToken);
        if (Gate != null) await Gate.Task.WaitAsync(cancellationToken);
        if (Failures.TryGetValue(path, out var error)) return MediaProbeOutcome.Failed(error);
        FakeMedia? media;
        try { media = JsonSerializer.Deserialize<FakeMedia>(await File.ReadAllTextAsync(path, cancellationToken), StoredJson.Options); }
        catch (Exception ex) when (ex is IOException or JsonException) { return MediaProbeOutcome.Failed("unreadable"); }
        if (media == null) return MediaProbeOutcome.Failed("empty");

        var audio = new StoredAudioStream { Index = 1, Codec = kind == LibraryFileKind.Audio ? "flac" : "aac", Channels = media.Channels, Default = true };
        var facts = new ProbedFacts
        {
            Container       = kind == LibraryFileKind.Audio ? "flac" : "matroska",
            DurationSeconds = media.Duration,
            Bitrate         = media.Bitrate,
            HasVideo        = kind == LibraryFileKind.Video,
            HasAudio        = true,
            AudioStreams    = [audio],
            MusicTags       = kind == LibraryFileKind.Audio ? media.Tags ?? new MusicTrackTags() : null,
        };
        if (kind == LibraryFileKind.Video)
            facts = facts with { VideoCodec = "hevc", Width = media.Width, Height = media.Height, HdrFormat = media.Hdr, BitDepth = 10 };
        return new MediaProbeOutcome(facts, null);
    }
}

/// <summary> System clock plus an adjustable offset (purge grace tests). </summary>
internal sealed class OffsetTimeProvider : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary> Counts INSERT/UPDATE/DELETE commands EF sends (zero-write assertions). </summary>
internal sealed class WriteCounter : DbCommandInterceptor
{
    public ConcurrentQueue<string> Writes { get; } = new();

    public bool Enabled { get; set; }

    private int _commands;

    /// <summary> Every command (reads included) while <see cref="Enabled"/>. </summary>
    public int Commands => Volatile.Read(ref _commands);

    public void Reset()
    {
        Writes.Clear();
        Interlocked.Exchange(ref _commands, 0);
    }

    /// <summary> When set, every command text (first 120 characters) is kept in <see cref="All"/> (diagnostics). </summary>
    public bool CaptureAll { get; set; }

    public ConcurrentQueue<string> All { get; } = new();

    private void Record(DbCommand command)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref _commands);
        if (CaptureAll) All.Enqueue(command.CommandText.Length > 120 ? command.CommandText[..120] : command.CommandText);
        var text = command.CommandText.TrimStart();
        if (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\nINSERT", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\nUPDATE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\nDELETE", StringComparison.OrdinalIgnoreCase))
            Writes.Enqueue(text.Length > 200 ? text[..200] : text);
    }

    /// <summary> When set and it returns <see langword="true"/> for a command's text, the command fails (fault injection). </summary>
    public Func<string, bool>? FailWhen { get; set; }

    private void Inject(DbCommand command)
    {
        if (FailWhen?.Invoke(command.CommandText) == true)
            throw new InvalidOperationException("Injected database failure.");
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Inject(command);
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
                                                                              InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Inject(command);
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Inject(command);
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                                                                                     InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Inject(command);
        Record(command);
        return ValueTask.FromResult(result);
    }
}

/// <summary> <see cref="IDbContextFactory{TContext}"/> over fixed options. </summary>
internal sealed class TestContextFactory(DbContextOptions<MediaServerDbContext> options) : IDbContextFactory<MediaServerDbContext>
{
    public MediaServerDbContext CreateDbContext() => new(options);
}

/// <summary>
///     The library pipeline over a temp work dir (library folders live under its <c>uploads</c> root, so the
///     transcoder's path allowlist accepts them), a migrated temp database, the fake probe and an offset clock.
///     Users of this class join <c>[Collection("EnvConfigOverrides")]</c> (it sets <c>SNACKS_WORK_DIR</c>).
/// </summary>
internal sealed class LibraryHarness : IDisposable
{
    private readonly string? _priorWorkDir;

    public LibraryHarness(Action<LibraryScanTuning>? tune = null, Action<IServiceCollection>? configure = null)
    {
        WorkDir = Directory.CreateTempSubdirectory("snacks-lib-").FullName;
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", WorkDir);
        MediaRoot = Path.Combine(WorkDir, "uploads", "media");
        Directory.CreateDirectory(MediaRoot);

        Database = new TempMediaDatabase(Writes);
        var tuning = new LibraryScanTuning { StabilityRecheckDelay = TimeSpan.FromMilliseconds(150), BatchSize = 40 };
        tune?.Invoke(tuning);

        var services = new ServiceCollection();
        services.AddSingleton<FileService>();
        services.AddSingleton<ConfigFileService>();
        services.AddSingleton<MediaServerSettingsStore>();
        services.AddSingleton<IDbContextFactory<MediaServerDbContext>>(new TestContextFactory(Database.Options));
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<IMediaProbe>(Probe);
        services.AddSingleton(tuning);
        services.AddMediaLibrary();
        configure?.Invoke(services);
        Services = services.BuildServiceProvider();
    }

    public string WorkDir { get; }

    public string MediaRoot { get; }

    public TempMediaDatabase Database { get; }

    public WriteCounter Writes { get; } = new();

    public OffsetTimeProvider Time { get; } = new();

    public FakeMediaProbe Probe { get; } = new();

    public ServiceProvider Services { get; }

    public LibraryScanner Scanner => Services.GetRequiredService<LibraryScanner>();

    public LibraryProbeService Probes => Services.GetRequiredService<LibraryProbeService>();

    public CatalogIdentityService Identity => Services.GetRequiredService<CatalogIdentityService>();

    public LibraryFileEventHandler Events => Services.GetRequiredService<LibraryFileEventHandler>();

    public MediaLibraryService Libraries => Services.GetRequiredService<MediaLibraryService>();

    public MediaServerDbContext Db() => Database.CreateContext();

    /// <summary> Absolute path under the media root. </summary>
    public string PathOf(string relative) => Path.Combine(MediaRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary> Writes a fake media file whose mtime is an hour old (past the stability window). </summary>
    public string Write(string relative, FakeMedia? media = null, TimeSpan? age = null)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(media ?? new FakeMedia(), StoredJson.Options));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - (age ?? TimeSpan.FromHours(1)));
        return path;
    }

    /// <summary> Writes a plain (non-media) file such as a sidecar subtitle. </summary>
    public string WriteText(string relative, string content = "1\n00:00:01,000 --> 00:00:02,000\nHi\n")
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary> Moves a file keeping its mtime (a rename). </summary>
    public string Move(string fromRelative, string toRelative)
    {
        var to = PathOf(toRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(PathOf(fromRelative), to);
        return to;
    }

    /// <summary> Creates a library directly (no validation, no scan request). </summary>
    public async Task<int> CreateLibraryAsync(LibraryKind kind, params string[] relativeFolders)
    {
        var folders = (relativeFolders.Length == 0 ? [""] : relativeFolders).Select(f => f.Length == 0 ? MediaRoot : PathOf(f)).ToList();
        foreach (var folder in folders) Directory.CreateDirectory(folder);
        await using var db = Db();
        var library = new LibraryEntity { Name = kind + " library", Kind = kind, FoldersJson = LibraryFolders.Serialize(folders), CreatedAt = DateTime.UtcNow };
        db.Libraries.Add(library);
        await db.SaveChangesAsync();
        return library.Id;
    }

    public Task<LibraryScanResult> ScanAsync(int libraryId, LibraryScanOptions? options = null)
        => Scanner.ScanAsync(libraryId, options);

    /// <summary> Scan, then run phase 2 to completion. </summary>
    public async Task<LibraryScanResult> ScanAndProbeAsync(int libraryId, LibraryScanOptions? options = null)
    {
        var result = await Scanner.ScanAsync(libraryId, options);
        await Probes.ProbeDueAsync(null, CancellationToken.None);
        return result;
    }

    public async Task<int> AddUserAsync(string name)
    {
        await using var db = Db();
        var user = new PlayerUser { Username = name, DisplayName = name, PasswordHash = "x", CreatedAt = DateTime.UtcNow };
        db.PlayerUsers.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    public async Task SetStateAsync(int userId, int itemId, int playCount = 1, bool completed = false, double position = 0,
                                    DateTime? lastPlayed = null, int? lastFileId = null, bool inMyList = false, DateTime? listAdded = null)
    {
        await using var db = Db();
        db.UserItemStates.Add(new UserItemState
        {
            PlayerUserId = userId, CatalogItemId = itemId, PlayCount = playCount, Completed = completed, PositionSeconds = position,
            LastPlayedAt = lastPlayed ?? DateTime.UtcNow, LastFileId = lastFileId, InMyList = inMyList,
            MyListAddedAt = inMyList ? listAdded ?? DateTime.UtcNow : null, UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    public async Task<LibraryFile> FileAsync(string relative)
    {
        var key = PathKeys.Create(PathOf(relative));
        await using var db = Db();
        return await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.PathKey == key);
    }

    public async Task<List<int>> ItemsOfFileAsync(int fileId)
    {
        await using var db = Db();
        return await db.CatalogItemFiles.AsNoTracking().Where(l => l.LibraryFileId == fileId).Select(l => l.CatalogItemId).OrderBy(i => i).ToListAsync();
    }

    public async Task<CatalogItem> ItemAsync(int id)
    {
        await using var db = Db();
        return await db.CatalogItems.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    public async Task<List<CatalogItem>> ItemsAsync(CatalogItemType type)
    {
        await using var db = Db();
        return await db.CatalogItems.AsNoTracking().Where(i => i.Type == type).OrderBy(i => i.Id).ToListAsync();
    }

    /// <summary> Runs the repair routine and returns how many rows it had to change (0 = incremental maintenance was exact). </summary>
    public async Task<int> RecomputeAllAsync()
    {
        await using var db = Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        var changes = await CatalogRollups.RecomputeAllAsync(db, DateTime.UtcNow, CancellationToken.None);
        await tx.RollbackAsync();
        return changes;
    }

    public void Dispose()
    {
        try { Services.Dispose(); } catch { /* best effort */ }
        Database.Dispose();
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        try { Directory.Delete(WorkDir, recursive: true); } catch { /* best effort */ }
    }
}
