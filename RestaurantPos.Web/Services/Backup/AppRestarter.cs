using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace RestaurantPos.Web.Services.Backup;

public enum RestartMode
{
    /// <summary>
    /// Nothing restarts the app. Caches are flushed, the overlay stays up, and the owner is told
    /// to restart. The honest default until the app runs as a service.
    /// </summary>
    Manual,

    /// <summary>
    /// Running as a Windows Service with recovery set to restart. The process exits with a
    /// failure code and the service control manager starts it again.
    /// </summary>
    Service,

    /// <summary>
    /// Started from a shortcut. Spawns a detached copy that waits for this process to release the
    /// port, then exits.
    /// </summary>
    Relaunch
}

/// <summary>
/// How the app comes back after a restore. Behind an interface because the answer depends
/// entirely on how the app was started, and nothing in the restore path should care.
/// </summary>
public interface IAppRestarter
{
    /// <summary>False in Manual mode. The page says so rather than promising a restart.</summary>
    bool CanRestart { get; }

    /// <summary>What the owner is told to expect.</summary>
    string Description { get; }

    Task RestartAsync(CancellationToken ct = default);
}

/// <summary>
/// Everything in memory that outlived the database underneath it. Run in every mode, because it
/// is the difference between "stale until restart" and "wrong until restart".
/// </summary>
public sealed class CacheFlusher(
    PrintingSettingsStoreReloader printing,
    BackupSettingsStore backup,
    ILogger<CacheFlusher> logger)
{
    public async Task FlushAsync(CancellationToken ct = default)
    {
        // Pooled connections point at a database that has just had every object dropped and
        // recreated. Npgsql cannot know that; clearing the pool is what forces fresh ones.
        NpgsqlConnection.ClearAllPools();

        try
        {
            await printing.ReloadAsync(ct);
            await backup.ReloadAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't reload settings after a restore");
        }
    }
}

/// <summary>
/// Indirection so the backup namespace does not take a hard dependency on the printing one.
/// Registered in Program.cs against the real store.
/// </summary>
public sealed class PrintingSettingsStoreReloader(Func<CancellationToken, Task> reload)
{
    public Task ReloadAsync(CancellationToken ct = default) => reload(ct);
}

public sealed class AppRestarter : IAppRestarter
{
    private readonly RestartMode _mode;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly MaintenanceState _maintenance;
    private readonly ILogger<AppRestarter> _logger;

    public AppRestarter(
        IOptions<BackupOptions> options,
        IHostApplicationLifetime lifetime,
        MaintenanceState maintenance,
        ILogger<AppRestarter> logger)
    {
        _mode = options.Value.RestartMode;
        _lifetime = lifetime;
        _maintenance = maintenance;
        _logger = logger;
    }

    public bool CanRestart => _mode != RestartMode.Manual;

    public string Description => _mode switch
    {
        RestartMode.Service => "The till will restart itself and come back in a few seconds.",
        RestartMode.Relaunch => "The till will close and reopen on its own.",
        _ => "Close and reopen the till application to finish."
    };

    public Task RestartAsync(CancellationToken ct = default)
    {
        switch (_mode)
        {
            case RestartMode.Service:
                _logger.LogWarning("Exiting so the service manager restarts the app");

                // Delayed so this request can finish and the browser can render the overlay
                // before the socket closes underneath it.
                _ = ExitForServiceRestartAsync(TimeSpan.FromSeconds(2));
                break;

            case RestartMode.Relaunch:
                Relaunch();

                _ = StopAfterAsync(TimeSpan.FromSeconds(2));
                break;

            default:
                _maintenance.AwaitRestart(
                    "The restore finished. Close and reopen the till application to finish.");
                break;
        }

        return Task.CompletedTask;
    }

    private async Task StopAfterAsync(TimeSpan delay)
    {
        await Task.Delay(delay);

        _lifetime.StopApplication();
    }

    /// <summary>
    /// StopApplication() is a clean stop: the service reports "stopped" to Windows, and recovery
    /// actions never fire for a service that stopped cleanly, so the till would stay down.
    /// Recovery only runs when the service ends in failure, which is what a non-zero exit code
    /// is (the installer also sets the service's failure flag, so a non-zero exit counts even if
    /// the host manages to report "stopped" on the way out). This is the pattern Microsoft
    /// documents for getting a .NET Windows service restarted by recovery.
    /// </summary>
    private static async Task ExitForServiceRestartAsync(TimeSpan delay)
    {
        await Task.Delay(delay);

        Environment.Exit(1);
    }

    /// <summary>
    /// The child waits before starting, because this process still holds the listening port for
    /// a second or two after StopApplication returns. Without the wait the new copy dies on a
    /// bind error and the till never comes back.
    /// </summary>
    private void Relaunch()
    {
        var exe = Environment.ProcessPath;

        if (exe is null)
        {
            _logger.LogError("Couldn't find the current executable path; not relaunching");
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("cmd.exe")
                {
                    Arguments = $"/c timeout /t 8 /nobreak > nul && \"{exe}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo("/bin/sh")
                {
                    Arguments = $"-c \"sleep 8; '{exe}'\"",
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }

            _logger.LogWarning("Relaunch scheduled for {Exe}", exe);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't schedule a relaunch");

            _maintenance.AwaitRestart(
                "The restore finished, but the till couldn't restart itself. " +
                "Close and reopen the application.");
        }
    }
}