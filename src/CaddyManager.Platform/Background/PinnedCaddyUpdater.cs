using CaddyManager.Core;
using CaddyManager.Core.Contracts;
using CaddyManager.Core.Models;
using CaddyManager.Platform.Binary;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaddyManager.Platform.Background;

/// <summary>
/// Brings Caddy to the version this manager is pinned to (<see cref="CaddyVersion.Tested"/>) after the manager was updated:
/// once per pin, through the same verified install as a manual one (validate, swap, restore on failure), and only forwards.
/// It leaves Caddy alone when an administrator chose another binary while this pin was in force (upload, rollback), when
/// the installed one is newer, or when it has plugins the published build lacks (a warning event then asks for an upload).
/// A failed download is retried; a Caddy that rejects the configuration or does not start is not.
/// </summary>
public sealed class PinnedCaddyUpdater(
    CaddyBinaryManager binary,
    CaddyBootstrapper bootstrapper,
    IStore store,
    IJobRunner jobs,
    IServiceProvider services,
    ILogger<PinnedCaddyUpdater> logger) : BackgroundService
{
    /// <summary>Waits between download attempts; after the last one the next manager start tries again.</summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

    public const string UploadNeededKey = "caddy-pin-upload-needed";

    internal enum Outcome { Settled, Retry, NotPossible }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await bootstrapper.Completion.WaitAsync(stoppingToken);
            for (var attempt = 0; ; attempt++)
            {
                if (await TryOnceAsync(stoppingToken) != Outcome.Retry || attempt >= RetryDelays.Length) return;
                await Task.Delay(RetryDelays[attempt], stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Updating Caddy to the version of this manager failed");
        }
    }

    internal async Task<Outcome> TryOnceAsync(CancellationToken ct)
    {
        if (binary.PinSettled) return Outcome.Settled;
        var installed = await binary.GetInstalledAsync(ct);
        if (installed is null) return Outcome.NotPossible; // the bootstrapper or an upload installs it, which settles the pin
        // A build without a release version ("(devel)") was put there by hand and cannot be compared.
        if (!CaddyVersion.TryParse(installed.Version, out _) || !CaddyVersion.IsNewer(CaddyVersion.Tested, installed.Version))
        {
            if (CaddyVersion.Compare(installed.Version, CaddyVersion.Tested) != 0)
                logger.LogWarning("Caddy {Installed} is installed; this version of the manager is tested with {Pinned}", installed.Version, CaddyVersion.Tested);
            binary.SettlePin();
            return Outcome.Settled;
        }

        // Installed plugins count too: an uploaded build may carry some that were never added to the list.
        var plugins = store.GetSettings<BinarySettings>().Plugins.Select(CaddyOutputParser.PackageWithoutVersion).Concat(installed.Plugins)
            .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var downloaded = false;
        JobInfo job;
        try
        {
            job = binary.StartInstall(CaddyVersion.Tested, plugins, "app-update", () => downloaded = true);
        }
        catch (InvalidOperationException ex) when (binary.CanStartJob)
        {
            logger.LogWarning("Caddy stays at {Installed}: {Reason}", installed.Version, ex.Message);
            services.GetService<IEventSink>()?.Raise(EventSeverity.Warning, "update",
                $"Caddy was not updated from {installed.Version} to {CaddyVersion.Tested}", ex.Message, key: UploadNeededKey, alertRule: "updateAvailable");
            return Outcome.NotPossible;
        }
        catch (InvalidOperationException)
        {
            return Outcome.Retry; // another install job is running; a successful one settles the pin
        }
        logger.LogInformation("Updating Caddy from {Installed} to {Pinned}, the version of this manager (job {Job})", installed.Version, CaddyVersion.Tested, job.Id);
        services.GetService<IAuditLog>()?.Record("install-started", "caddyBinary", job.Id, CaddyVersion.Tested,
            $"Automatic update from {installed.Version} after the manager was updated");
        while (jobs.Get(job.Id) is { State: JobState.Running }) await Task.Delay(500, ct);
        if (jobs.Get(job.Id) is { State: JobState.Succeeded }) return Outcome.Settled;
        if (!downloaded) return Outcome.Retry;
        // This Caddy does not work here (the job raised the event with the reason): trying again would only interrupt the sites again.
        binary.SettlePin();
        return Outcome.Settled;
    }
}
