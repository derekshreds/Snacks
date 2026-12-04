using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Accounts;

/******************************************************************
 *  Credential Rules
 ******************************************************************/

/// <summary> Shapes of player credentials and profile fields, shared by the sign-in and admin APIs. </summary>
public static partial class PlayerCredentialRules
{
    /// <summary> Usernames: 3–64 characters, letters/digits first, then letters, digits, <c>.</c>, <c>_</c>, <c>-</c>. Compared case-insensitively. </summary>
    public const string UsernamePattern = "^[a-z0-9][a-z0-9._-]{2,63}$";

    /// <summary> Shortest accepted password. </summary>
    public const int PasswordMinLength = 8;

    /// <summary> Longest accepted password (bounds the PBKDF2 input). </summary>
    public const int PasswordMaxLength = 1024;

    /// <summary> PINs: 4–8 digits. </summary>
    public const string PinPattern = "^[0-9]{4,8}$";

    /// <summary> Shortest PIN (<see cref="PinPattern"/>). </summary>
    public const int MinPinLength = 4;

    /// <summary> Longest PIN (<see cref="PinPattern"/>). </summary>
    public const int MaxPinLength = 8;

    /// <summary> Longest display name (column length). </summary>
    public const int DisplayNameMaxLength = 64;

    /// <summary> Longest device name kept from sign-in. </summary>
    public const int DeviceNameMaxLength = 128;

    /// <summary> Longest platform string kept from sign-in. </summary>
    public const int PlatformMaxLength = 32;

    /// <summary> Avatar colors: <c>#rrggbb</c>. </summary>
    public const string AvatarColorPattern = "^#[0-9a-fA-F]{6}$";

    /// <summary> Avatar backgrounds assigned to new profiles (white initials stay readable on each). </summary>
    public static IReadOnlyList<string> AvatarPalette { get; } =
        ["#7c5cff", "#2bb673", "#ff7a45", "#3aa0ff", "#e0457b", "#14a3a3", "#b8860b", "#8e5bd8", "#d9534f", "#5b6b84"];

