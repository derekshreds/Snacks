using System.IO.Hashing;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Library.Cataloging;

/******************************************************************
 *  Content fingerprint
 ******************************************************************/

/// <summary>
///     xxHash64 over the file size (8 bytes, little-endian) + the first 64 KiB + the last 64 KiB
///     (no overlap for small files), stored as a signed 64-bit value. Cheap enough for every new or
///     changed file; recognises moves and renames.
/// </summary>
public static class FileFingerprint
{
    /// <summary> Bytes hashed at each end of the file. </summary>
    public const int EdgeBytes = 64 * 1024;

    /// <summary> Computes the fingerprint, or <see langword="null"/> when the file cannot be read. </summary>
    /// <param name="path"> Absolute file path. </param>
    public static long? TryCompute(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
            return Compute(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary> Computes the fingerprint of a seekable stream (position is moved). </summary>
    /// <param name="stream"> A readable, seekable stream. </param>
    public static long Compute(System.IO.Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var size = stream.Length;
        var hash = new XxHash64();
        Span<byte> sizeBytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(sizeBytes, size);
        hash.Append(sizeBytes);

        var head = (int)Math.Min(EdgeBytes, size);
        var buffer = new byte[EdgeBytes];
        stream.Position = 0;
        ReadExactly(stream, buffer, head);
        hash.Append(buffer.AsSpan(0, head));

        var tail = (int)Math.Min(EdgeBytes, size - head);
        if (tail > 0)
        {
            stream.Position = size - tail;
            ReadExactly(stream, buffer, tail);
            hash.Append(buffer.AsSpan(0, tail));
        }
        return unchecked((long)hash.GetCurrentHashAsUInt64());
    }

    private static void ReadExactly(System.IO.Stream stream, byte[] buffer, int count)
    {
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }
}

/******************************************************************
 *  Badges (CatalogItem.BadgesMask)
 ******************************************************************/

/// <summary> Bits of <c>CatalogItem.BadgesMask</c> (API <c>badges</c>: 4K, HD, SD, HDR10, HDR10+, HLG, DV, 5.1, 7.1, Atmos). </summary>
[Flags]
public enum CatalogBadges
{
    /// <summary> No badge. </summary>
    None = 0,

    /// <summary> 4K (≥ 3200 wide or ≥ 1800 high). </summary>
    FourK = 1 << 0,

    /// <summary> HD (≥ 1200 wide or ≥ 700 high). </summary>
    Hd = 1 << 1,

    /// <summary> SD video. </summary>
    Sd = 1 << 2,

    /// <summary> HDR10. </summary>
    Hdr10 = 1 << 3,

    /// <summary> HDR10+. </summary>
    Hdr10Plus = 1 << 4,

    /// <summary> HLG. </summary>
    Hlg = 1 << 5,

    /// <summary> Dolby Vision. </summary>
    DolbyVision = 1 << 6,

    /// <summary> 5.1 audio (6 channels). </summary>
    Surround51 = 1 << 7,

    /// <summary> 7.1 audio (8+ channels). </summary>
    Surround71 = 1 << 8,

    /// <summary> Dolby Atmos (E-AC-3 JOC / TrueHD Atmos profile). </summary>
    Atmos = 1 << 9,
}

/******************************************************************
 *  Version preference
 ******************************************************************/

/// <summary> The facts of one version that the default-version rule looks at. </summary>
/// <param name="FileId"> <c>LibraryFile.Id</c>. </param>
/// <param name="Width"> Width in pixels. </param>
/// <param name="Height"> Height in pixels. </param>
/// <param name="HdrFormat"> HDR format. </param>
/// <param name="Bitrate"> Overall bitrate. </param>
/// <param name="IsStackedPart"> One part of a stacked title. </param>
/// <param name="IsAvailable"> Present on disk and in at least one library. </param>
public sealed record VersionFacts(int FileId, int? Width, int? Height, HdrFormat HdrFormat, long? Bitrate, bool IsStackedPart, bool IsAvailable);

/// <summary>
///     The version order, pure and reusable (the playback fallback "highest resolution ≤ client
///     max" ranks with the same comparer): non-stacked first, then resolution (pixel count), then HDR,
///     then bitrate, then the lower file id (deterministic).
/// </summary>
public static class VersionPreference
{
    /// <summary> Orders better versions first. </summary>
    public static IComparer<VersionFacts> BestFirst { get; } = Comparer<VersionFacts>.Create(Compare);

    /// <summary> Negative when <paramref name="a"/> is preferred over <paramref name="b"/>. </summary>
    public static int Compare(VersionFacts? a, VersionFacts? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return 1;
        if (b is null) return -1;
        var c = a.IsStackedPart.CompareTo(b.IsStackedPart);                       // false (non-stacked) first
        if (c != 0) return c;
        c = Pixels(b).CompareTo(Pixels(a));
        if (c != 0) return c;
        c = HdrRank(b.HdrFormat).CompareTo(HdrRank(a.HdrFormat));
        if (c != 0) return c;
        c = (b.Bitrate ?? 0).CompareTo(a.Bitrate ?? 0);
        if (c != 0) return c;
        return a.FileId.CompareTo(b.FileId);
    }

    /// <summary> The default version: the best available one; <see langword="null"/> when none is available. </summary>
    public static VersionFacts? ChooseDefault(IEnumerable<VersionFacts> versions)
        => versions.Where(v => v.IsAvailable).OrderBy(v => v, BestFirst).FirstOrDefault();

    /// <summary> Rank of an HDR format (any HDR beats SDR; DV &gt; HDR10+ &gt; HDR10 &gt; HLG). </summary>
    public static int HdrRank(HdrFormat format) => format switch
    {
        HdrFormat.DolbyVision => 4,
        HdrFormat.Hdr10Plus   => 3,
        HdrFormat.Hdr10       => 2,
        HdrFormat.Hlg         => 1,
        _                     => 0,
    };

    private static long Pixels(VersionFacts v) => (long)(v.Width ?? 0) * (v.Height ?? 0);

    /// <summary> Badges of one version from its stored facts. </summary>
    /// <param name="width"> Width. </param>
    /// <param name="height"> Height. </param>
    /// <param name="hdr"> HDR format. </param>
    /// <param name="audioStreamsJson"> <c>LibraryFile.AudioStreamsJson</c>. </param>
    public static CatalogBadges BadgesFor(int? width, int? height, HdrFormat hdr, string? audioStreamsJson)
    {
        var badges = CatalogBadges.None;
        if (width is > 0 || height is > 0)
        {
            int w = width ?? 0, h = height ?? 0;
            badges |= w >= 3200 || h >= 1800 ? CatalogBadges.FourK
                    : w >= 1200 || h >= 700  ? CatalogBadges.Hd
                    : CatalogBadges.Sd;
        }
        badges |= hdr switch
        {
            HdrFormat.Hdr10       => CatalogBadges.Hdr10,
            HdrFormat.Hdr10Plus   => CatalogBadges.Hdr10Plus,
            HdrFormat.Hlg         => CatalogBadges.Hlg,
            HdrFormat.DolbyVision => CatalogBadges.DolbyVision,
            _                     => CatalogBadges.None,
        };

        var audio = StoredJson.DeserializeList<StoredAudioStream>(audioStreamsJson);
        if (audio.Count > 0)
        {
            var main = audio.FirstOrDefault(a => a.Default) ?? audio[0];
            var channels = audio.Max(a => a.Channels);
            if (channels >= 8) badges |= CatalogBadges.Surround71;
            else if (channels >= 6) badges |= CatalogBadges.Surround51;
            if (audio.Any(a => a.Profile?.Contains("Atmos", StringComparison.OrdinalIgnoreCase) == true)
                || main.Title?.Contains("Atmos", StringComparison.OrdinalIgnoreCase) == true)
                badges |= CatalogBadges.Atmos;
        }
        return badges;
    }
}
