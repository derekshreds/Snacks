using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The <see cref="IPlaybackBinaries"/> a test hands one service — a stand-in ffmpeg or ffprobe, settable while the
///     service runs; a path left null is the real tool (<see cref="PlaybackBinaries.FfmpegPath"/> / <see cref="PlaybackBinaries.FfprobePath"/>).
/// </summary>
internal sealed class TestPlaybackBinaries : IPlaybackBinaries
{
    /// <summary> The ffmpeg to run; null = the real one. </summary>
    public string? Ffmpeg { get; set; }

    /// <summary> The ffprobe to run; null = the real one. </summary>
    public string? Ffprobe { get; set; }

    string IPlaybackBinaries.Ffmpeg => Ffmpeg ?? PlaybackBinaries.FfmpegPath;

    string IPlaybackBinaries.Ffprobe => Ffprobe ?? PlaybackBinaries.FfprobePath;

    /// <summary>
    ///     Registers <typeparamref name="TService"/> built with these binaries (every other dependency from the container), so only
    ///     that service runs the stand-in. Call it before the module's registration: the module's <c>TryAdd</c> then keeps it.
    /// </summary>
    /// <typeparam name="TService"> The service that runs the stand-in. </typeparam>
    /// <param name="services"> The test host's services. </param>
    public IServiceCollection For<TService>(IServiceCollection services) where TService : class
        => services.AddSingleton(sp => ActivatorUtilities.CreateInstance<TService>(sp, this));
}
