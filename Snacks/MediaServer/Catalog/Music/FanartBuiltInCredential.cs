namespace Snacks.MediaServer.Catalog.Music;

/// <summary>
///     Snacks' own fanart.tv project key, registered for Snacks so music artwork works without every user registering
///     (as Jellyfin and beets ship theirs). It is public in the source; it is still never logged, returned by any API,
///     written to settings, sent to cluster workers or players, or shown in the UI — it only ever travels in the
///     <c>api-key</c> header of a fanart.tv request. A personal key the user enters under Settings → Connections →
///     fanart.tv is sent alongside it (<c>client-key</c>), never instead of it.
/// </summary>
internal static class FanartBuiltInCredential
{
    /// <summary> The project key Snacks ships with. </summary>
    internal const string ShippedKey = "8e15d70bd8259e4d3b471b55b6fbf7e6";

    /// <summary>
    ///     The project key in effect: <see cref="ShippedKey"/>. The test assembly clears it so no test ever sends Snacks'
    ///     real key; tests of the fanart.tv path set a stand-in.
    /// </summary>
    internal static string? Key { get; set; } = ShippedKey;
}
