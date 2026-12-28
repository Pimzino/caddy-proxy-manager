using System.Text.Json;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using CaddyManager.Platform.Binary;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaddyManager.Platform.Background;

/// <summary>
/// Checks the manager's release repository (BinarySettings.ManagerReleaseRepo, empty = the official repository) for a newer
/// Caddy Proxy Manager every BinarySettings.CheckIntervalHours, unless BinarySettings.CheckManagerUpdates is off, and raises
/// "manager-update-available:&lt;ver&gt;" (alert rule "updateAvailable") once per version. Never installs anything. Caddy itself
/// is not checked: its version comes with the manager (<see cref="PinnedCaddyUpdater"/>).
/// </summary>
public sealed class UpdateChecker(
    AppPaths paths,
    IStore store,
    CaddyBinaryManager binary,
    IServiceProvider services,
    ILogger<UpdateChecker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    private sealed record State(string? NotifiedManagerVersion = null);

    private string StateFile => Path.Combine(paths.DataDir, "caddy", "update-state.json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckOnceAsync(force: false, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Caddy Proxy Manager update check failed: {Error}", ex.Message);
                }
                await Task.Delay(Tick, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Runs one check if due (or always when <paramref name="force"/>). Returns the newer manager version found, if any.</summary>
    public async Task<string?> CheckOnceAsync(bool force, CancellationToken ct)
    {
        var settings = store.GetSettings<BinarySettings>();
        if (!settings.AutoCheckUpdates && !force) return null;
        var interval = TimeSpan.FromHours(Math.Clamp(settings.CheckIntervalHours, 1, 168));
        if (!force && settings.LastCheckedAt is { } last && DateTime.UtcNow - last < interval) return null;

        var found = await CheckManagerAsync(ct);
        settings = store.GetSettings<BinarySettings>();
        settings.LastCheckedAt = DateTime.UtcNow;
        store.SaveSettings(settings);
        return found;
    }

    /// <summary>
    /// Checks the manager's own release repository (unless BinarySettings.CheckManagerUpdates is off). Returns the newer
    /// version found, if any.
    /// </summary>
    public async Task<string?> CheckManagerAsync(CancellationToken ct)
    {
        if (!store.GetSettings<BinarySettings>().CheckManagerUpdates) return null;
        var latest = await binary.GetManagerLatestAsync(force: true, ct);
        var current = CaddyBinaryManager.ManagerVersion;
        if (latest is null || !CaddyVersion.IsNewer(latest.Version, current)) return null;
        var state = ReadState();
        if (!string.Equals(state.NotifiedManagerVersion, latest.Version, StringComparison.OrdinalIgnoreCase))
        {
            var msi = latest.Assets.FirstOrDefault(a => a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
            logger.LogInformation("Caddy Proxy Manager {Latest} is available (installed: {Installed})", latest.Version, current);
            var update = await binary.GetManagerUpdateAsync(force: false, ct);
            services.GetService<IEventSink>()?.Raise(update.CaddySecurityFixes ? EventSeverity.Warning : EventSeverity.Info, "update",
                $"Caddy Proxy Manager {latest.Version} is available (installed: {current})" +
                (update.CaddySecurityFixes ? " and fixes security problems in Caddy" : ""),
                (update.CaddyVersion is null ? "" : $"It installs Caddy {update.CaddyVersion} (this version: {CaddyVersion.Tested}).\n") +
                $"Release notes and downloads: {latest.Url}\n" +
                (msi is null ? "" : $"Installer: {msi.DownloadUrl}" + (msi.Sha256 is null ? "" : $" (SHA-256 {msi.Sha256})") + "\n") +
                "Upgrade by running the new MSI on this server (or install.ps1 from the zip); " +
                "settings, hosts and certificates are kept. Caddy keeps serving while the manager restarts; if the new version brings a new Caddy, Caddy then restarts once (a few seconds).",
                key: $"manager-update-available:{latest.Version}", alertRule: "updateAvailable");
            WriteState(state with { NotifiedManagerVersion = latest.Version });
        }
        return latest.Version;
    }

    private State ReadState()
    {
        try
        {
            return File.Exists(StateFile)
                ? JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile), JsonDefaults.Storage) ?? new State()
                : new State();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read {File}", StateFile);
            return new State();
        }
    }

    private void WriteState(State state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(state, JsonDefaults.Storage));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write {File}", StateFile);
        }
    }
}
