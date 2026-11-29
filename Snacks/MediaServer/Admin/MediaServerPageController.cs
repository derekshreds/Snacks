using Microsoft.AspNetCore.Mvc;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Hosts the <c>/media-server</c> overview page (status, storage, counts). Pure view route;
///     data comes from <see cref="MediaServerSettingsController"/>'s <c>/api/media-server/status</c>.
///     Reachable while the media server is off so it can explain how to turn it on. Later phases
///     add their pages (Libraries, Catalog &amp; matching, Players &amp; households, and the playback pages) as
///     further actions or controllers with <see cref="MediaServerAdminAttribute"/>; views live in
///     <c>Views/MediaServer/</c>.
/// </summary>
[MediaServerAdmin(RequireEnabled = false)]
public sealed class MediaServerPageController : Controller
{
    /// <summary> The overview page. </summary>
    [HttpGet("/media-server")]
    public IActionResult Index() => View("~/Views/MediaServer/Index.cshtml");

    /// <summary>
    ///     The media server's navbar menu and Settings → Media Server pane as HTML fragments, whatever its
    ///     state. A control-panel page rendered while the media server is off carries neither (a transcoder-only install
    ///     downloads none of it); <c>wwwroot/js/media-server/loader.js</c> inserts them from here when the Settings tab is
    ///     first shown or the media server is turned on.
    /// </summary>
    [HttpGet("/media-server/fragments")]
    public IActionResult Fragments() => PartialView("~/Views/MediaServer/_MediaServerFragments.cshtml");
}

/// <summary>
///     The playback pages of the media server — Now playing (<see cref="MediaSessionsController"/>), History
///     (<see cref="MediaHistoryController"/>), Encoders (<see cref="MediaEncodersController"/>) and Background jobs
///     (<see cref="MediaJobsController"/>). Plain 404 while the media server is off.
/// </summary>
[MediaServerAdmin]
public sealed class MediaPlaybackPagesController : Controller
{
    /// <summary> The Now playing page. </summary>
    [HttpGet("/media-server/now-playing")]
    public IActionResult NowPlaying() => View("~/Views/MediaServer/NowPlaying.cshtml");

    /// <summary> The History page. </summary>
    [HttpGet("/media-server/history")]
    public IActionResult History() => View("~/Views/MediaServer/History.cshtml");

    /// <summary> The Encoders page. </summary>
    [HttpGet("/media-server/encoders")]
    public IActionResult Encoders() => View("~/Views/MediaServer/Encoders.cshtml");

    /// <summary> The Background jobs page. </summary>
    [HttpGet("/media-server/jobs")]
    public IActionResult Jobs() => View("~/Views/MediaServer/Jobs.cshtml");
}
