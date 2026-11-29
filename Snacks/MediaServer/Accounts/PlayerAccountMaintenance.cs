using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     Keeps the credential tables bounded while the media server runs: hourly, deletes expired access tokens and devices
///     that were revoked or expired more than <see cref="PlayerAccountOptions.DeviceRetention"/> ago (their remaining tokens
///     first; other users' history rows that point at them keep their rows with the device cleared), then forgets their
///     in-memory touch bookkeeping. Nothing here changes what is valid — expired and revoked credentials already fail
///     validation.
/// </summary>
public sealed class PlayerAccountMaintenanceWorker : MediaServerBackgroundService
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly PlayerAccountLock                       _lock;
    private readonly PlayerAccountOptions                    _options;
    private readonly PlayerAuthenticator                     _authenticator;
    private readonly TimeProvider                            _clock;

    /// <summary> Creates the worker. </summary>
    public PlayerAccountMaintenanceWorker(
        MediaServerFeature                      feature,
        IDbContextFactory<MediaServerDbContext> contextFactory,
        PlayerAccountLock                       accountLock,
        PlayerAccountOptions                    options,
        PlayerAuthenticator                     authenticator,
        TimeProvider                            clock) : base(feature)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(accountLock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(clock);
        _contextFactory = contextFactory;
        _lock           = accountLock;
        _options        = options;
        _authenticator  = authenticator;
        _clock          = clock;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await SweepAsync(cancellationToken);
            await Task.Delay(_options.MaintenanceInterval, cancellationToken);
        }
    }

    /// <summary> One sweep. </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    /// <returns> Access tokens and devices deleted. </returns>
    public async Task<(int Tokens, int Devices)> SweepAsync(CancellationToken cancellationToken)
    {
        var now    = _clock.GetUtcNow().UtcDateTime;
        var cutoff = now - _options.DeviceRetention;
        using (await _lock.EnterAsync(cancellationToken))
        {
            await using var db          = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var tokens = await db.PlayerAccessTokens.Where(token => token.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);

            var stale = await db.PlayerDevices
                .Where(device => (device.RevokedAt != null && device.RevokedAt < cutoff) || device.ExpiresAt < cutoff)
                .Select(device => device.Id).ToArrayAsync(cancellationToken);
            var devices = 0;
            if (stale.Length > 0)
            {
                tokens += await db.PlayerAccessTokens.Where(token => stale.Contains(token.PlayerDeviceId)).ExecuteDeleteAsync(cancellationToken);
                await db.PlaybackHistory.Where(row => row.DeviceId != null && stale.Contains(row.DeviceId.Value))
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.DeviceId, (int?)null), cancellationToken);
                devices = await db.PlayerDevices.Where(device => stale.Contains(device.Id)).ExecuteDeleteAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            foreach (var deviceId in stale) _authenticator.ForgetDevice(deviceId);
            if (tokens > 0 || devices > 0)
                Log.Debug("Media server: removed {Tokens} expired access token(s) and {Devices} old device(s)", tokens, devices);
            return (tokens, devices);
        }
    }
}
