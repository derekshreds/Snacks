namespace Snacks.Models;

/// <summary>
///     A finished encode the worker holds for the master. Persisted until the master
///     deletes the result or confirms that it no longer owns the job.
/// </summary>
public sealed class PendingCompletion
{
    /// <summary> The job ID (WorkItem.Id) that completed on this node. </summary>
    public string JobId { get; set; } = "";

    /// <summary>
    ///     The master's URL at the time of completion.
    ///     Used to retry the completion POST on heartbeat.
    /// </summary>
    public string MasterUrl { get; set; } = "";

    /// <summary>
    ///     Name of the output file (e.g., "Movie [snacks].mkv").
    ///     Included in the completion POST for master-side tracking.
    /// </summary>
    public string OutputFileName { get; set; } = "";

    /// <summary>
    ///     UTC timestamp when the job completed.
    ///     Used for diagnostics and potential TTL-based cleanup.
    /// </summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>The master accepted the notification. The download may still be in progress.
    /// Older records default to false and keep retrying the notification.</summary>
    public bool Acknowledged { get; set; }

    /// <summary>
    ///     Whether the encode used <c>-c:v copy</c> (mux pass or HEVC-at-target copy).
    ///     Persisted so a worker-restart-then-retry sends the correct flag to the master,
    ///     which uses it as the keep/delete decision input. Without persistence, the
    ///     post-restart re-POST would default to <c>false</c> and the master would have
    ///     to recompute mux-pass eligibility on its own.
    /// </summary>
    public bool VideoCopy { get; set; }
}
