namespace Snacks.Services.Updates;

/// <summary>
///     How this copy of Snacks was installed, which decides how it is updated: the desktop app updates itself (when
///     allowed), Docker and Unraid containers are updated by their owner, a manual install from the release page.
/// </summary>
public static class InstallKind
{
    /// <summary> The Electron desktop app (it sets <c>SNACKS_INSTALL_KIND=desktop</c> for its backend). </summary>
    public const string Desktop = "desktop";

    /// <summary> A Docker container (docker compose, docker run, Portainer …). </summary>
    public const string Docker = "docker";

    /// <summary> A container managed by Unraid's Docker tab. </summary>
    public const string Unraid = "unraid";

    /// <summary> Anything else: a manual or service install. </summary>
    public const string Manual = "manual";

    /// <summary> The environment variable that names the kind explicitly. </summary>
    public const string Variable = "SNACKS_INSTALL_KIND";

    private static readonly Lazy<string> Resolved = new(() => Detect(Environment.GetEnvironmentVariable));

    /// <summary> This process's install kind. </summary>
    public static string Current => Resolved.Value;

    /// <summary>
    ///     Detects the install kind from the environment. The desktop app names itself. A <c>HOST_OS=Unraid</c> variable
    ///     (believed to be set by Unraid's Docker manager; not verified on a real Unraid host) wins over the image's own
    ///     <c>docker</c> default; the Unraid templates also set <c>SNACKS_INSTALL_KIND=unraid</c>, the dependable signal. An
    ///     explicit <c>SNACKS_INSTALL_KIND</c> comes next; then the .NET container images' <c>DOTNET_RUNNING_IN_CONTAINER</c>.
    /// </summary>
    /// <param name="env"> Reads an environment variable (injectable for tests). </param>
    public static string Detect(Func<string, string?> env)
    {
        var named = Normalize(env(Variable));
        if (named == Desktop) return Desktop;

        if (string.Equals(env("HOST_OS")?.Trim(), "Unraid", StringComparison.OrdinalIgnoreCase))
            return Unraid;

        if (named != null) return named;

        var inContainer = env("DOTNET_RUNNING_IN_CONTAINER")?.Trim();
        if (string.Equals(inContainer, "true", StringComparison.OrdinalIgnoreCase) || inContainer == "1")
            return Docker;

        return Manual;
    }

    /// <summary> Maps a reported kind onto one of the known values, or null when it is none of them. </summary>
    public static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Desktop => Desktop,
        Docker  => Docker,
        Unraid  => Unraid,
        Manual  => Manual,
        _       => null,
    };

    /// <summary>
    ///     How to update an install of <paramref name="kind"/>, in one sentence for the notice and the dashboard. Docker
    ///     wording also covers an Unraid container that does not say it is one (an older template).
    /// </summary>
    public static string HowToUpdate(string? kind) => Normalize(kind) switch
    {
        Desktop => "The desktop app updates itself when automatic updates are on.",
        Docker  => "Run: docker compose pull && docker compose up -d (on Unraid, apply the container's \"update ready\" on the Docker tab).",
        Unraid  => "Unraid shows \"update ready\" for the container on its Docker tab: apply it there.",
        Manual  => "Download it from the release page.",
        _       => "Update it the way it was installed.",
    };

    /// <summary> The shell command for a Docker install; null for every other kind. </summary>
    public static string? UpdateCommand(string? kind) =>
        Normalize(kind) == Docker ? "docker compose pull && docker compose up -d" : null;
}
