using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     The Players &amp; households page (<c>/media-server/players</c>): gated like the other module pages, listed in the
///     Media Server menu, fed by the admin list's rules (avatar palette), and its script never puts an untrusted name into
///     markup unescaped. Names are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed partial class PlayersPageTests
{
    [Fact]
    public async Task The_page_is_gated_like_the_other_module_pages_and_wired_into_the_menu_and_the_script_bundle()
    {
        await using var h = await AccountsHarness.StartAsync();
        await h.SetEnabledAsync(false);
        (await h.Client.GetAsync("/media-server/players")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var api = await h.Client.GetAsync("/api/media-server/players");
        api.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await api.Content.ReadAsStringAsync()).Should().Contain("\"server_disabled\"");

        // The page route is an admin endpoint that needs the module on (rendering it needs the transcoder's layout
        // services, which this host does not compose — the real-app smoke renders and drives it).
        var page = h.Host.RouteEndpoints.Single(e => e.RoutePattern.RawText?.TrimStart('/') == "media-server/players");
        page.Metadata.GetOrderedMetadata<Snacks.MediaServer.Admin.MediaServerAdminAttribute>().Last().RequireEnabled.Should().BeTrue();

        var root = RepoRoot();
        var view = File.ReadAllText(Path.Combine(root, "Snacks", "Views", "MediaServer", "Players.cshtml"));
        view.Should().Contain("ViewData[\"Page\"]  = \"media-server-players\"").And.Contain("id=\"mediaServerPlayersList\"")
            .And.Contain("id=\"mediaServerPlayerModal\"").And.Contain("id=\"mediaServerPlayerDevicesModal\"").And.Contain("id=\"mediaServerPlayerDeleteModal\"");
        Regex.Matches(view, "id=\"([^\"]+)\"").Select(m => m.Groups[1].Value)
             .Should().OnlyContain(id => id.StartsWith("mediaServer", StringComparison.Ordinal), "the settings auto-save ignores mediaServer* ids only");
        File.ReadAllText(Path.Combine(root, "Snacks", "Views", "MediaServer", "_MediaServerNav.cshtml")).Should().Contain("href=\"/media-server/players\"");
        // The page's script loads on demand (media-server/loader.js), never with every control-panel page.
        File.ReadAllText(Path.Combine(root, "Snacks", "wwwroot", "js", "main.js")).Should().NotContain("media-server/players.js");
        File.ReadAllText(Path.Combine(root, "Snacks", "wwwroot", "js", "media-server", "loader.js"))
            .Should().MatchRegex(@"'media-server-players':\s+'\./players\.js'");
        File.ReadAllText(Path.Combine(root, "Snacks", "wwwroot", "js", "media-server", "players.js")).Should().Contain("registerPage('media-server-players'");
    }

    [Fact]
    public async Task The_admin_list_gives_the_page_its_avatar_palette_and_name_limit()
    {
        await using var h = await AccountsHarness.StartAsync();
        var list  = await AccountsHarness.JsonAsync(await h.AdminAsync(HttpMethod.Get, "/api/media-server/players"));
        var rules = list["rules"]!;
        rules["displayNameMaxLength"]!.GetValue<int>().Should().Be(64);
        var palette = rules["avatarPalette"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        palette.Should().HaveCount(10).And.OnlyContain(c => ColorPattern().IsMatch(c)).And.OnlyHaveUniqueItems();

        // An automatic avatar takes its color from that palette.
        var player = await h.CreatePlayerAsync("palette-check");
        player["avatarColor"].Should().BeNull();
        palette.Should().Contain(player["avatar"]!["color"]!.GetValue<string>());
    }

    [Fact]
    public void The_page_script_escapes_every_untrusted_name_it_interpolates_into_markup()
    {
        var script  = File.ReadAllText(Path.Combine(RepoRoot(), "Snacks", "wwwroot", "js", "media-server", "players.js"));
        var risky   = new Regex(@"\.(displayName|username|name|platform|label|message|initials)\b");
        var markup  = TemplateLiterals(script).Where(template => template.Contains('<')).ToList();
        markup.Should().HaveCountGreaterThan(10, "the scan must see the page's markup templates");
        var offenders = markup
            .SelectMany(template => Interpolation().Matches(template).Select(m => m.Groups[1].Value))
            .Where(expression => risky.IsMatch(expression)
                                 && !expression.StartsWith("escapeHtml(", StringComparison.Ordinal)
                                 && !expression.StartsWith("safeColor(", StringComparison.Ordinal)
                                 && !expression.Contains("? `", StringComparison.Ordinal))   // a nested template, checked on its own
            .Distinct()
            .ToList();
        offenders.Should().BeEmpty("usernames, display names, device names, labels and server messages are untrusted text");
        Regex.Matches(script, @"style=""[^""]*\$\{([^}]*)\}").Select(m => m.Groups[1].Value)
             .Should().OnlyContain(expression => expression.StartsWith("safeColor(", StringComparison.Ordinal), "colors are validated before a style attribute");
    }

    /// <summary> The text of every template literal (nested ones included), skipping strings and comments outside them. </summary>
    private static List<string> TemplateLiterals(string script)
    {
        var found  = new List<string>();
        var starts = new Stack<int>();        // open template literals
        var depths = new Stack<int>();        // brace depth of each open ${ … }
        var mode   = new Stack<char>();       // 'c' code, 't' template, 'e' expression
        mode.Push('c');
        for (var i = 0; i < script.Length; i++)
        {
            var ch = script[i];
            switch (mode.Peek())
            {
                case 't':
                    if (ch == '\\') { i++; break; }
                    if (ch == '`') { mode.Pop(); found.Add(script[starts.Pop()..(i + 1)]); break; }
                    if (ch == '$' && i + 1 < script.Length && script[i + 1] == '{') { mode.Push('e'); depths.Push(0); i++; }
                    break;
                default:
                    if (ch == '/' && i + 1 < script.Length && script[i + 1] == '/') { i = script.IndexOf('\n', i) is var nl and >= 0 ? nl : script.Length; break; }
                    if (ch == '/' && i + 1 < script.Length && script[i + 1] == '*') { i = script.IndexOf("*/", i + 2, StringComparison.Ordinal) + 1; break; }
                    if (ch is '\'' or '"')
                    {
                        for (i++; i < script.Length && script[i] != ch; i++) if (script[i] == '\\') i++;
                        break;
                    }
                    if (ch == '`') { mode.Push('t'); starts.Push(i); break; }
                    if (mode.Peek() == 'e')
                    {
                        if (ch == '{') { depths.Push(depths.Pop() + 1); break; }
                        if (ch == '}')
                        {
                            var depth = depths.Pop();
                            if (depth == 0) mode.Pop();
                            else depths.Push(depth - 1);
                        }
                    }
                    break;
            }
        }
        return found;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Snacks.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Snacks.sln not found above the test output.");
    }

    [GeneratedRegex(@"\$\{((?:[^{}]|\{[^{}]*\})*)\}")]
    private static partial Regex Interpolation();

    [GeneratedRegex("^#[0-9a-f]{6}$")]
    private static partial Regex ColorPattern();
}
