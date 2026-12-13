using Snacks.Models;

namespace Snacks.Services;

/// <summary>
///     File system utilities for directory traversal, video file detection, and resilient file operations.
/// </summary>
public sealed class FileService
{
    /// <summary> Video file extensions recognized by the application (case-insensitive). </summary>
    private static readonly HashSet<string> _videoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "mp4", "ts", "wmv", "avi", "m4v", "mpeg", "mov", "3gp", "webm", "flv"
    };

    /// <summary>
    ///     Music (audio-only) file extensions recognized by the application (case-insensitive).
    ///     Excludes <c>mid</c>/<c>midi</c> (not stream-encodable in the same sense),
    ///     playlist formats (<c>m3u</c>/<c>pls</c>), <c>cue</c>, and <c>iso</c> (could
    ///     mask DVD video ISOs).
    /// </summary>
    private static readonly HashSet<string> _musicExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "m4a", "flac", "aac", "ogg", "opus", "wav",
        "wma", "alac", "ape", "aiff", "dsf", "dff", "mka", "mp2",
    };

    /// <summary>
    ///     Read-only view of the recognized video extensions (no leading dot, case-insensitive).
    ///     Shared with code that classifies files by extension without the encoder's
    ///     <c>[snacks]</c> exclusion, so both always agree on what counts as video.
    /// </summary>
    public static IReadOnlySet<string> VideoExtensions => _videoExtensions;

    /// <summary>
    ///     Read-only view of the recognized music extensions (no leading dot, case-insensitive).
    ///     See <see cref="VideoExtensions"/>.
    /// </summary>
    public static IReadOnlySet<string> MusicExtensions => _musicExtensions;

    /// <summary> Maximum number of retry attempts for file operations. </summary>
    private const int MaxRetries = 10;

    /// <summary> Base delay in milliseconds between retry attempts (multiplied by attempt number). </summary>
    private const int RetryDelayMs = 3000;

    /******************************************************************
     *  Path Access
     ******************************************************************/

    /// <summary>
    ///     Returns <see langword="true"/> when running in Electron desktop mode,
    ///     allowing access to all drive paths.
    /// </summary>
    public bool AllowAllPaths() => Environment.GetEnvironmentVariable("SNACKS_ALLOW_ALL_PATHS") == "true";

    /// <summary>
    ///     Returns <see langword="true"/> if the given directory path is either unrestricted (desktop mode)
    ///     or lies within the configured library root (container mode). Centralizes the
    ///     input-validation check used by every directory-accepting endpoint.
    /// </summary>
    /// <param name="directoryPath"> The directory path to check. </param>
    public bool IsPathAllowed(string directoryPath)
    {
        if (AllowAllPaths()) return true;
        var inputDir = GetUploadsDirectory();
        var full     = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        var root     = Path.GetFullPath(inputDir).TrimEnd(Path.DirectorySeparatorChar);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.Equals(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Returns <see langword="true"/> if the given file path lies strictly inside the allowed root.
    ///     Files must be within (not equal to) the root.
    /// </summary>
    /// <param name="filePath"> The file path to check. </param>
    public bool IsFilePathAllowed(string filePath)
    {
        if (AllowAllPaths()) return true;
        var inputDir = GetUploadsDirectory();
        var full     = Path.GetFullPath(filePath);
        var root     = Path.GetFullPath(inputDir).TrimEnd(Path.DirectorySeparatorChar);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Computes the parent path to expose to the directory-browser UI, honoring the
    ///     library-root boundary in container mode. Returns <see langword="null"/> when at the top.
    /// </summary>
    /// <param name="directoryPath"> The current directory path. </param>
    public string? GetParentPathForBrowsing(string directoryPath)
    {
        var rawParent = Path.GetDirectoryName(directoryPath);
        if (rawParent == null) return null;
        if (AllowAllPaths()) return rawParent;

        var inputDir         = GetUploadsDirectory();
        var normalizedParent = Path.GetFullPath(rawParent).TrimEnd(Path.DirectorySeparatorChar);
        var normalizedRoot   = Path.GetFullPath(inputDir).TrimEnd(Path.DirectorySeparatorChar);
        return normalizedParent.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? rawParent
            : null;
    }

    /******************************************************************
     *  Directory and File Enumeration
     ******************************************************************/

    /// <summary>
    ///     Recursively enumerates all subdirectories under <paramref name="input"/>,
    ///     including the root directory itself (appended last).
    /// </summary>
    /// <param name="input"> The root directory path to walk. </param>
    /// <param name="top">
    ///     Controls whether the root directory itself is appended to the result. Pass
    ///     <see langword="true"/> from all external call sites; the recursive calls pass
    ///     <see langword="false"/> to avoid appending intermediate directories.
    /// </param>
    /// <returns> All directories found under <paramref name="input"/>, plus the root itself. </returns>
    public List<string> RecursivelyFindDirectories(string input, bool top = true)
    {
        var dirs = new List<string>();

        try
        {
            if (!Directory.Exists(input))
                return dirs;

            dirs.AddRange(Directory.GetDirectories(input));
            int count = dirs.Count;

            for (int i = 0; i < count; i++)
                dirs.AddRange(RecursivelyFindDirectories(dirs[i], false));

            if (top)
                dirs.Add(input);
        }
        catch
        {
            // Permission-denied and access errors are non-fatal; skip inaccessible paths.
        }

        return dirs;
    }

    /// <summary> Returns all video files found in the specified directories (non-recursive, one level per directory). </summary>
    /// <param name="directories"> The list of directory paths to search. </param>
    /// <returns> All video file paths found across the specified directories. </returns>
    public List<string> GetAllVideoFiles(List<string> directories)
    {
        var videoFiles = new List<string>();

        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;

                var files = Directory.GetFiles(directory);
                videoFiles.AddRange(files.Where(IsVideoFile));
            }
            catch
            {
                // Permission-denied and access errors are non-fatal; skip inaccessible paths.
            }
        }

        return videoFiles;
    }

    /// <summary>
    ///     Returns <see langword="true"/> if the file has a recognized video extension and is not
    ///     an already-encoded <c>[snacks]</c> output file.
    /// </summary>
    /// <param name="input"> The file path to check. </param>
    public bool IsVideoFile(string input)
    {
        string ext = GetExtension(input);
        if (!_videoExtensions.Contains(ext))
            return false;

        string fileName = Path.GetFileNameWithoutExtension(input);
        if (fileName.Contains("[snacks]"))
            return false;

        return true;
    }

    /// <summary>
    ///     Returns <see langword="true"/> if the file has a recognized music extension and is not
    ///     an already-encoded <c>[snacks]</c> output file.
    /// </summary>
    /// <param name="input"> The file path to check. </param>
    public bool IsMusicFile(string input)
    {
        string ext = GetExtension(input);
        if (!_musicExtensions.Contains(ext))
            return false;

        string fileName = Path.GetFileNameWithoutExtension(input);
        if (fileName.Contains("[snacks]"))
            return false;

        return true;
    }

    /// <summary>
    ///     Returns the <see cref="MediaKind"/> for a path based on its extension,
    ///     or <see langword="null"/> if the file is neither video nor music. Skips
    ///     <c>[snacks]</c>-suffixed outputs the same way <see cref="IsVideoFile"/>
    ///     and <see cref="IsMusicFile"/> do.
    /// </summary>
    /// <param name="input"> The file path to classify. </param>
    public MediaKind? GetMediaKind(string input)
    {
        if (IsVideoFile(input)) return MediaKind.Video;
        if (IsMusicFile(input)) return MediaKind.Music;
        return null;
    }

    /// <summary> Returns all music files found in the specified directories (non-recursive, one level per directory). </summary>
    /// <param name="directories"> The list of directory paths to search. </param>
    public List<string> GetAllMusicFiles(List<string> directories)
    {
        var musicFiles = new List<string>();

        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;

                var files = Directory.GetFiles(directory);
                musicFiles.AddRange(files.Where(IsMusicFile));
            }
            catch
            {
                // Permission-denied and access errors are non-fatal; skip inaccessible paths.
            }
        }

        return musicFiles;
    }

    /// <summary>
    ///     Returns all media files (both video and music) found in the specified directories
    ///     (non-recursive, one level per directory), each tagged with its <see cref="MediaKind"/>.
    /// </summary>
    /// <param name="directories"> The list of directory paths to search. </param>
    public List<(string Path, MediaKind Kind)> GetAllMediaFiles(List<string> directories)
    {
        var mediaFiles = new List<(string, MediaKind)>();

        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;

                foreach (var file in Directory.GetFiles(directory))
                {
                    var kind = GetMediaKind(file);
                    if (kind.HasValue)
                        mediaFiles.Add((file, kind.Value));
                }
            }
            catch
            {
                // Permission-denied and access errors are non-fatal; skip inaccessible paths.
            }
        }

        return mediaFiles;
    }

    /******************************************************************
     *  Path Helpers
     ******************************************************************/

    /// <summary>One file's version for both placement and library scans. Mtime is UTC ticks.</summary>
    internal static (long Size, long Mtime)? TryStat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary> Returns the parent directory of a file path, or an empty string if none. </summary>
    /// <param name="input"> The file path. </param>
    public string GetDirectory(string input) => Path.GetDirectoryName(input) ?? "";

    /// <summary> Returns the file extension without the leading dot (e.g., "mkv"). </summary>
    /// <param name="input"> The file path. </param>
    public string GetExtension(string input) => Path.GetExtension(input).TrimStart('.');

    /// <summary> Returns the file path with the extension removed. </summary>
    /// <param name="input"> The file path. </param>
    public string RemoveExtension(string input) => Path.ChangeExtension(input, null) ?? input;

    /// <summary> Returns just the file name and extension from a full path. </summary>
    /// <param name="input"> The full file path. </param>
    public string GetFileName(string input) => Path.GetFileName(input);

    /// <summary> Ensures a directory path ends with the platform directory separator character. </summary>
    /// <param name="path"> The directory path to normalize. </param>
    /// <returns> The path with a trailing separator, or the original string if null or empty. </returns>
    public string EnsureTrailingSlash(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        return path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
    }

    /******************************************************************
     *  Working Directories
     ******************************************************************/

    /// <summary>
    ///     Returns the application working directory, creating it if needed.
    ///     Resolves from the <c>SNACKS_WORK_DIR</c> environment variable, falling back to
    ///     the same per-user data directory the rest of the app uses (Program.cs, OCR,
    ///     tessdata). The old fallback here was <c>/app/work</c>, which diverged from
    ///     everything else: on a bare-metal run, configs landed in an unwritable
    ///     <c>/app</c> while the DB and logs went to the per-user directory.
    /// </summary>
    public string GetWorkingDirectory()
    {
        var baseDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");

        if (!Directory.Exists(baseDir))
            Directory.CreateDirectory(baseDir);

        return EnsureTrailingSlash(baseDir);
    }

    /// <summary> Returns the uploads subdirectory within the working directory, creating it if needed. </summary>
    public string GetUploadsDirectory()
    {
        var uploadsDir = Path.Combine(GetWorkingDirectory(), "uploads");

        if (!Directory.Exists(uploadsDir))
            Directory.CreateDirectory(uploadsDir);

        return EnsureTrailingSlash(uploadsDir);
    }

    /******************************************************************
     *  Resilient File Operations
     ******************************************************************/

    /// <summary>
    ///     Moves a file with retry logic to handle transient NAS filesystem errors.
    ///     Creates the destination directory if it does not exist.
    ///     No-op if source and destination are the same path.
    /// </summary>
    /// <param name="input"> Source file path. </param>
    /// <param name="output"> Destination file path. </param>
    /// <param name="onRetry">
    ///     Optional async callback invoked once per retry attempt with the formatted retry message.
    ///     When supplied, retry messages are routed here instead of the persistent operations log
    ///     so callers (e.g. the placement step in TranscodingService) can surface them in the work-item log.
    /// </param>
    public async Task FileMoveAsync(string input, string output, Func<string, Task>? onRetry = null)
    {
        if (input.Equals(output, StringComparison.OrdinalIgnoreCase))
            return;

        var outputDir = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
            Directory.CreateDirectory(outputDir);

        await RetryAsync(() =>
        {
            if (File.Exists(output))
                File.Delete(output);

            File.Move(input, output);
            return Task.CompletedTask;
        }, $"Move {Path.GetFileName(input)} -> {Path.GetFileName(output)}", onRetry);
    }

    /// <summary>
    ///     Deletes a file with retry logic to handle transient NAS filesystem errors.
    ///     No-op if the file does not exist.
    /// </summary>
    /// <param name="path"> The path of the file to delete. </param>
    /// <param name="onRetry">
    ///     Optional async callback invoked once per retry attempt with the formatted retry message.
    ///     When supplied, retry messages are routed here instead of the persistent operations log
    ///     so callers (e.g. the placement step in TranscodingService) can surface them in the work-item log.
    /// </param>
    public async Task FileDeleteAsync(string path, Func<string, Task>? onRetry = null)
    {
        if (!File.Exists(path))
            return;

        await RetryAsync(() =>
        {
            File.Delete(path);
            return Task.CompletedTask;
        }, $"Delete {Path.GetFileName(path)}", onRetry);
    }

    /// <summary>
    ///     Retries a file operation up to <see cref="MaxRetries"/> times with linearly increasing delays.
    ///     Catches <see cref="IOException"/> and <see cref="UnauthorizedAccessException"/> for resilience
    ///     against NAS filesystem delays and file locks.
    /// </summary>
    /// <param name="operation">The file operation to execute.</param>
    /// <param name="description">Human-readable description for logging retry attempts.</param>
    /// <param name="onRetry">
    ///     Optional async callback invoked once per retry attempt with the formatted retry message.
    ///     When supplied, retry messages are routed here instead of the persistent operations log.
    /// </param>
    private async Task RetryAsync(Func<Task> operation, string description, Func<string, Task>? onRetry = null)
    {
        for (int attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (IOException ex) when (attempt < MaxRetries)
            {
                await EmitRetryAsync($"File operation retry {attempt}/{MaxRetries} [{FormatExceptionTag(ex)}]: {description}", onRetry);
                await Task.Delay(RetryDelayMs * attempt);
            }
            catch (UnauthorizedAccessException ex) when (attempt < MaxRetries)
            {
                await EmitRetryAsync($"File operation retry {attempt}/{MaxRetries} [{FormatExceptionTag(ex)}]: {description}", onRetry);
                await Task.Delay(RetryDelayMs * attempt);
            }
        }
    }

    private static async Task EmitRetryAsync(string message, Func<string, Task>? onRetry)
    {
        if (onRetry != null)
        {
            try { await onRetry(message); }
            catch { Log.Information(message); }
        }
        else
        {
            Log.Information(message);
        }
    }

    private static string FormatExceptionTag(Exception ex)
    {
        // HResult on Windows IOExceptions is 0x8007XXXX where XXXX is the Win32 error code.
        // The sharing-violation case (ERROR_SHARING_VIOLATION, 0x20) is what we most want to identify;
        // ERROR_LOCK_VIOLATION (0x21) and ERROR_ACCESS_DENIED (0x05) are the other common ones.
        string label = (ex.HResult & 0xFFFF) switch
        {
            0x0020 => " sharing-violation",
            0x0021 => " lock-violation",
            0x0005 => " access-denied",
            _      => "",
        };
        return $"{ex.GetType().Name} 0x{ex.HResult:X8}{label}";
    }
}
