namespace Snacks.MediaServer.Catalog.Music;

/// <summary>
///     TheAudioDB's free public API key, which Snacks uses so artist photos work without every user registering (as Jellyfin
///     ships one). A key the user enters under Settings → Connections → TheAudioDB replaces it. TheAudioDB's v1 API takes the
///     key in the URL path: such a URL is never logged (the music HTTP client has no loggers, and no music source error
///     names its URL) and never leaves the request.
/// </summary>
internal static class AudioDbBuiltInCredential
{
    /// <summary> TheAudioDB's free key. </summary>
    internal const string ShippedKey = "123";

    /// <summary>
    ///     The key used when the user set none: <see cref="ShippedKey"/>. The test assembly clears it so no test ever reaches
    ///     TheAudioDB; tests of the TheAudioDB path set a stand-in.
    /// </summary>
    internal static string? Key { get; set; } = ShippedKey;
}
