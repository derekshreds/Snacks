using System.Globalization;

namespace Snacks.Services.Updates;

/// <summary>
///     A <c>major.minor.patch</c> version as Snacks tags its releases (<c>v3.1.0</c>), compared numerically so
///     <c>2.20.1</c> sorts after <c>2.9.0</c>. A pre-release suffix (<c>3.1.0-beta.1</c>) sorts before the release itself;
///     build metadata (<c>+abc</c>) is ignored.
/// </summary>
public readonly record struct ReleaseVersion(int Major, int Minor, int Patch, string PreRelease) : IComparable<ReleaseVersion>
{
    /// <summary> Parses <paramref name="text"/> (an optional leading <c>v</c> is accepted); false when it is not a version. </summary>
    public static bool TryParse(string? text, out ReleaseVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        var pre  = "";
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s   = s[..dash];
            if (pre.Length == 0) return false;
        }

        var parts = s.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit)) return false;
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }

        version = new ReleaseVersion(numbers[0], numbers[1], numbers[2], pre);
        return true;
    }

    /// <summary> Parses <paramref name="text"/>, or null when it is not a version. </summary>
    public static ReleaseVersion? Parse(string? text) => TryParse(text, out var v) ? v : null;

    /// <inheritdoc/>
    public int CompareTo(ReleaseVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        // A release outranks its own pre-releases.
        if (PreRelease.Length == 0) return other.PreRelease.Length == 0 ? 0 : 1;
        if (other.PreRelease.Length == 0) return -1;
        return string.CompareOrdinal(PreRelease, other.PreRelease);
    }

    /// <summary> True when <paramref name="candidate"/> parses and is newer than <paramref name="current"/>. </summary>
    public static bool IsNewer(string? candidate, string? current)
    {
        if (!TryParse(candidate, out var c)) return false;
        if (!TryParse(current, out var cur)) return false;
        return c.CompareTo(cur) > 0;
    }

    /// <summary> True when both parse and differ (pre-release included); false when either does not parse. </summary>
    public static bool Differs(string? a, string? b)
    {
        if (!TryParse(a, out var x) || !TryParse(b, out var y)) return false;
        return x.CompareTo(y) != 0;
    }

    /// <summary> True when both parse and share the major version. </summary>
    public static bool SameMajor(string? a, string? b) =>
        TryParse(a, out var x) && TryParse(b, out var y) && x.Major == y.Major;

    /// <inheritdoc/>
    public override string ToString() =>
        PreRelease.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    public static bool operator <(ReleaseVersion a, ReleaseVersion b)  => a.CompareTo(b) < 0;
    public static bool operator >(ReleaseVersion a, ReleaseVersion b)  => a.CompareTo(b) > 0;
    public static bool operator <=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) >= 0;
}
