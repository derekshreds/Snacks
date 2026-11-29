using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.MediaServer.Api;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The in-app help page (wwwroot/docs/index.html) states what players and operators rely on, sentence by sentence: whether a progress
///     report that arrives after its session ended is saved (decided by the session's own profile; a password is changed, never removed),
///     that a report body that stops arriving is a 408 and never a 500, and every member of <c>features</c> that
///     <c>GET /api/media/v1/server</c> reports, with <c>cluster</c> following the live cluster.
/// </summary>
public sealed class MediaServerDocsTests
{
    private static string Help()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        root.Should().NotBeNull("the tests run inside the repository tree");
        var help = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "wwwroot", "docs", "index.html"));
        return Regex.Replace(help, @"\s+", " ");
    }

    [Fact]
    public void The_help_page_states_per_profile_when_a_late_progress_report_is_saved()
    {
        var help = Help();
        help.Should().Contain("Whether it is saved depends on the session's own profile: it is refused when the end moved that profile's version or removed it");
        help.Should().Contain("another profile's session on a device such a change signed out or reset keeps its own profile's version, so its report is saved");
        help.Should().Contain("a stream stopped from another device (<code>DELETE /me/sessions/{id}</code>)");
        help.Should().Contain("a password change, a PIN set, changed or removed", "a password is changed, never removed");
        help.Should().NotContain("a password or PIN change", "that wording lists the password with the PIN's removal, and a password is never removed");
    }

    [Fact]
    public void A_report_body_that_stops_arriving_is_documented_as_408_never_500()
    {
        var help = Help();
        help.Should().Contain("A report whose body stops arriving (slower than the server's minimum request-body rate once its 5 s grace is over) → <code>408 bad_request</code>, never a <code>500</code>.");
        help.Should().Contain("with status 408 (a request body that stopped arriving: slower than the server's minimum request-body rate once its 5 s grace is over) and with status 400 (any other body the server rejects while reading it)");
    }

    [Fact]
    public void Every_feature_the_server_reports_is_documented_and_cluster_follows_the_live_cluster()
    {
        var help = Help();
        static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
        var features = typeof(ServerFeatures).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => Camel(p.Name)).ToList();
        var rule = typeof(PinRenewalRule).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => Camel(p.Name)).ToList();
        features.Should().Contain(new[] { "cluster", "pinRenewal" });

        var row = Regex.Match(help, "<tr class=\"api-row\"><td><span class=\"method get\">GET</span></td><td><code>/api/media/v1/server</code></td>.*?</tr>").Value;
        row.Should().NotBeEmpty("the API reference has a row for GET /api/media/v1/server");
        var listed = Regex.Match(row, @"features:\{([^}]*)\}").Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        listed.Should().BeEquivalentTo(features, "the /server row's shape lists exactly the members of features the server writes");
        var ruleListed = Regex.Match(row, @"<code>\{(requiresPlaying[^}]*)\}</code>").Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        ruleListed.Should().BeEquivalentTo(rule, "the /server row spells out exactly the members of features.pinRenewal");
        foreach (var name in features.Where(n => n != "pinRenewal"))
            row.Should().Contain($"<code>{name}</code>", "the /server row says what each flag means");

        row.Should().Contain("<code>cluster</code> is <code>true</code> only while this server is the cluster master and at least one compatible node (same Snacks version) is ready");
        row.Should().Contain("accepts playback chunks and is not unreachable or offline");
        row.Should().Contain("<code>cluster</code> is read on every answer, so it follows the live cluster, not only the build");
        row.Should().NotContain("is still <code>false</code>", "cluster is reported whenever the cluster allows it");
    }
}
