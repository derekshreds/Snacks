using System.Text;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     Pure path-string helpers for the library classifiers. They never touch the file system and
///     behave identically on every host: a Windows-style path (<c>C:\…</c>, <c>\\server\share\…</c>)
///     is split on both separators even when the server runs on Linux or macOS (a library scanned
///     from a mapped share, a test table), while a POSIX path is split on <c>/</c> only.
/// </summary>
public static partial class LibraryPaths
{
    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DriveRoot();

    /******************************************************************
     *  Splitting
     ******************************************************************/

    /// <summary>
    ///     <see langword="true"/> for a drive-letter or UNC path, or for a path that uses
    ///     backslashes and no forward slashes. Such paths are split on both separators.
    /// </summary>
    /// <param name="path"> The path to inspect. </param>
    public static bool IsWindowsStyle(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (DriveRoot().IsMatch(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return path.Contains('\\') && !path.Contains('/');
    }

    /// <summary>
    ///     Splits a path into its non-empty segments (drive letter kept as the first segment,
    ///     e.g. <c>C:</c>). Empty and <c>.</c> segments are dropped.
    /// </summary>
    /// <param name="path"> Absolute or relative path. </param>
    public static IReadOnlyList<string> Split(string path)
    {
        if (string.IsNullOrEmpty(path)) return [];
        var separators = IsWindowsStyle(path) ? new[] { '/', '\\' } : new[] { '/' };
        return path.Split(separators, StringSplitOptions.RemoveEmptyEntries)
                   .Where(segment => segment != ".")
                   .ToArray();
    }

    /// <summary> Last segment of <paramref name="path"/> (the file name), or <c>""</c>. </summary>
    /// <param name="path"> The path. </param>
    public static string GetFileName(string path)
    {
        var segments = Split(path);
        return segments.Count == 0 ? "" : segments[^1];
    }

    /// <summary>
    ///     Directory part of <paramref name="path"/> exactly as written (everything before the
    ///     last separator), or <c>""</c> when there is none.
    /// </summary>
    /// <param name="path"> The path. </param>
    public static string GetDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var windows = IsWindowsStyle(path);
        var trimmed = path.TrimEnd('/', windows ? '\\' : '/');
        var index = windows ? trimmed.LastIndexOfAny(['/', '\\']) : trimmed.LastIndexOf('/');
        if (index < 0) return "";
        if (index == 0) return trimmed[..1];
        // "C:\file.mkv" → "C:\" (not the drive-relative "C:").
        if (windows && index == 2 && trimmed[1] == ':') return trimmed[..3];
        return trimmed[..index];
    }

    /// <summary> File name without its last extension (<c>"Movie.2010.mkv"</c> → <c>"Movie.2010"</c>). </summary>
    /// <param name="fileName"> A file name (not a path). </param>
    public static string GetFileNameWithoutExtension(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot <= 0 ? fileName : fileName[..dot];
    }

    /// <summary> Last extension without the dot, lower-cased (<c>"MKV"</c> → <c>"mkv"</c>), or <c>""</c>. </summary>
    /// <param name="fileName"> A file name or path. </param>
    public static string GetExtension(string fileName)
    {
        var name = GetFileName(fileName);
        var dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..].ToLowerInvariant();
    }

    /******************************************************************
     *  Library roots
     ******************************************************************/

    /// <summary>
    ///     Locates <paramref name="path"/> under the deepest library root that contains it.
    ///     Segments are compared NFC-normalized and case-insensitively, segment by segment, so
    ///     <c>/media/movies2/x.mkv</c> is never "under" <c>/media/movies</c>.
    /// </summary>
    /// <param name="path"> Absolute file path. </param>
    /// <param name="roots"> The library's root folders. </param>
    /// <returns>
    ///     The root and the folder segments between the root and the file. When no root
    ///     contains the path, <see cref="LibraryRelativePath.Root"/> is <see langword="null"/> and
    ///     every parent folder counts as nested.
    /// </returns>
    public static LibraryRelativePath Relativize(string path, IReadOnlyList<string>? roots)
    {
        var segments = Split(path);
        var fileName = segments.Count == 0 ? "" : segments[^1];
        var folders = segments.Count <= 1 ? [] : segments.Take(segments.Count - 1).ToArray();

        string? bestRoot = null;
        var bestDepth = -1;
        foreach (var root in roots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var rootSegments = Split(root);
            if (rootSegments.Count == 0 || rootSegments.Count > folders.Length || rootSegments.Count <= bestDepth) continue;
            var matches = true;
            for (var i = 0; i < rootSegments.Count && matches; i++)
                matches = SegmentEquals(rootSegments[i], folders[i]);
            if (!matches) continue;
            bestRoot = root;
            bestDepth = rootSegments.Count;
        }

        // A path can only be anchored at a filesystem root ("/") with zero root segments, which we
        // never accept as a library root; without a root, all parent folders count as nested.
        var relative = bestDepth < 0 ? folders : folders.Skip(bestDepth).ToArray();
        return new LibraryRelativePath(bestRoot, relative, fileName, GetDirectory(path));
    }

