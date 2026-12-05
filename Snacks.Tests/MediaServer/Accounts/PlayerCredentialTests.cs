using System.Text.Json;
using FluentAssertions;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     Password/PIN hashing (versioned PBKDF2 strings, fixed-time compare, dummy compare for unknown users, rehash on an
///     older iteration count), credential shape rules, the user view and server-side preferences validation. Pure — no host.
///     Secrets are synthetic test values.
/// </summary>
public sealed class PlayerCredentialTests
{
    private static readonly PlayerCredentialHashOptions Cheap = new() { PasswordIterations = 2_000, PinIterations = 1_000, MinimumIterations = 500 };

    /******************************************************************
     *  Hashing
     ******************************************************************/

    [Fact]
    public void Production_work_factors_are_600k_for_passwords_and_100k_for_pins()
    {
        var hasher = new Pbkdf2PlayerCredentialHasher(new PlayerCredentialHashOptions());

        var password = hasher.HashPassword("a-long-test-password");
        var pin      = hasher.HashPin("2468");

        password.Should().StartWith("pbkdf2-sha256.600000.").And.NotContain("a-long-test-password");
        pin.Should().StartWith("pbkdf2-sha256.100000.").And.NotContain("2468");
        hasher.VerifyPassword("a-long-test-password", password).Should().Be(new PasswordVerification(true, false));
        hasher.VerifyPin("2468", pin).Should().BeTrue();
        hasher.VerifyPin("2469", pin).Should().BeFalse();
    }

    [Fact]
    public void Hashes_are_salted_and_verify_only_the_right_secret()
    {
        var hasher = new Pbkdf2PlayerCredentialHasher(Cheap);
        var first  = hasher.HashPassword("same-password");
        var second = hasher.HashPassword("same-password");

        first.Should().NotBe(second, "every hash has its own 16-byte salt");
        first.Split('.').Should().HaveCount(4);
        Convert.FromBase64String(first.Split('.')[2]).Should().HaveCount(16);
        Convert.FromBase64String(first.Split('.')[3]).Should().HaveCount(32);
        hasher.VerifyPassword("same-password", first).Valid.Should().BeTrue();
        hasher.VerifyPassword("Same-password", first).Valid.Should().BeFalse();
        hasher.VerifyPassword("", first).Valid.Should().BeFalse();
    }

    [Fact]
    public void An_older_iteration_count_verifies_and_asks_for_a_rehash()
    {
        var old     = new Pbkdf2PlayerCredentialHasher(new PlayerCredentialHashOptions { PasswordIterations = 1_000, MinimumIterations = 500 });
        var current = new Pbkdf2PlayerCredentialHasher(Cheap);
        var stored  = old.HashPassword("legacy-password");

        current.VerifyPassword("legacy-password", stored).Should().Be(new PasswordVerification(true, true));
        current.VerifyPassword("wrong-password", stored).Should().Be(new PasswordVerification(false, false), "a wrong password never asks for a rehash");
        current.VerifyPassword("legacy-password", current.HashPassword("legacy-password")).NeedsRehash.Should().BeFalse();
    }

    [Fact]
    public void An_unknown_user_still_costs_one_full_pbkdf2_comparison_at_the_password_work_factor()
    {
        var hasher = new CountingCredentialHasher(Cheap);
        hasher.VerifyPassword("warm-up", null); // builds the dummy hash once
        var before = hasher.Calls;

        var result = hasher.VerifyPassword("anything-at-all", null);

        result.Valid.Should().BeFalse();
        hasher.Calls.Should().Be(before + 1);
        hasher.Iterations[^1].Should().Be(Cheap.PasswordIterations, "the timing of an unknown username matches a real comparison");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("bcrypt.2000.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256.1.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256.99999999.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256.2000.%%%.AAAA")]
    [InlineData("pbkdf2-sha256.2000.AAAA.AAAA")]
    [InlineData("pbkdf2-sha256.-2000.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Malformed_or_tampered_hashes_never_verify_and_never_throw(string stored)
    {
        var hasher = new CountingCredentialHasher(Cheap);

        hasher.VerifyPassword("password-1", stored).Valid.Should().BeFalse();
        hasher.VerifyPin("1234", stored).Should().BeFalse();
        hasher.Calls.Should().Be(0, "an out-of-range iteration count is refused before any work");
    }

    /******************************************************************
     *  Rules and views
     ******************************************************************/

    [Theory]
    [InlineData("  Alex ", "alex", true)]
    [InlineData("Kid.One_2", "kid.one_2", true)]
    [InlineData("ab", "ab", false)]
    [InlineData("-dash", "-dash", false)]
    [InlineData("has space", "has space", false)]
    [InlineData("élan", "élan", false)]
    public void Usernames_are_trimmed_lower_cased_and_shape_checked(string input, string normalized, bool valid)
    {
        PlayerCredentialRules.NormalizeUsername(input).Should().Be(normalized);
        PlayerCredentialRules.IsValidUsername(normalized).Should().Be(valid);
    }

    [Theory]
    [InlineData("1234", true)]
    [InlineData("12345678", true)]
    [InlineData("123", false)]
    [InlineData("123456789", false)]
    [InlineData("12a4", false)]
    [InlineData(null, false)]
    public void Pins_are_four_to_eight_digits(string? pin, bool valid) => PlayerCredentialRules.IsValidPin(pin).Should().Be(valid);

    [Fact]
    public void The_user_view_derives_initials_avatar_and_restricted_and_never_carries_a_hash()
    {
        var user = new PlayerUser
        {
            Id = 3, Username = "kid", DisplayName = "Little Sky Walker", PasswordHash = "pbkdf2-sha256.2000.secret", PinHash = "pbkdf2-sha256.1000.pin",
            MaxMovieRank = 8,
        };

        var view = PlayerUserView.From(user);
        var json = JsonSerializer.Serialize(view, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        view.HasPin.Should().BeTrue();
        view.Restricted.Should().BeTrue();
        view.Avatar.Initials.Should().Be("LS");
        view.Avatar.Color.Should().MatchRegex("^#[0-9a-f]{6}$");
        PlayerCredentialRules.AvatarPalette.Should().Contain(view.Avatar.Color);
        json.Should().NotContain("pbkdf2").And.Contain("\"avatar\":{\"color\"");

        foreach (var restriction in new Action<PlayerUser>[] { u => u.MaxTvRank = 10, u => u.AllowUnrated = false, u => u.AllLibraries = false })
        {
            var restricted = new PlayerUser { Username = "x", DisplayName = "X" };
            PlayerUserView.IsRestricted(restricted).Should().BeFalse();
            restriction(restricted);
            PlayerUserView.IsRestricted(restricted).Should().BeTrue();
        }
    }

    /******************************************************************
     *  Preferences
     ******************************************************************/

    [Fact]
    public void Preferences_default_and_survive_garbage_storage()
    {
        foreach (var stored in new[] { null, "", "[]", "{not json", "{\"subtitleMode\":\"loud\",\"autoplayNext\":\"yes\",\"audioLanguage\":\"english\"}" })
        {
            var preferences = PlayerPreferences.Parse(stored);
            preferences.AudioLanguage.Should().BeNull();
            preferences.SubtitleLanguage.Should().BeNull();
            preferences.SubtitleMode.Should().Be("foreign");
            preferences.AutoForcedSubtitles.Should().BeTrue();
            preferences.AutoplayNext.Should().BeTrue();
        }
    }

    [Fact]
    public void Automatic_forced_subtitles_are_on_by_default_and_change_only_when_sent()
    {
        PlayerPreferences.Default.AutoForcedSubtitles.Should().BeTrue();
        PlayerPreferences.Parse("""{"subtitleMode":"always"}""").AutoForcedSubtitles.Should().BeTrue("stored before the setting existed");
        PlayerPreferences.Parse("""{"autoForcedSubtitles":"no"}""").AutoForcedSubtitles.Should().BeTrue("garbage keeps the default");

        var off = PlayerPreferences.Default.Apply(Parse("""{"autoForcedSubtitles":false}"""), out var error)!;
        error.Should().BeNull();
        off.AutoForcedSubtitles.Should().BeFalse();
        PlayerPreferences.Parse(off.Serialize()).AutoForcedSubtitles.Should().BeFalse("stored");
        off.Apply(Parse("""{"subtitleType":"sdh"}"""), out _)!.AutoForcedSubtitles.Should().BeFalse("another member sent alone leaves it");
        off.Apply(Parse("""{"autoForcedSubtitles":"off"}"""), out error).Should().BeNull();
        error.Should().Contain("autoForcedSubtitles");
    }

    [Fact]
    public void Preferences_apply_only_the_members_sent_and_accept_iso_639_2b_codes()
    {
        var current = new PlayerPreferences { AudioLanguage = "eng", SubtitleLanguage = "spa", SubtitleMode = "always", AutoplayNext = false };

        var partial = current.Apply(Parse("""{"subtitleMode":"FORCED"}"""), out var error)!;
        error.Should().BeNull();
        partial.Should().BeEquivalentTo(new { AudioLanguage = "eng", SubtitleLanguage = "spa", SubtitleMode = "forced", AutoplayNext = false });

        var full = current.Apply(Parse("""{"audioLanguage":"FRE","subtitleLanguage":null,"subtitleMode":"never","autoplayNext":true,"futureField":1}"""), out error)!;
        full.Should().BeEquivalentTo(new { AudioLanguage = "fre", SubtitleLanguage = (string?)null, SubtitleMode = "never", AutoplayNext = true });

        PlayerPreferences.Parse(full.Serialize()).Should().BeEquivalentTo(full);
        current.Apply(Parse("""{"audioLanguage":"de"}"""), out _)!.AudioLanguage.Should().Be("de");
    }

    [Theory]
    [InlineData("""{"subtitleMode":"sometimes"}""", "subtitleMode")]
    [InlineData("""{"autoplayNext":"yes"}""", "autoplayNext")]
    [InlineData("""{"audioLanguage":"english"}""", "audioLanguage")]
    [InlineData("""{"subtitleLanguage":5}""", "subtitleLanguage")]
    [InlineData("""[1,2]""", "JSON object")]
    public void Invalid_preferences_are_refused_with_the_member_named(string body, string mentioned)
    {
        PlayerPreferences.Default.Apply(Parse(body), out var error).Should().BeNull();
        error.Should().Contain(mentioned);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
