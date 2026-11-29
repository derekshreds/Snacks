using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Catalog.Providers.Tmdb;

namespace Snacks.MediaServer.Catalog.Providers;

/// <summary> Why matching can or cannot run. </summary>
public enum MetadataProviderState
{
    /// <summary> A provider is available. </summary>
    Ready,

    /// <summary> The media server's "Fetch titles and artwork from TMDB" setting is off (and demo mode is off). </summary>
    Disabled,

    /// <summary> The key entered under Settings → Connections → TMDb cannot be sent (or no built-in token is in effect). </summary>
    NotConfigured,

    /// <summary> TMDB rejected the current key (401/403). </summary>
    CredentialsRejected,

    /// <summary> Demo mode is on but its fixture folder is missing or unreadable (the network is never used instead). </summary>
    DemoFixturesMissing,
}

/// <summary> The active provider and the admin-facing reason when there is none. </summary>
/// <param name="Provider"> The provider to use, or <see langword="null"/> when matching must be skipped. </param>
/// <param name="State"> Availability. </param>
/// <param name="Message"> One sentence for the admin (warning banner / log); credential-free. </param>
/// <param name="DemoMode"> <see langword="true"/> when <c>SNACKS_DEMO_MODE</c> selected the fixture provider. </param>
public sealed record MetadataProviderSelection(IMediaMetadataProvider? Provider, MetadataProviderState State, string Message, bool DemoMode)
{
    /// <summary> <see langword="true"/> when matching can run (<see cref="Provider"/> set and <see cref="State"/> ready). </summary>
    public bool CanMatch => Provider != null && State == MetadataProviderState.Ready;
}

/// <summary> Chooses the metadata provider for a matching pass (<see cref="MetadataProviderSelector"/>; tests substitute a fake). </summary>
public interface IMetadataProviderSelector
{
    /// <summary> The provider to use now (cheap; call it once per pass). </summary>
    MetadataProviderSelection Select();
}

/// <summary>
///     Chooses the metadata provider for each matching pass (cheap; call it per pass):
///     <list type="number">
///         <item><c>SNACKS_DEMO_MODE=1</c> → <see cref="FixtureMetadataProvider"/> over <c>SNACKS_DEMO_FIXTURES</c>, even when
///         a TMDB key is configured. A missing fixture folder yields no provider (never the network).</item>
///         <item>Otherwise TMDB, with the user's key or Snacks' built-in token, while the media server's TMDB setting is on and the key was not rejected.</item>
///         <item>Otherwise no provider: items stay <c>local</c> and the admin sees <see cref="MetadataProviderSelection.Message"/>.</item>
///     </list>
///     A <see cref="MetadataProviderState.CredentialsRejected"/> selection still carries the TMDB provider (an admin
///     "Refresh" may retry it), but <see cref="MetadataProviderSelection.CanMatch"/> is false so the background
///     worker pauses.
/// </summary>
public sealed class MetadataProviderSelector : IMetadataProviderSelector
{
    private readonly TmdbMetadataProvider _tmdb;
    private readonly MediaServerSettingsStore _settings;
    private readonly object _fixturesLock = new();
    private (string Root, DateTime MoviesStamp, DateTime TvStamp, FixtureMetadataProvider Provider)? _fixtures;

    /// <summary> Creates the selector. </summary>
    /// <param name="tmdb"> The TMDB provider. </param>
    /// <param name="settings"> Media server settings (the demo fixtures answer in the configured metadata language). </param>
    public MetadataProviderSelector(TmdbMetadataProvider tmdb, MediaServerSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(tmdb);
        ArgumentNullException.ThrowIfNull(settings);
        _tmdb     = tmdb;
        _settings = settings;
    }

    /// <summary> The provider to use now. </summary>
    public MetadataProviderSelection Select()
    {
        if (DemoMode.IsEnabled)
        {
            var directory = DemoMode.FixturesDirectory;
            if (directory == null)
                return new(null, MetadataProviderState.DemoFixturesMissing,
                           $"Demo mode is on but {DemoMode.FixturesVariable} is not set; titles are not matched.", true);
            var fixtures = LoadFixtures(directory, out var error);
            return fixtures != null
                ? new(fixtures, MetadataProviderState.Ready, $"Demo mode: metadata comes from the fixtures in {directory}.", true)
                : new(null, MetadataProviderState.DemoFixturesMissing, $"Demo mode is on but the fixtures could not be loaded: {error}", true);
        }

        return _tmdb.Availability switch
        {
            TmdbAvailability.Ready => new(_tmdb, MetadataProviderState.Ready, "Metadata comes from TMDB.", false),
            TmdbAvailability.Disabled => new(null, MetadataProviderState.Disabled, TmdbMetadataProvider.TurnedOffMessage, false),
            TmdbAvailability.NotConfigured => new(null, MetadataProviderState.NotConfigured,
                "The TMDB key under Settings → Connections → TMDb can't be used. Fix it, or clear it to use Snacks' built-in TMDB key.", false),
            _ => new(_tmdb, MetadataProviderState.CredentialsRejected,
                _tmdb.UsesBuiltInCredential
                    ? TmdbMetadataProvider.BuiltInRejectedMessage
                    : "TMDB rejected the API key under Settings → Integrations; matching is paused until it is fixed.", false),
        };
    }

    /// <summary> Loads (or reuses) the fixture provider for <paramref name="directory"/>; reloads when a fixture file changes. </summary>
    private FixtureMetadataProvider? LoadFixtures(string directory, out string? error)
    {
        error = null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var (movies, tv) = FixtureMetadataProvider.FixtureFiles(root);
            var moviesStamp = File.Exists(movies) ? File.GetLastWriteTimeUtc(movies) : DateTime.MinValue;
            var tvStamp     = File.Exists(tv) ? File.GetLastWriteTimeUtc(tv) : DateTime.MinValue;
            lock (_fixturesLock)
            {
                if (_fixtures is { } cached && cached.Root == root && cached.MoviesStamp == moviesStamp && cached.TvStamp == tvStamp)
                    return cached.Provider;
                var provider = FixtureMetadataProvider.Load(root, _settings);
                _fixtures = (root, moviesStamp, tvStamp, provider);
                Log.Information("Media server: demo mode — loaded {Movies} movie and {Shows} show fixtures", provider.MovieCount, provider.ShowCount);
                return provider;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex is InvalidDataException ? ex.Message : "the folder could not be read.";
            return null;
        }
    }
}
