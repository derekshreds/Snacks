using System.Text.Json;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.Scanning;

/// <summary> Library folder lists (<c>Library.FoldersJson</c>) and path containment, by <see cref="PathKeys"/>. </summary>
public static class LibraryFolders
{
    /// <summary> Parses <c>FoldersJson</c>; malformed input yields an empty list. </summary>
    public static IReadOnlyList<string> Parse(string? foldersJson)
    {
        if (string.IsNullOrWhiteSpace(foldersJson)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(foldersJson) ?? [])
                   .Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary> Serializes a folder list for <c>FoldersJson</c>. </summary>
    public static string Serialize(IEnumerable<string> folders) => JsonSerializer.Serialize(folders.ToList());

    /// <summary> Whether <paramref name="path"/> is <paramref name="folder"/> or lies below it (segment-aware, normalized). </summary>
    public static bool Contains(string folder, string path)
    {
        var separator = LibraryPaths.IsWindowsStyle(folder) ? '\\' : '/';
        var root = PathKeys.Create(folder).TrimEnd('/', '\\');
        var key  = PathKeys.Create(path);
        return key.Length > root.Length
            ? key.StartsWith(root, StringComparison.Ordinal) && (key[root.Length] == separator || key[root.Length] == '/' || key[root.Length] == '\\')
            : string.Equals(key.TrimEnd('/', '\\'), root, StringComparison.Ordinal);
    }

    /// <summary> The first folder of <paramref name="folders"/> containing <paramref name="path"/>. </summary>
    public static string? RootOf(IReadOnlyList<string> folders, string path) => folders.FirstOrDefault(f => Contains(f, path));
}

/// <summary> A media file found on disk. </summary>
/// <param name="Path"> Absolute path as enumerated. </param>
/// <param name="PathKey"> <see cref="PathKeys.Create(string)"/> of the path. </param>
/// <param name="Directory"> Parent directory. </param>
/// <param name="FileName"> File name. </param>
/// <param name="Size"> Size in bytes. </param>
/// <param name="Mtime"> Last-write time, UTC ticks. </param>
/// <param name="Kind"> Media kind from the extension. </param>
public sealed record SeenFile(string Path, string PathKey, string Directory, string FileName, long Size, long Mtime, LibraryFileKind Kind);

/// <summary> Output of one enumeration. </summary>
public sealed class EnumerationResult
{
    /// <summary> Media files accepted by the library kind. </summary>
    public List<SeenFile> Files { get; } = new();

    /// <summary> Every file name per directory holding at least one video (sidecar discovery). </summary>
    public Dictionary<string, List<string>> Listings { get; } = new(StringComparer.Ordinal);

    /// <summary> Folders whose listing failed (their files are never marked missing). </summary>
    public List<(string Folder, string Error)> FailedFolders { get; } = new();

    /// <summary> Roots that are absent, empty or outside the allowed paths (nothing under them is marked missing). </summary>
    public List<(string Root, string Reason)> UnavailableRoots { get; } = new();

    /// <summary>
    ///     Folders below a root that listed no entry at all. An unmounted share mounted inside a library folder
    ///     lists as an empty directory; the scanner protects indexed files that lay in sub-folders of one, while files directly in an emptied folder (a deleted movie) still go missing.
    /// </summary>
    public List<string> EmptyFolders { get; } = new();

    /// <summary> Whether <paramref name="path"/> lies under a failed folder or an unavailable root. </summary>
    public bool IsProtected(string path)
        => FailedFolders.Any(f => LibraryFolders.Contains(f.Folder, path)) || UnavailableRoots.Any(r => LibraryFolders.Contains(r.Root, path));
}

/// <summary>
///     Walks library folders: manual recursion so each folder's failure is captured on its
///     own; reparse points (symlinked/junction directories) are skipped, which also rules out loops;
///     NAS/OS metadata folders, hidden entries and transcoder backups are ignored
///     (<see cref="LibraryIgnoreRules"/>); roots outside the transcoder's allowed paths
///     (<c>FileService.IsPathAllowed</c>) are refused.
/// </summary>
public static class LibraryEnumerator
{
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories    = false,
        IgnoreInaccessible       = false,
        AttributesToSkip         = 0,
        ReturnSpecialDirectories = false,
    };

    /// <summary> Enumerates <paramref name="roots"/> for files a <paramref name="kind"/> library accepts. </summary>
    /// <param name="roots"> Folders to walk. </param>
    /// <param name="kind"> Library kind (filters media kinds). </param>
    /// <param name="isAllowed"> The transcoder's path allowlist check. </param>
    /// <param name="cancellationToken"> Cancels the walk. </param>
    public static EnumerationResult Enumerate(IReadOnlyList<string> roots, LibraryKind kind, Func<string, bool> isAllowed,
                                              CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(isAllowed);
        var result = new EnumerationResult();
        foreach (var root in roots)
        {
            bool allowed;
            try { allowed = isAllowed(root); }
            catch (Exception) { allowed = false; }
            if (!allowed)
            {
                result.UnavailableRoots.Add((root, "outside the allowed library paths"));
                continue;
            }
            if (!Directory.Exists(root))
            {
                result.UnavailableRoots.Add((root, "folder not found (offline or unmounted?)"));
                continue;
            }

            var stack = new Stack<string>();
            stack.Push(root);
            var isRoot = true;
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = stack.Pop();
                List<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Options).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    result.FailedFolders.Add((folder, ex.Message));
                    isRoot = false;
                    continue;
                }

