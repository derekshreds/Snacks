using Microsoft.AspNetCore.Mvc;
using Snacks.Models;
using Snacks.Services.Updates;

namespace Snacks.Controllers;

/// <summary>
///     The release check and update settings for the web UI: the "Snacks vX.Y.Z is available" notice, the System → Updates
///     settings, and the desktop app's Restart prompt. Behind the normal admin authentication.
/// </summary>
[ApiController]
[Route("api/updates")]
public sealed class UpdatesController : ControllerBase
{
    private readonly UpdateCheckService _updates;

    public UpdatesController(UpdateCheckService updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        _updates = updates;
    }

    /// <summary> The update state in effect here: versions, settings (or the master that manages them), how to update. </summary>
    [HttpGet("status")]
    public IActionResult Status() => new JsonResult(_updates.GetStatusView());

    /// <summary> Saves the release-check and automatic-update switches. 409 on a worker: its master owns them. </summary>
    [HttpPost("settings")]
    public IActionResult SaveSettings([FromBody] UpdateSettings settings)
    {
        try
        {
            _updates.SaveSettings(settings);
            return new JsonResult(new { success = true });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { success = false, error = ex.Message });
        }
    }

    /// <summary>
    ///     Asks the desktop app to install a downloaded update. <c>mode</c> is <c>now</c> or <c>idle</c>: Snacks winds down
    ///     (starts and dispatches no new encodes) and restarts as soon as the running ones finish. <c>force</c> ("Restart now"
    ///     during the wind-down) restarts at once; what still ran stays queued and runs after the restart.
    /// </summary>
    [HttpPost("restart")]
    public IActionResult Restart([FromBody] RestartRequest request)
    {
        if (!_updates.RequestRestart(request?.Mode ?? ""))
            return BadRequest(new { success = false, error = "No downloaded update to install." });
        return new JsonResult(new { success = true });
    }

    /// <summary>
    ///     Remembers on this install that the note "Snacks is running without Chromium's sandbox" (the Linux AppImage on a
    ///     system that blocks the sandbox) was read, so it is not shown again.
    /// </summary>
    [HttpPost("notes/sandbox/dismiss")]
    public IActionResult DismissSandboxNote()
    {
        _updates.DismissSandboxNote();
        return new JsonResult(new { success = true });
    }

    /// <summary> The body of <c>POST restart</c>. </summary>
    public sealed class RestartRequest
    {
        public string? Mode { get; set; }
    }
}
