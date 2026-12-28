using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Services;

/// <summary>The OTEL_* variables for the collector set under Settings > Caddy > Tracing (none while nothing uses it).</summary>
public sealed class TelemetryEnvironmentSource(IStore store, ISecretProtector secrets) : ICaddyEnvironmentSource
{
    public IReadOnlyDictionary<string, string> GetVariables()
    {
        var s = store.GetSettings<CaddySettings>();
        return CaddyConfigGenerator.TelemetryEnvironment(s, SettingsSecrets.Read(s, secrets).TracingHeaders);
    }
}