    [GeneratedRegex(UsernamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();

    [GeneratedRegex(PinPattern, RegexOptions.CultureInvariant)]
    private static partial Regex PinRegex();

    [GeneratedRegex(AvatarColorPattern, RegexOptions.CultureInvariant)]
    private static partial Regex AvatarColorRegex();

    /// <summary> The stored (normalized) form of a username: trimmed, lower-case. </summary>
    /// <param name="username"> As typed. </param>
    public static string NormalizeUsername(string? username) => (username ?? "").Trim().ToLowerInvariant();

    /// <summary> Whether a normalized username has the accepted shape. </summary>
    /// <param name="normalized"> Output of <see cref="NormalizeUsername"/>. </param>
    public static bool IsValidUsername(string normalized) => UsernameRegex().IsMatch(normalized);

    /// <summary> Whether <paramref name="pin"/> has the PIN shape. </summary>
    /// <param name="pin"> The PIN. </param>
    public static bool IsValidPin(string? pin) => pin != null && PinRegex().IsMatch(pin);

    /// <summary> Whether <paramref name="password"/> has an accepted length. </summary>
    /// <param name="password"> The password. </param>
    public static bool IsValidPassword(string? password) => password is { Length: >= PasswordMinLength and <= PasswordMaxLength };

    /// <summary> Whether <paramref name="color"/> is a <c>#rrggbb</c> color. </summary>
    /// <param name="color"> The color. </param>
    public static bool IsValidAvatarColor(string? color) => color != null && AvatarColorRegex().IsMatch(color);

    /// <summary> A deterministic palette color for a new profile. </summary>
    /// <param name="normalizedUsername"> The profile's username. </param>
    public static string DefaultAvatarColor(string normalizedUsername)
    {
        var hash = 17;
        foreach (var c in normalizedUsername) hash = unchecked(hash * 31 + c);
        return AvatarPalette[(int)((uint)hash % (uint)AvatarPalette.Count)];
    }

    /// <summary> Up to two initials of a display name, upper-case (same rule as the player's fallback). </summary>
    /// <param name="displayName"> The display name. </param>
    public static string Initials(string displayName)
    {
        var initials = string.Concat((displayName ?? "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Take(2)
            .Select(word => char.IsSurrogate(word[0]) && word.Length > 1 ? word[..2] : word[..1]))
            .ToUpper(CultureInfo.InvariantCulture);
        return initials.Length == 0 ? "?" : initials;
    }
}

/******************************************************************
 *  Hashing
 ******************************************************************/

/// <summary> PBKDF2 work factors. Production uses the defaults; tests may register cheaper ones. </summary>
public sealed class PlayerCredentialHashOptions
{
    /// <summary> OWASP's PBKDF2-HMAC-SHA256 recommendation for passwords. </summary>
    public const int DefaultPasswordIterations = 600_000;

    /// <summary> PINs have little entropy; throttling is their real defence. </summary>
    public const int DefaultPinIterations = 100_000;

    /// <summary> Iterations for new password hashes; stored hashes below it are re-hashed at the next successful sign-in. </summary>
    public int PasswordIterations { get; init; } = DefaultPasswordIterations;

    /// <summary> Iterations for new PIN hashes. </summary>
    public int PinIterations { get; init; } = DefaultPinIterations;

    /// <summary> Stored hashes claiming fewer iterations are refused as malformed. </summary>
    public int MinimumIterations { get; init; } = 100_000;

    /// <summary> Stored hashes claiming more iterations are refused (bounds the work a tampered row can cause). </summary>
    public int MaximumIterations { get; init; } = 2_000_000;
}

/// <summary> Result of a password check. </summary>
/// <param name="Valid"> Whether the password matches. </param>
/// <param name="NeedsRehash"> Whether the stored hash uses fewer iterations than the current setting (valid passwords only). </param>
public readonly record struct PasswordVerification(bool Valid, bool NeedsRehash);

/// <summary>
///     Hashes and verifies player passwords and PINs. Stored form: <c>pbkdf2-sha256.{iterations}.{base64 salt(16)}.{base64 hash(32)}</c>.
///     Callers run these behind <see cref="PlayerHashGate"/> and never while holding a database context.
/// </summary>
public interface IPlayerCredentialHasher
{
    /// <summary> Hashes a new password with a fresh salt. </summary>
    /// <param name="password"> The password. </param>
    string HashPassword(string password);

    /// <summary>
    ///     Verifies a password. With <paramref name="encoded"/> = <see langword="null"/> (unknown or disabled user) a full
    ///     comparison against a dummy hash still runs, so timing does not reveal which usernames exist.
    /// </summary>
    /// <param name="password"> The password presented. </param>
    /// <param name="encoded"> The stored hash, or <see langword="null"/>. </param>
    PasswordVerification VerifyPassword(string password, string? encoded);

    /// <summary> Hashes a new PIN with a fresh salt. </summary>
    /// <param name="pin"> The PIN. </param>
    string HashPin(string pin);

    /// <summary> Verifies a PIN against its stored hash. </summary>
    /// <param name="pin"> The PIN presented. </param>
    /// <param name="encoded"> The stored hash. </param>
    bool VerifyPin(string pin, string encoded);
}

/// <summary> PBKDF2-HMAC-SHA256 implementation of <see cref="IPlayerCredentialHasher"/> with fixed-time comparison. </summary>
public class Pbkdf2PlayerCredentialHasher : IPlayerCredentialHasher
{
    /// <summary> Scheme prefix of stored hashes. </summary>
    public const string Scheme = "pbkdf2-sha256";

    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly PlayerCredentialHashOptions _options;
    private readonly Lazy<string>                _dummyHash;

    /// <summary> Creates the hasher. </summary>
    /// <param name="options"> Work factors. </param>
    public Pbkdf2PlayerCredentialHasher(PlayerCredentialHashOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options   = options;
        _dummyHash = new Lazy<string>(() => Encode(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), _options.PasswordIterations),
                                      LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc/>
    public string HashPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return Encode(password, _options.PasswordIterations);
    }

    /// <inheritdoc/>
    public PasswordVerification VerifyPassword(string password, string? encoded)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (encoded == null)
        {
            Verify(password, _dummyHash.Value, out _);
            return new PasswordVerification(false, false);
        }
        var valid = Verify(password, encoded, out var iterations);
        return new PasswordVerification(valid, valid && iterations < _options.PasswordIterations);
    }

    /// <inheritdoc/>
    public string HashPin(string pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        return Encode(pin, _options.PinIterations);
    }

    /// <inheritdoc/>
    public bool VerifyPin(string pin, string encoded)
    {
        ArgumentNullException.ThrowIfNull(pin);
        ArgumentNullException.ThrowIfNull(encoded);
        return Verify(pin, encoded, out _);
    }

    /// <summary> The PBKDF2 primitive (overridable so tests can observe the work done). </summary>
    /// <param name="secret"> Password or PIN. </param>
    /// <param name="salt"> Salt. </param>
    /// <param name="iterations"> Iteration count. </param>
    protected virtual byte[] Derive(string secret, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, HashBytes);

    private string Encode(string secret, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(secret, salt, iterations);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Scheme}.{iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}");
    }

    private bool Verify(string secret, string encoded, out int iterations)
    {
        iterations = 0;
        var parts = encoded.Split('.');
        if (parts.Length != 4 || parts[0] != Scheme
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
            || iterations < _options.MinimumIterations || iterations > _options.MaximumIterations)
            return false;
        try
        {
            var salt     = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (salt.Length != SaltBytes || expected.Length != HashBytes) return false;
            return CryptographicOperations.FixedTimeEquals(expected, Derive(secret, salt, iterations));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/******************************************************************
 *  Hash Gate (login semaphore)
 ******************************************************************/

/// <summary> Limits of <see cref="PlayerHashGate"/>. </summary>
public sealed class PlayerHashGateOptions
{
    /// <summary> Concurrent PBKDF2 computations (default: half the processors, at least one). </summary>
    public int MaxConcurrency { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary> How long a request waits for a slot before answering <c>503 capacity</c>. </summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary> <c>retryAfterSeconds</c> of that <c>503 capacity</c>. </summary>
    public int RetryAfterSeconds { get; init; } = 2;
}

/// <summary>
///     The login semaphore: every password/PIN hash or verification runs inside it, so a storm of sign-in attempts can
///     occupy at most <see cref="PlayerHashGateOptions.MaxConcurrency"/> cores and never starves playback; a request that
///     cannot get a slot within <see cref="PlayerHashGateOptions.MaxWait"/> gets <c>503 capacity</c> + <c>Retry-After</c>.
/// </summary>
public sealed class PlayerHashGate
{
    private readonly SemaphoreSlim         _slots;
    private readonly PlayerHashGateOptions _options;

    /// <summary> Creates the gate. </summary>
    /// <param name="options"> Limits. </param>
    public PlayerHashGate(PlayerHashGateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _slots   = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency), Math.Max(1, options.MaxConcurrency));
    }

    /// <summary> <c>retryAfterSeconds</c> to send when no slot was available. </summary>
    public int RetryAfterSeconds => _options.RetryAfterSeconds;

    /// <summary> Waits (bounded) for a slot. Dispose the result to release it; <see langword="null"/> = no capacity. </summary>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<IDisposable?> TryEnterAsync(CancellationToken cancellationToken)
        => await _slots.WaitAsync(_options.MaxWait, cancellationToken) ? new Slot(_slots) : null;

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) slots.Release();
        }
    }
}