    /// <summary> Segment equality used for root matching: NFC + ordinal ignore-case. </summary>
    /// <param name="left"> First segment. </param>
    /// <param name="right"> Second segment. </param>
    public static bool SegmentEquals(string left, string right)
        => string.Equals(left.Normalize(NormalizationForm.FormC), right.Normalize(NormalizationForm.FormC),
                         StringComparison.OrdinalIgnoreCase);
}

/// <summary>
///     A file path located under a library root (<see cref="LibraryPaths.Relativize"/>).
/// </summary>
/// <param name="Root"> The matching library root as configured, or <see langword="null"/> when none contains the file. </param>
/// <param name="Folders"> Folder names between the root and the file (empty = directly under the root). </param>
/// <param name="FileName"> The file name with extension. </param>
/// <param name="Directory"> The file's parent directory as written in the input path. </param>
public sealed record LibraryRelativePath(string? Root, IReadOnlyList<string> Folders, string FileName, string Directory)
{
    /// <summary> <see langword="true"/> when the file sits directly in a library root. </summary>
    public bool IsDirectlyUnderRoot => Root != null && Folders.Count == 0;

    /// <summary> Name of the file's parent folder, or <see langword="null"/> when it is the root (or unknown). </summary>
    public string? ParentFolderName => Folders.Count == 0 ? null : Folders[^1];

    /// <summary>
    ///     Absolute path of the folder <paramref name="levelsUp"/> above the file (1 = parent),
    ///     built by trimming segments off <see cref="Directory"/>; <see langword="null"/> when that
    ///     folder would be at or above the library root.
    /// </summary>
    /// <param name="levelsUp"> 1 = parent folder, 2 = grandparent, … </param>
    public string? FolderPath(int levelsUp)
    {
        if (levelsUp < 1 || levelsUp > Folders.Count) return null;
        var path = Directory;
        for (var i = 1; i < levelsUp; i++) path = LibraryPaths.GetDirectory(path);
        return path;
    }
}

/// <summary>
///     <see cref="Data.LibraryFile.PathKey"/> construction: the path NFC-normalized
///     and, on case-insensitive file systems (Windows, macOS), case-folded with the invariant
///     culture. Windows-style paths also normalize <c>/</c> to <c>\</c>. The unique index on
///     <c>LibraryFiles.PathKey</c> relies on every writer using this one function.
/// </summary>
public static class PathKeys
{
    /// <summary> Whether this host's file systems are treated as case-insensitive (Windows, macOS). </summary>
    public static bool DefaultCaseInsensitive { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary> Builds the key for <paramref name="path"/> using this host's case rule. </summary>
    /// <param name="path"> Absolute path as found on disk. </param>
    public static string Create(string path) => Create(path, DefaultCaseInsensitive);

    /// <summary> Builds the key for <paramref name="path"/> with an explicit case rule (deterministic in tests). </summary>
    /// <param name="path"> Absolute path as found on disk. </param>
    /// <param name="caseInsensitive"> Fold case (Windows/macOS semantics). </param>
    public static string Create(string path, bool caseInsensitive)
    {
        ArgumentNullException.ThrowIfNull(path);
        var key = path.Normalize(NormalizationForm.FormC);
        if (LibraryPaths.IsWindowsStyle(key)) key = key.Replace('/', '\\');
        return caseInsensitive ? key.ToLowerInvariant() : key;
    }
}
