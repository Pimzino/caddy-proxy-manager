using CaddyManager.Core;
using CaddyManager.Core.Contracts;
using CaddyManager.Platform.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CaddyManager.Platform.Background;

/// <summary>Restarts Caddy with its new environment after an applied configuration changed what it needs there.</summary>
public sealed class CaddyEnvironmentWatcher(CaddyEnvironmentSync sync, IServiceProvider services) : IHostedService
{
    private IConfigChangeFeed? _feed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await sync.FollowSettingsAsync();
        _feed = services.GetService<IConfigChangeFeed>();
        if (_feed is not null) _feed.Applied += OnApplied;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_feed is not null) _feed.Applied -= OnApplied;
        return Task.CompletedTask;
    }

    private void OnApplied(ApplyResult result, string reason) => _ = Task.Run(sync.FollowSettingsAsync);
}
