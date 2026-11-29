using System.Text.RegularExpressions;
using Snacks.MediaServer.Data;
using Snacks.Services;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
///     Playable media kind by extension (adapted from the prototype's
///     <c>FileService.GetPlayableMediaKind</c>). Unlike the encoder's scan
///     (<see cref="FileService.IsVideoFile"/>), finished <c>[snacks]</c> outputs <b>are</b> playable:
///     they become versions of their source's catalog item. The extension lists are the
///     transcoder's own (<see cref="FileService.VideoExtensions"/>, <see cref="FileService.MusicExtensions"/>),
///     so both sides always agree on what is media.
/// </summary>
public static class MediaFileKinds
{
    /// <summary> The playable kind of <paramref name="path"/>, or <see langword="null"/> when it is not media. </summary>
    /// <param name="path"> File name or path (Windows- or POSIX-style). </param>
    public static LibraryFileKind? Detect(string path)
    {
        var extension = LibraryPaths.GetExtension(path);
        if (extension.Length == 0) return null;
        if (FileService.VideoExtensions.Contains(extension)) return LibraryFileKind.Video;
        if (FileService.MusicExtensions.Contains(extension)) return LibraryFileKind.Audio;
        return null;
    }

    /// <summary> Whether a library of <paramref name="libraryKind"/> indexes files of <paramref name="fileKind"/>. </summary>
    /// <param name="libraryKind"> The library's kind. </param>
    /// <param name="fileKind"> The file's detected kind. </param>
    public static bool IsAcceptedBy(LibraryKind libraryKind, LibraryFileKind fileKind)
        => libraryKind == LibraryKind.Video ? fileKind == LibraryFileKind.Video : fileKind == LibraryFileKind.Audio;
}

/// <summary>
///     Transcoder output tags in file names. The transcoder names its output
///     <c>"{basename} [snacks].{ext}"</c> (<c>TranscodingService.GetOutputPath</c>); the media
///     server strips the tag so an output classifies to the same identity as its source.
/// </summary>
public static partial class TranscoderTags
{
    /// <summary> The tag the transcoder appends to its outputs. </summary>
    public const string Snacks = "[snacks]";

    [GeneratedRegex(@"\s*\[snacks\]", RegexOptions.IgnoreCase)]
    private static partial Regex SnacksTag();

    /// <summary>
    ///     Other re-encode markers some tools leave at the end of a base name
    ///     (<c>Movie [converted]</c>, <c>Movie (converted)</c>, <c>Movie-converted</c>). A dotted
    ///     <c>.Converted</c> is left alone: in a release name it is more likely a title word.
    /// </summary>
    [GeneratedRegex(@"(?:\s*[\[(](?:converted|transcoded|re-?encoded)[\])]|[-_]converted)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OtherTranscoderSuffix();

    /// <summary> <see langword="true"/> when the file (or base) name carries the <c>[snacks]</c> tag. </summary>
    /// <param name="fileName"> File name, base name or path. </param>
    public static bool IsSnacksOutput(string fileName)
        => LibraryPaths.GetFileName(fileName).Contains(Snacks, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Removes <c>[snacks]</c> (anywhere, with its leading whitespace) and a trailing
    ///     "converted" marker from a base name (no extension). <c>"Movie (2010) [snacks]"</c> →
    ///     <c>"Movie (2010)"</c>.
    /// </summary>
    /// <param name="baseName"> File name without extension. </param>
    public static string Strip(string baseName)
    {
        var stripped = SnacksTag().Replace(baseName, "");
        stripped = OtherTranscoderSuffix().Replace(stripped, "");
        return stripped.Trim();
    }
}

/// <summary>
///     Folders and files a library scan never descends into or indexes: NAS/OS metadata and
///     recycle bins, hidden entries, AppleDouble resource forks and the transcoder's
///     <c>.snacks.bak</c> swap files. Pure name checks for the scanner.
/// </summary>
public static class LibraryIgnoreRules
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "#recycle", "#snapshot", "@Recycle", "@Recently-Snapshot", "$RECYCLE.BIN",
        "System Volume Information", "lost+found", "Plex Versions", ".AppleDouble", ".Trashes",
        ".Spotlight-V100", ".fseventsd", ".TemporaryItems",
    };

    /// <summary> <see langword="true"/> for a folder name the scanner must skip. </summary>
    /// <param name="name"> Folder name (one segment). </param>
    public static bool IsIgnoredDirectoryName(string name)
        => string.IsNullOrEmpty(name) || name[0] == '.' || IgnoredDirectories.Contains(name)
           || name.StartsWith(".Trash-", StringComparison.OrdinalIgnoreCase);

    /// <summary> <see langword="true"/> for a file name the scanner must skip even when its extension is media. </summary>
    /// <param name="fileName"> File name (one segment). </param>
    public static bool IsIgnoredFileName(string fileName)
        => string.IsNullOrEmpty(fileName) || fileName[0] == '.'
           || fileName.EndsWith(".snacks.bak", StringComparison.OrdinalIgnoreCase);
}
