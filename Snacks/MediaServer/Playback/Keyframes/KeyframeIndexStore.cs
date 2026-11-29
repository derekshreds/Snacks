using System.Globalization;
using System.Text.Json;
using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary>
///     Persists keyframe indexes under <c>{metadataPath}/keyframes/{fileId % 256:x2}/{fileId}-{size}-{mtime}.json</c>:
///     keyed by the file version, so a replaced or re-encoded file never reuses an old index. Writes are atomic
///     (temporary file + rename); writing a new version deletes the file's older versions.
/// </summary>
public sealed class KeyframeIndexStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary> Creates a store rooted at <paramref name="metadataPath"/>. </summary>
    /// <param name="metadataPath"> The media server's persistent metadata directory. </param>
    public KeyframeIndexStore(string metadataPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(metadataPath);
        Root = Path.Combine(metadataPath, "keyframes");
    }

    /// <summary> The store's directory. </summary>
    public string Root { get; }

    /// <summary> File path of <paramref name="version"/>'s index. </summary>
    /// <param name="version"> The file version. </param>
    public string PathOf(SourceVersion version)
        => Path.Combine(Root, (version.FileId & 0xFF).ToString("x2", CultureInfo.InvariantCulture), version + ".json");

    /// <summary> Loads the index of <paramref name="version"/>; <see langword="null"/> when absent, unreadable or for another version. </summary>
    /// <param name="version"> The file version. </param>
    /// <param name="cancellationToken"> Cancels the read. </param>
    public async Task<KeyframeIndex?> LoadAsync(SourceVersion version, CancellationToken cancellationToken)
    {
        var path = PathOf(version);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var index = await JsonSerializer.DeserializeAsync<KeyframeIndex>(stream, Json, cancellationToken).ConfigureAwait(false);
            return index != null && index.Version == version && index.IsWellFormed() ? index : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary> Saves <paramref name="index"/> atomically and removes older versions of the same file. </summary>
    /// <param name="index"> The index. </param>
    /// <param name="cancellationToken"> Cancels the write. </param>
    public async Task SaveAsync(KeyframeIndex index, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        var path = PathOf(index.Version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await DirectorySegmentSink.WriteAtomicallyAsync(path,
            (stream, ct) => JsonSerializer.SerializeAsync(stream, index, Json, ct), cancellationToken).ConfigureAwait(false);
        foreach (var stale in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, index.FileId.ToString(CultureInfo.InvariantCulture) + "-*.json"))
        {
            if (string.Equals(stale, path, StringComparison.Ordinal)) continue;
            try { File.Delete(stale); } catch { /* best effort */ }
        }
    }

    /// <summary> Deletes every stored version of <paramref name="fileId"/>. </summary>
    /// <param name="fileId"> <c>LibraryFile.Id</c>. </param>
    public void Delete(int fileId)
    {
        var directory = Path.Combine(Root, (fileId & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, fileId.ToString(CultureInfo.InvariantCulture) + "-*.json"))
            try { File.Delete(file); } catch { /* best effort */ }
    }
}