                if (entries.Count == 0)
                {
                    if (isRoot) result.UnavailableRoots.Add((root, "folder is empty (offline or unmounted?)"));
                    else result.EmptyFolders.Add(folder);
                    isRoot = false;
                    continue;
                }
                isRoot = false;

                List<string>? names = null;
                var hasVideo = false;
                string? listingKey = null;
                foreach (var entry in entries)
                {
                    try
                    {
                        if (entry is DirectoryInfo directory)
                        {
                            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (LibraryIgnoreRules.IsIgnoredDirectoryName(directory.Name)) continue;
                            stack.Push(directory.FullName);
                            continue;
                        }
                        if (entry is not FileInfo file) continue;
                        if (LibraryIgnoreRules.IsIgnoredFileName(file.Name)) continue;
                        // Sidecar candidates (subtitles) are regular files only: a symbolic link could point outside the
                        // library, and its content would be served to every profile that can see the title. (A linked video
                        // stays listed: its own regular sidecars are still assigned to it.)
                        var linked = (file.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (kind == LibraryKind.Video && (!linked || MediaFileKinds.Detect(file.FullName) != null)) (names ??= new List<string>()).Add(file.Name);

                        var fileKind = MediaFileKinds.Detect(file.FullName);
                        if (fileKind == null || !MediaFileKinds.IsAcceptedBy(kind, fileKind.Value)) continue;
                        var size  = file.Length;
                        var mtime = file.LastWriteTimeUtc.Ticks;
                        var directoryName = file.DirectoryName ?? folder;
                        result.Files.Add(new SeenFile(file.FullName, PathKeys.Create(file.FullName), directoryName, file.Name, size, mtime, fileKind.Value));
                        if (fileKind == LibraryFileKind.Video)
                        {
                            hasVideo = true;
                            listingKey = directoryName;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Vanished or unreadable between listing and stat: skip it this scan.
                    }
                }
                if (hasVideo && names != null && listingKey != null) result.Listings[listingKey] = names;
            }
        }
        return result;
    }

    /// <summary> Most image files <see cref="ListMusicFolderImages"/> returns. </summary>
    public const int MaxMusicFolderImages = 256;

    /// <summary>
    ///     Image files (<c>.jpg</c>, <c>.jpeg</c>, <c>.png</c>, <c>.webp</c>) a music disc root holds for cover art: the
    ///     root's own and those of its disc sub-folders (<c>CD1</c>, <c>Disc 2</c>, …), as absolute paths — the
    ///     <c>folderFiles</c> of <see cref="MusicFolderClassifier.ClassifyMusicFolder"/>. One listing of one folder (plus
    ///     its disc folders), called outside the write gate right before the folder is classified: classification runs
    ///     after probing, often in a later run than the scan, so a scan-time listing would be stale or gone. Ignored and
    ///     hidden names and symbolic links (files and folders) are skipped, at most <see cref="MaxMusicFolderImages"/>
    ///     paths are returned, and an unreadable folder yields what was read (never throws).
    /// </summary>
    /// <param name="discRoot"> The disc root (<see cref="MusicFolderClassifier.GetDiscRoot"/>). </param>
    public static IReadOnlyList<string> ListMusicFolderImages(string discRoot)
    {
        var images = new List<string>();
        if (string.IsNullOrWhiteSpace(discRoot)) return images;
        var discFolders = new List<string>();
        Collect(discRoot, discFolders);
        foreach (var folder in discFolders.Order(StringComparer.Ordinal).Take(32))
            Collect(folder, null);
        return images;

        void Collect(string folder, List<string>? subFolders)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Options))
                {
                    if (images.Count >= MaxMusicFolderImages) return;
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (entry is DirectoryInfo directory)
                    {
                        if (subFolders != null && !LibraryIgnoreRules.IsIgnoredDirectoryName(directory.Name)
                            && MusicFolderClassifier.TryParseDiscFolder(directory.Name, out _))
                            subFolders.Add(directory.FullName);
                        continue;
                    }
                    if (entry is FileInfo file && !LibraryIgnoreRules.IsIgnoredFileName(file.Name)
                        && LibraryPaths.GetExtension(file.Name).ToLowerInvariant() is "jpg" or "jpeg" or "png" or "webp")
                        images.Add(file.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Unreadable folder: the album keeps its embedded picture candidates.
            }
        }
    }

    /// <summary> Whether a root exists and is not empty (an unmounted share is neither), in constant time. </summary>
    public static bool IsReachable(string root)
    {
        try
        {
            return Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary> Stats one file; <see langword="null"/> when it does not exist or cannot be read. </summary>
    public static (long Size, long Mtime)? Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
