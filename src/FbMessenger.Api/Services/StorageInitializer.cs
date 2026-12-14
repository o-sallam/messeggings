using FbMessenger.Automation;

namespace FbMessenger.Api.Services;

/// <summary>
/// With PostgreSQL storage: creates schema fbm and its tables, retrying until the database answers, then restores
/// the saved Facebook login into the local browser profile. Until then the health check reports 503. On shutdown
/// (a redeploy), saves the login once more if it was used since the last save.
/// </summary>
public sealed class StorageInitializer : BackgroundService
{
    private readonly StateStorage _storage;
    private readonly SessionManager _session;
    private readonly ILogger<StorageInitializer> _logger;

    public StorageInitializer(StateStorage storage, SessionManager session, ILogger<StorageInitializer> logger)
    {
        _storage = storage;
        _session = session;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var status = _storage.Status;
        if (!_storage.UsesDatabase)
        {
            _logger.LogInformation("Storage: files in {Dir}", _storage.StateDir);
            return;
        }

        if (status.ConfigurationError is not null)
        {
            _logger.LogError("Storage: PostgreSQL cannot be used: {Error} The service stays unhealthy.", status.ConfigurationError);
            return;
        }

        _logger.LogInformation("Storage: PostgreSQL at {Host}:{Port}, schema {Schema}",
            status.DatabaseHost, status.DatabasePort, StateStorage.Schema);

        var delay = TimeSpan.FromSeconds(5);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _storage.EnsureSchemaAsync(token);
                status.Reachable = true;
                break;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                status.LastError = $"Database not reachable: {ex.Message}";
                _logger.LogError("Storage: could not prepare the database ({Error}); retrying in {Seconds}s",
                    ex.Message, delay.TotalSeconds);
                await Task.Delay(delay, token);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
            }
        }

        // Bring back the saved login before any job can use the browser.
        await _session.ProfileGate.WaitAsync(token);
        try
        {
            await _session.RestoreProfileAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            status.ProfileError = $"The stored login could not be restored: {ex.Message}";
            _logger.LogError("Storage: could not restore the Facebook login: {Error}", ex.Message);
        }
        finally
        {
            _session.ProfileGate.Release();
        }

        status.Ready = true;
        status.LastError = null;
        status.ReadyAtUtc = DateTime.UtcNow;
        _logger.LogInformation("✅ Storage ready (PostgreSQL, schema {Schema}); stored Facebook login: {Stored}",
            StateStorage.Schema, status.ProfileStored ? "yes" : "no");
    }

    public override async Task StopAsync(CancellationToken token)
    {
        await base.StopAsync(token);
        if (_storage.UsesDatabase && _storage.Status.Ready)
        {
            await _session.PersistProfileNowAsync(TimeSpan.FromSeconds(10));
        }
    }
}
