using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Models;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     The playback environment a node offers: the media server's <see cref="PlaybackCapabilityProbe"/> result
///     (the encoders it chose, filters, <c>-version</c> line and build hash) with the node's
///     <see cref="ClusterConfig.PlaybackEncoder"/> preference applied, plus its ffmpeg's hwaccels. Pure parts are static.
/// </summary>
public static class NodePlaybackEnvironment
{
    /// <summary>
    ///     <paramref name="environment"/> as a node with <paramref name="preference"/> offers it: <c>auto</c> unchanged;
    ///     <c>software</c> keeps only libx264 (when the build has it) as the H.264 encoder, no hardware HEVC, and drops every GPU
    ///     filter, so no hardware tone mapper is validated or offered either (the GPU stays with batch work).
    /// </summary>
    /// <param name="environment"> The probed environment. </param>
    /// <param name="preference"> <see cref="ClusterConfig.EffectivePlaybackEncoder"/>. </param>
    /// <param name="hasLibx264"> Whether the build has libx264. </param>
    public static PlaybackEnvironment ApplyPreference(PlaybackEnvironment environment, string preference, bool hasLibx264)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.Equals(preference, ClusterConfig.PlaybackEncoderSoftware, StringComparison.Ordinal)) return environment;
        var filters = environment.Filters.Where(f => !ClusterPlaybackProtocol.HardwareFilters.Contains(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return environment with
        {
            Capabilities = environment.Capabilities with
            {
                H264Encoder = hasLibx264 ? PlaybackEncoders.Libx264 : null,
                HevcEncoder = null,
            },
            Filters = filters,
            // No GPU vendor encoder either, so neither its device nor a fallback beside it.
            EncoderDevices = new Dictionary<string, PlaybackEncoderDevice>(StringComparer.Ordinal),
            FallbackH264   = null,
        };
    }

    /// <summary> Parses <c>ffmpeg -hide_banner -hwaccels</c>: the method names after the header line, lower-case. </summary>
    /// <param name="output"> Its standard output. </param>
    public static IReadOnlyList<string> ParseHwAccels(string? output)
    {
        if (string.IsNullOrEmpty(output)) return [];
        var names = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Length > 32 || line.Contains(':', StringComparison.Ordinal)) continue;
            if (!line.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
            var name = line.ToLowerInvariant();
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }
        return names;
    }

    /// <summary> Runs <c>ffmpeg -hide_banner -hwaccels</c> (10 s limit); empty when it cannot run. Never throws. </summary>
    /// <param name="ffmpeg"> The ffmpeg executable. </param>
    /// <param name="cancellationToken"> Stops it. </param>
    public static async Task<IReadOnlyList<string>> HwAccelsAsync(string ffmpeg, CancellationToken cancellationToken)
    {
        try
        {
            // One MediaProcess run (10 s; a killed run is waited for, boundedly).
            var output = new CapturedOutput();
            var run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = ffmpeg, Arguments = ["-hide_banner", "-hwaccels"], RedirectStandardInput = false,
                Timeout = TimeSpan.FromSeconds(10), ReadOutput = output.ReadAsync,
            }, cancellationToken).ConfigureAwait(false);
            if (run.End == MediaProcessEnd.Cancelled) cancellationToken.ThrowIfCancellationRequested();
            return run.End == MediaProcessEnd.Exited ? ParseHwAccels(output.Text) : [];
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return [];
        }
    }
}
