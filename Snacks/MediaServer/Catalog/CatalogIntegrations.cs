using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.Catalog;

/// <summary>
///     The transcoder integration settings the catalog reads (Settings → Integrations): the TMDB key and the
///     Sonarr/Radarr connections. The catalog never writes them and never logs their secrets.
/// </summary>
public interface ICatalogIntegrations
{
    /// <summary> TMDB key and switch. </summary>
    TmdbIntegration Tmdb { get; }

    /// <summary> Radarr connection. </summary>
    ArrIntegration Radarr { get; }

    /// <summary> Sonarr connection. </summary>
    ArrIntegration Sonarr { get; }

    /// <summary> fanart.tv key for music artwork (empty: fanart.tv is skipped). </summary>
    FanartTvIntegration FanartTv => new();

    /// <summary> The user's TheAudioDB key for music artwork (empty: Snacks' built-in free key). </summary>
    TheAudioDbIntegration TheAudioDb => new();
}

/// <summary> <see cref="ICatalogIntegrations"/> over the transcoder's <see cref="IntegrationService"/> (live, env overrides applied). </summary>
/// <param name="integrations"> The transcoder's integration service. </param>
public sealed class TranscoderCatalogIntegrations(IntegrationService integrations) : ICatalogIntegrations
{
    /// <inheritdoc/>
    public TmdbIntegration Tmdb => integrations.GetConfig().Tmdb ?? new TmdbIntegration();

    /// <inheritdoc/>
    public ArrIntegration Radarr => integrations.GetConfig().Radarr ?? new ArrIntegration();

    /// <inheritdoc/>
    public ArrIntegration Sonarr => integrations.GetConfig().Sonarr ?? new ArrIntegration();

    /// <inheritdoc/>
    public FanartTvIntegration FanartTv => integrations.GetConfig().FanartTv ?? new FanartTvIntegration();

    /// <inheritdoc/>
    public TheAudioDbIntegration TheAudioDb => integrations.GetConfig().TheAudioDb ?? new TheAudioDbIntegration();
}
