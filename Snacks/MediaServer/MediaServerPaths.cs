using Microsoft.Data.Sqlite;
using Snacks.Services;

namespace Snacks.MediaServer;

/// <summary>
///     Where the media server keeps its files: the database (<c>config/mediaserver.db</c>, with the
///     player artwork-URL secret <c>config/mediaserver.artwork.key</c> beside it — see
///     <c>Api.Browse.PlayerArtworkTokens</c>), the persistent metadata store and the disposable
///     transcode cache. Paths follow the work directory (<c>SNACKS_WORK_DIR</c>) exactly like the
///     transcoder's own config files.
/// </summary>
public sealed class MediaServerPaths
{
    /// <summary> Database file name inside the config directory. </summary>
    public const string DatabaseFileName = "mediaserver.db";

    /// <summary>
    ///     Creates the resolver. The work and config directories are resolved once, here, so every
    ///     consumer of this singleton (including the database connection string) agrees on them.
    /// </summary>
    /// <param name="configFiles"> Resolves the config directory. </param>
    /// <param name="files"> Resolves the work directory. </param>
    public MediaServerPaths(ConfigFileService configFiles, FileService files)
    {
        ArgumentNullException.ThrowIfNull(configFiles);
        ArgumentNullException.ThrowIfNull(files);
        WorkDirectory = Path.TrimEndingDirectorySeparator(files.GetWorkingDirectory());
        DatabasePath  = configFiles.GetConfigPath(DatabaseFileName);
    }

    /// <summary> Work directory (no trailing separator). </summary>
    public string WorkDirectory { get; }

    /// <summary> Absolute path of <c>mediaserver.db</c>. Never opened while the media server is off. </summary>
    public string DatabasePath { get; }

    /// <summary> The config directory (holds <c>mediaserver.db</c>, the transcoder's <c>snacks.db</c> and settings). </summary>
    public string ConfigDirectory => Path.GetDirectoryName(DatabasePath)!;

    /// <summary> SQLite connection string for <see cref="DatabasePath"/>. </summary>
    public string ConnectionString => new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();

    /// <summary> Default metadata store: <c>&lt;work&gt;/config/media-metadata</c> (on the mapped config volume). </summary>
    public string DefaultMetadataPath => Path.Combine(Path.GetDirectoryName(DatabasePath)!, "media-metadata");

    /// <summary> Default transcode cache: <c>&lt;work&gt;/transcode-cache</c>. </summary>
    public string DefaultTranscodeCachePath => Path.Combine(WorkDirectory, "transcode-cache");

    /// <summary> Effective metadata path for <paramref name="settings"/>. </summary>
    /// <param name="settings"> The media server settings. </param>
    public string ResolveMetadataPath(MediaServerSettings settings)
        => Resolve(settings.MetadataPath, DefaultMetadataPath);

    /// <summary> Effective transcode cache path for <paramref name="settings"/>. </summary>
    /// <param name="settings"> The media server settings. </param>
    public string ResolveTranscodeCachePath(MediaServerSettings settings)
        => Resolve(settings.TranscodeCachePath, DefaultTranscodeCachePath);

    private string Resolve(string? configured, string fallback)
        => string.IsNullOrWhiteSpace(configured)
            ? fallback
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Trim(), WorkDirectory));
}

/// <summary> Result of checking one storage directory. </summary>
/// <param name="Path"> The absolute directory. </param>
/// <param name="Exists"> Whether the directory exists. </param>
/// <param name="Writable"> Whether a probe file could be written; <see langword="null"/> when not checked. </param>
/// <param name="Error"> Why the directory is unusable, if it is. </param>
public sealed record StorageCheck(string Path, bool Exists, bool? Writable, string? Error)
{
    /// <summary> Whether the directory can be used. </summary>
    public bool IsUsable => Exists && Writable == true;
}

/// <summary> Creates and verifies media-server storage directories. </summary>
public static class MediaServerStorage
{
    /// <summary>
    ///     Why <paramref name="cacheRoot"/> cannot be the transcode cache, or <see langword="null"/>. The cache evicts its
    ///     old files to stay within its size limit, so it must be a dedicated folder: never a
    ///     filesystem root; never the work directory, the config directory, the metadata path or a library folder, nor a
    ///     folder that contains one of them; never inside the config directory, the metadata path or a library folder; and
    ///     either empty, marked as a cache, or holding only the cache's own folders (<c>TranscodeCache.CheckRoot</c>). Being
    ///     inside the work directory is fine (that is the default).
    /// </summary>
    /// <param name="cacheRoot"> The resolved transcode cache path. </param>
    /// <param name="metadataPath"> The resolved metadata path. </param>
    /// <param name="workDirectory"> The work directory. </param>
    /// <param name="configDirectory"> The config directory. </param>
    /// <param name="libraryFolders"> Folders of the media libraries. </param>
    public static string? TranscodeCacheProblem(string cacheRoot, string metadataPath, string workDirectory, string configDirectory, IEnumerable<string> libraryFolders)
    {
        ArgumentNullException.ThrowIfNull(libraryFolders);
        string cache;
        try { cache = Normalize(cacheRoot); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return $"{cacheRoot} is not a valid path: {ex.Message}"; }
        var protectedFolders = new List<(string Label, string Path, bool InsideAllowed)>
        {
            ("the work folder", workDirectory, true),
            ("the config folder", configDirectory, false),
            ("the metadata folder", metadataPath, false),
        };
        protectedFolders.AddRange(libraryFolders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => ("a library folder", f, false)));
        foreach (var (label, folder, insideAllowed) in protectedFolders)
        {
            string other;
            try { other = Normalize(folder); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (Contains(cache, other)) return $"{cache} is or contains {label} ({other}); choose a dedicated folder for the transcode cache.";
            if (!insideAllowed && Contains(other, cache)) return $"{cache} is inside {label} ({other}); choose a dedicated folder for the transcode cache.";
        }
        return Playback.Engine.TranscodeCache.CheckRoot(cache);

        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        // Whether `outer` equals `inner` or is one of its ancestors (case-insensitive where the filesystem usually is).
        static bool Contains(string outer, string inner)
        {
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(outer, inner, comparison)) return true;
            var prefix = outer.EndsWith(Path.DirectorySeparatorChar) ? outer : outer + Path.DirectorySeparatorChar;
            return inner.StartsWith(prefix, comparison);
        }
    }

    /// <summary>
    ///     Creates <paramref name="path"/> if needed and proves it is writable by creating and
    ///     deleting a probe file. Never throws.
    /// </summary>
    /// <param name="path"> Absolute directory path. </param>
    public static StorageCheck Prepare(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex)
        {
            return new StorageCheck(path, Directory.Exists(path), false, $"Cannot create {path}: {ex.Message}");
        }
        return ProbeWrite(path);
    }

    /// <summary>
    ///     Reports on <paramref name="path"/> without creating it: writability is probed only when
    ///     the directory already exists. Never throws.
    /// </summary>
    /// <param name="path"> Absolute directory path. </param>
    public static StorageCheck Inspect(string path)
        => Directory.Exists(path) ? ProbeWrite(path) : new StorageCheck(path, false, null, null);

    private static StorageCheck ProbeWrite(string path)
    {
        var probe = System.IO.Path.Combine(path, $".snacks-write-test-{Guid.NewGuid():N}");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return new StorageCheck(path, true, true, null);
        }
        catch (Exception ex)
        {
            return new StorageCheck(path, true, false, $"{path} is not writable: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { /* best effort */ }
        }
    }
}
