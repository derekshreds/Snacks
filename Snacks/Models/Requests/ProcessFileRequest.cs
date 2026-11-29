namespace Snacks.Models.Requests;

/// <summary> Request body for processing a single video file. </summary>
public sealed class ProcessFileRequest
{
    /// <summary> Absolute path to the file to process. </summary>
    public string FilePath { get; set; } = "";

    /// <summary>
    ///     Encoder options to apply to the file. Optional: when omitted, <see langword="null"/>,
    ///     or an empty object, the server's saved settings are used (see <see cref="RequestEncoderOptions"/>).
    /// </summary>
    public EncoderOptions? Options { get; set; }
}
