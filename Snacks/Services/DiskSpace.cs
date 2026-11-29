namespace Snacks.Services;

/// <summary>
///     Free space of the filesystem that actually holds a directory. On Linux and macOS
///     <see cref="Path.GetPathRoot(string)"/> is always <c>/</c>, which in a container is the
///     overlay root, not the bind mount a work or temp directory lives on. So the mount whose
///     root is the longest path-prefix of the directory (on whole path segments) is the one
///     asked. Windows keeps the drive root.
/// </summary>
public static class DiskSpace
{
    /// <summary> One mounted filesystem: its mount point and how to ask its free space. </summary>
    /// <param name="RootDirectory"> The mount point, e.g. <c>/app/work</c>. </param>
    /// <param name="AvailableFreeSpace"> Asked only for the mount that is chosen; may throw. </param>
    public sealed record Mount(string RootDirectory, Func<long> AvailableFreeSpace);

    /// <summary> Free bytes on the filesystem holding <paramref name="directory"/>, or 0 when it cannot be read. </summary>
    /// <param name="directory"> The directory jobs write to. It need not exist. </param>
    public static long AvailableBytes(string directory)
        => OperatingSystem.IsWindows()
            ? DriveRootBytes(directory)
            : AvailableBytes(ResolveLinks(Path.GetFullPath(directory)), SystemMounts, PathBytes);

    /// <summary> The Unix lookup against an explicit mount table (tests inject one). </summary>
    /// <param name="directory"> An absolute path. </param>
    /// <param name="mounts"> The mount table; it may throw or list odd entries. </param>
    /// <param name="pathBytes"> Asks the filesystem holding a path directly; used when no mount answers. </param>
    internal static long AvailableBytes(string directory, Func<IEnumerable<Mount>> mounts, Func<string, long>? pathBytes = null)
    {
        // Unix paths as given: the public overload already made it absolute and followed links.
        var target = Normalize(directory);
        if (target.Length == 0) return 0;

        Mount? best = null;
        int bestLength = -1;
        try
        {
            foreach (var mount in mounts() ?? [])
            {
                string root;
                try { root = Normalize(mount?.RootDirectory); }
                catch { continue; }
                // Pseudo entries ("none", relative names) and unrelated mounts never hold the path.
                if (mount == null || root.Length == 0 || root[0] != '/' || !Contains(root, target)) continue;
                // ">=": a later entry at the same mount point shadows the earlier one.
                if (root.Length >= bestLength)
                {
                    best = mount;
                    bestLength = root.Length;
                }
            }
        }
        catch
        {
            // An unreadable mount table: fall through to the path itself.
        }

        if (best != null)
        {
            try { return best.AvailableFreeSpace(); }
            catch { /* unreadable mount (permissions, stale network share): ask the path itself */ }
        }

        if (pathBytes == null) return 0;
        try { return pathBytes(target); }
        catch { return 0; }
    }

    /// <summary> <see langword="true"/> when <paramref name="target"/> is <paramref name="root"/> or below it. </summary>
    private static bool Contains(string root, string target)
        => root == "/"
           || string.Equals(target, root, StringComparison.Ordinal)
           || target.StartsWith(root + "/", StringComparison.Ordinal);

    /// <summary> Collapses repeated separators and drops a trailing one, keeping <c>/</c> itself. </summary>
    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        while (trimmed.Contains("//", StringComparison.Ordinal)) trimmed = trimmed.Replace("//", "/", StringComparison.Ordinal);
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    /// <summary>
    ///     Follows symlinked path components, so a temp directory linked onto another disk is
    ///     matched against that disk's mount. Components that do not exist yet are kept as given.
    /// </summary>
    internal static string ResolveLinks(string fullPath)
    {
        var current = "/";
        foreach (var part in fullPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            try
            {
                if (new DirectoryInfo(next).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    next = Path.GetFullPath(target.FullName);
            }
            catch
            {
                // Unreadable or missing: keep the name as written.
            }
            current = next;
        }
        return current;
    }

    private static IEnumerable<Mount> SystemMounts()
        => DriveInfo.GetDrives().Select(drive => new Mount(drive.Name, () => drive.AvailableFreeSpace));

    /// <summary> statvfs on the path itself: on Unix a <see cref="DriveInfo"/> may name any path. </summary>
    private static long PathBytes(string path) => new DriveInfo(path).AvailableFreeSpace;

    private static long DriveRootBytes(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            return string.IsNullOrEmpty(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }
}
