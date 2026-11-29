namespace Snacks.Services.Tmdb;

/// <summary>
///     Snacks' own TMDB credential: a v4 API Read Access Token registered for Snacks under TMDB's free
///     non-commercial licence, so TMDB works without every user registering a key (as Jellyfin does). It is public
///     in the source; it is still never logged, returned by any API, written to settings, sent to cluster workers or
///     players, or shown in the UI — callers only ever reach it through <see cref="TmdbCredential.Resolve"/>, at the
///     moment of a request. A key or token the user enters under Settings → Connections → TMDb always wins.
/// </summary>
internal static class TmdbBuiltInCredential
{
    /// <summary> The token Snacks ships with (sent as <c>Authorization: Bearer</c>). </summary>
    internal const string ShippedToken =
        "eyJhbGciOiJIUzI1NiJ9.eyJhdWQiOiJhYTM5ZTUzMGU1OTI3N2UzMzgxYjM2YTU3NDA3ZDliNSIsIm5iZiI6MTU4OTUxOTIxOS4yOSwic3ViIjoiNWViZTIzNzNiYzhhYmMwMDIyYzM1MDM4Iiwic2NvcGVzIjpbImFwaV9yZWFkIl0sInZlcnNpb24iOjF9.-Qv1_FVQrCjxe6qmjKgZonwHwxgABDcbe5TTYF4bkMc";

    /// <summary>
    ///     The built-in token in effect: <see cref="ShippedToken"/>. The test assembly clears it so no test ever sends
    ///     Snacks' real token; tests of the built-in path pass a stand-in to <see cref="TmdbCredential.Resolve"/>.
    /// </summary>
    internal static string? Token { get; set; } = ShippedToken;

    /// <summary> What a rejected built-in token tells the administrator. </summary>
    internal const string RejectedMessage =
        "Snacks' built-in TMDB key was rejected. Enter your own key under Settings → Connections → TMDb.";
}
