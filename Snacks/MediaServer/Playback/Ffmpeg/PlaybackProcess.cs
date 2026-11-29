using System.Diagnostics;
using System.Text;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary>
///     Shared plumbing of the playback module's child processes (engine runs, WebVTT conversions, music transcodes,
///     keyframe scans): a bounded stderr reader and the release of the redirected pipes.
/// </summary>
internal static class PlaybackProcess
{
    /// <summary> Characters of stderr kept by <see cref="ReadTailAsync"/>. </summary>
    public const int StderrTailLimit = 16 * 1024;

    /// <summary>
    ///     Reads <paramref name="reader"/> to its end and returns at most the last <paramref name="limit"/> characters: a
    ///     corrupt file at <c>-loglevel error</c> may print a line per packet for minutes, so nothing is ever buffered
    ///     whole. Never throws for a closed pipe (the process is gone).
    /// </summary>
    /// <param name="reader"> A redirected stderr. </param>
    /// <param name="limit"> Characters kept. </param>
    public static async Task<string> ReadTailAsync(StreamReader reader, int limit = StderrTailLimit)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var text   = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                text.Append(buffer, 0, read);
                if (text.Length > limit * 2) text.Remove(0, text.Length - limit);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe closed under us (process killed): keep what was read.
        }
        return text.Length <= limit ? text.ToString() : text.ToString(text.Length - limit, limit);
    }

    /// <summary>
    ///     <see cref="ReadTailAsync(StreamReader, int)"/> line by line — every complete line is offered to
    ///     <paramref name="consume"/> as it arrives, and a line it takes (returns true for) is left out of the tail. A line is cut at
    ///     <see cref="LineLimit"/> characters (the rest goes to the tail unread). Never throws for a closed pipe.
    /// </summary>
    /// <param name="reader"> A redirected stderr. </param>
    /// <param name="consume"> Called for each line (without its end of line); true = the line is not ffmpeg's message. </param>
    /// <param name="limit"> Characters kept. </param>
    public static async Task<string> ReadTailAsync(StreamReader reader, Func<string, bool> consume, int limit = StderrTailLimit)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(consume);
        var text   = new StringBuilder();
        var line   = new StringBuilder();
        var buffer = new char[4096];
        void Keep(StringBuilder piece, bool end)
        {
            text.Append(piece);
            if (end) text.Append('\n');
            if (text.Length > limit * 2) text.Remove(0, text.Length - limit);
        }
        void EndLine()
        {
            var value = line.ToString().TrimEnd('\r');
            bool taken;
            try { taken = consume(value); }
            catch (Exception) { taken = false; }                       // a consumer's fault never loses the message
            if (!taken) Keep(line, end: true);
            line.Clear();
        }
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == '\n') { EndLine(); continue; }
                    line.Append(buffer[i]);
                    if (line.Length >= LineLimit)
                    {
                        Keep(line, end: false);
                        line.Clear();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe closed under us (process killed): keep what was read.
        }
        if (line.Length > 0) EndLine();
        return text.Length <= limit ? text.ToString() : text.ToString(text.Length - limit, limit);
    }

    /// <summary> Longest stderr line <see cref="ReadTailAsync(StreamReader, Func{string, bool}, int)"/> offers whole. </summary>
    public const int LineLimit = 4096;

    /// <summary>
    ///     Releases the redirected stdin/stdout/stderr pipes of <paramref name="process"/>. <see cref="Process.Dispose()"/>
    ///     leaves streams that were read synchronously (<c>StandardOutput.BaseStream</c>, <c>ReadAsync</c>) to their owner,
    ///     so without this every run kept two to four pipe descriptors until a garbage collection.
    /// </summary>
    /// <param name="process"> A started process whose streams were redirected. </param>
    public static void DisposeStreams(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (process.StartInfo.RedirectStandardInput) TryDispose(() => process.StandardInput);
        if (process.StartInfo.RedirectStandardOutput) TryDispose(() => process.StandardOutput);
        if (process.StartInfo.RedirectStandardError) TryDispose(() => process.StandardError);
    }

    private static void TryDispose(Func<IDisposable> stream)
    {
        try { stream().Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // never started, or already closed
        }
    }
}
