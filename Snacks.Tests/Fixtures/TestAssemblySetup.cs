using System.Runtime.CompilerServices;
using Snacks.Services.Tmdb;

namespace Snacks.Tests.Fixtures;

/// <summary> Process-wide setup that must be in place before any test runs. </summary>
internal static class TestAssemblySetup
{
    /// <summary>
    ///     No test sends Snacks' real built-in TMDB token: hosts and services built here fall back to no token at all
    ///     (TMDB reports a configuration problem instead of calling out). Tests of the built-in path pass a stand-in.
    /// </summary>
    [ModuleInitializer]
    internal static void WithholdTheBuiltInTmdbToken() => TmdbBuiltInCredential.Token = null;

    /// <summary>
    ///     No test sends Snacks' real fanart.tv project key: without a key in effect fanart.tv is skipped (no request at all).
    ///     Tests of the fanart.tv path set a stand-in.
    /// </summary>
    [ModuleInitializer]
    internal static void WithholdTheBuiltInFanartKey() => Snacks.MediaServer.Catalog.Music.FanartBuiltInCredential.Key = null;

    /// <summary>
    ///     No test sends TheAudioDB's free key: without a key in effect TheAudioDB is skipped (no request at all). Tests of the
    ///     TheAudioDB path set a stand-in.
    /// </summary>
    [ModuleInitializer]
    internal static void WithholdTheBuiltInAudioDbKey() => Snacks.MediaServer.Catalog.Music.AudioDbBuiltInCredential.Key = null;

    /// <summary>
    ///     No host built here reaches the real music sources (MusicBrainz and the others need no key that could be withheld):
    ///     music matching stays off unless a test opts in with its own fake network.
    /// </summary>
    [ModuleInitializer]
    internal static void WithholdTheMusicSources() => Snacks.MediaServer.Catalog.Music.MusicWeb.WithheldByDefault = true;
}
