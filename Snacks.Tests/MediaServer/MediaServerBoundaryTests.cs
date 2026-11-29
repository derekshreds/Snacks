using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Data;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     Module boundary rules: transcoder code never references Snacks.MediaServer,
///     the transcoder-owned extension points default to no-ops, player token shapes, and the
///     parental-controls guard that the admin API uses.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaServerBoundaryTests
{
    /******************************************************************
     *  Transcoder ↛ media server
     ******************************************************************/

    [Fact]
    public void Transcoder_sources_never_reference_the_media_server_namespace()
    {
        var root = RepoRoot();
        var snacks = Path.Combine(root, "Snacks");
        var offenders = Directory.EnumerateFiles(snacks, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsUnder(file, Path.Combine(snacks, "MediaServer"))
                           && !IsUnder(file, Path.Combine(snacks, "bin"))
                           && !IsUnder(file, Path.Combine(snacks, "obj"))
                           && Path.GetFileName(file) != "Program.cs") // composition root
            .Where(file => File.ReadAllText(file).Contains("Snacks.MediaServer", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        offenders.Should().BeEmpty("only Program.cs composes the module; the transcoder owns interfaces the module implements");
    }

    [Fact]
    public void Shared_views_only_reference_module_views_by_path()
    {
        var shared = Path.Combine(RepoRoot(), "Snacks", "Views", "Shared");
        Directory.EnumerateFiles(shared, "*.cshtml")
            .Where(file => File.ReadAllText(file).Contains("@inject Snacks.MediaServer", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Transcoder_extension_points_default_to_no_ops()
    {
        IMediaFileEvents events = new NullMediaFileEvents();
        events.FileReplaced("/a.mkv", "/a.mp4");
        events.OutputProduced("/a.mkv", "/a [snacks].mkv");
        events.FileDeleted("/a.mkv");

        IPlaybackLeaseRegistry leases = new NullPlaybackLeaseRegistry();
        leases.IsLeased("/a.mkv").Should().BeFalse();
        var wait = leases.WaitForReleaseAsync("/a.mkv", TimeSpan.FromMinutes(5));
        wait.IsCompletedSuccessfully.Should().BeTrue("the no-op registry never makes the transcoder wait");
        (await wait).Should().BeTrue();

        typeof(IMediaFileEvents).Namespace.Should().Be("Snacks.Services");
        typeof(IPlaybackLeaseRegistry).Namespace.Should().Be("Snacks.Services");
    }

    [Fact]
    public void Program_registers_the_extension_points_and_the_module_after_the_cluster_service()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "Snacks", "Program.cs"));

        program.Should().Contain("TryAddSingleton<IMediaFileEvents, NullMediaFileEvents>()");
        program.Should().Contain("TryAddSingleton<IPlaybackLeaseRegistry, NullPlaybackLeaseRegistry>()");
        program.IndexOf("builder.AddSnacksMediaServer()", StringComparison.Ordinal)
            .Should().BeGreaterThan(program.IndexOf("AddHostedService(sp => sp.GetRequiredService<ClusterService>())", StringComparison.Ordinal),
                "the cluster role must be loaded before the media server evaluates it");
    }

    /******************************************************************
     *  Player tokens
     ******************************************************************/

    [Fact]
    public void Player_token_shapes_are_distinct_and_bounded()
    {
        var access  = PlayerTokenFormat.NewAccessToken();
        var refresh = PlayerTokenFormat.NewRefreshToken();

        PlayerTokenFormat.IsAccessToken(access).Should().BeTrue();
        PlayerTokenFormat.IsRefreshToken(access).Should().BeFalse();
        PlayerTokenFormat.IsRefreshToken(refresh).Should().BeTrue();
        PlayerTokenFormat.IsAccessToken(refresh).Should().BeFalse();
        PlayerTokenFormat.IsPlayerToken("snpa_").Should().BeFalse();
        PlayerTokenFormat.IsPlayerToken(PlayerTokenFormat.AccessTokenPrefix + new string('a', 200)).Should().BeFalse();
        PlayerTokenFormat.IsPlayerToken("an-admin-api-key").Should().BeFalse();
        access.Should().NotBe(PlayerTokenFormat.NewAccessToken());
        PlayerTokenFormat.Hash(access).Should().MatchRegex("^[0-9a-f]{64}$");
    }

    /******************************************************************
     *  Parental controls guard
     ******************************************************************/

    [Fact]
    public void Adding_or_changing_a_restriction_needs_admin_auth()
    {
        using var ctx = new MediaServerTestContext();
        var guard = new ParentalControlsGuard(ctx.AdminAuth);
        var open  = new PlayerUser();

        guard.AdminAuthEnabled.Should().BeFalse();
        var refused = guard.EnsureAllowed(ParentalControlsGuard.IntroducesRestriction(null, new PlayerUser { MaxMovieRank = 3 }, false, false));
        refused.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        ((Dictionary<string, object?>)((ObjectResult)refused!).Value!)["error"].Should().Be("admin_auth_required");

        ParentalControlsGuard.IntroducesRestriction(open, new PlayerUser { AllowUnrated = false }, false, false).Should().BeTrue();
        ParentalControlsGuard.IntroducesRestriction(open, new PlayerUser { AllLibraries = false }, false, false).Should().BeTrue();
        ParentalControlsGuard.IntroducesRestriction(open, new PlayerUser(), pinSetOrChanged: true, false).Should().BeTrue();
        ParentalControlsGuard.IntroducesRestriction(open, new PlayerUser { DisplayName = "Renamed" }, false, false).Should().BeFalse();

        // Unchanged existing restrictions and removals stay allowed.
        var restricted = new PlayerUser { MaxTvRank = 2, AllLibraries = false };
        ParentalControlsGuard.IntroducesRestriction(restricted, new PlayerUser { MaxTvRank = 2, AllLibraries = false, DisplayName = "x" }, false, false).Should().BeFalse();
        ParentalControlsGuard.IntroducesRestriction(restricted, new PlayerUser(), false, false).Should().BeFalse();
        ParentalControlsGuard.IntroducesRestriction(restricted, new PlayerUser { MaxTvRank = 2, AllLibraries = false }, false, libraryAllowListChanged: true).Should().BeTrue();

        guard.EnsureAllowed(false).Should().BeNull();
        guard.IsNotTamperProof(anyRestrictionExists: true).Should().BeTrue();

        ctx.EnableAdminAuth();
        guard.EnsureAllowed(true).Should().BeNull();
        guard.IsNotTamperProof(anyRestrictionExists: true).Should().BeFalse();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static bool IsUnder(string file, string directory)
        => file.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Snacks.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Snacks.sln not found above the test output directory");
    }
}
