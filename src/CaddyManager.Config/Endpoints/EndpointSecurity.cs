using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Certificates;
using CaddyManager.Config.Validation;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CaddyManager.Config.Endpoints;

/// <summary>
/// Replicated resources (hosts, streams, access lists, certificates, Caddy settings) are read-only on a managed cluster
/// node: their mutating endpoints answer ApiResults.RejectIfManagedNode (409 "Managed by the cluster primary").
/// </summary>
internal static class NodeGuard
{
    public static TBuilder RejectOnManagedNode<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            ApiResults.RejectIfManagedNode(context.HttpContext.RequestServices) ?? await next(context));
}

/// <summary>Role checks inside endpoints whose route policy is broader than one of their operations.</summary>
internal static class EndpointSecurity
{
    /// <summary>True when the caller satisfies the Admin policy (as registered by the Ops module).</summary>
    public static async Task<bool> IsAdminAsync(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated != true) return false;
        var auth = http.RequestServices.GetService<IAuthorizationService>();
        if (auth is null) return false;
        return (await auth.AuthorizeAsync(http.User, Policies.Admin)).Succeeded;
    }

    public static IResult Forbidden(string detail) =>
        Results.Problem(title: "Not allowed for your role", detail: detail, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>A host as non-administrators see it (secrets in advanced routes masked).</summary>
    public static SiteHost ForViewer(SiteHost h)
    {
        var redacted = ConfigRedactor.RedactRoutes(h.AdvancedRoutesJson);
        if (ReferenceEquals(redacted, h.AdvancedRoutesJson)) return h;
        h.AdvancedRoutesJson = redacted;
        return h;
    }

    /// <summary>The guard for the current Caddy and UI settings (UI ports protected only when includeUi — i.e. for non-admins).</summary>
    public static LocalEndpointGuard Guard(IStore store, bool includeUi = true) =>
        LocalEndpointGuard.Create(store.GetSettings<CaddySettings>(), store.GetSettings<UiSettings>(), includeUi);

    /// <summary>Configured certificate store root.</summary>
    public static string CertificateStore(HttpContext http) =>
        http.RequestServices.GetRequiredService<CertificateFileStore>().StoreRoot;

    /// <summary>The shared file-system Caddy storage folder when that backend is used (never served as a static root).</summary>
    public static string? SharedStorage(HttpContext http) =>
        Services.CaddyStorage.SharedStorageRoot(http.RequestServices.GetRequiredService<IStore>().GetSettings<CaddySettings>());

    /// <summary>
    /// Privilege boundaries for a host (after field validation): advanced routes are admin-only, static roots may not
    /// expose protected folders, upstreams and advanced-route dials may not target the Caddy admin API or the manager UI.
    /// </summary>
    public static async Task<IResult?> CheckHostAsync(HttpContext http, SiteHost host, SiteHost? existing, IStore store, string fieldPrefix = "")
    {
        var isAdmin = await IsAdminAsync(http);
        // Non-administrators receive advanced routes with secrets masked; sending that form back means "unchanged".
        if (!isAdmin && existing?.AdvancedRoutesJson is { } stored && host.AdvancedRoutesJson is not null &&
            !AdvancedRoutesChanged(host.AdvancedRoutesJson, ConfigRedactor.RedactRoutes(stored)))
            host.AdvancedRoutesJson = stored;
        if (!isAdmin && AdvancedRoutesChanged(host.AdvancedRoutesJson, existing?.AdvancedRoutesJson))
            return Forbidden("Only administrators can add or change advanced routes (raw Caddy JSON), because they bypass the manager's safety checks.");

        if (await CheckPlaceholdersAsync(http, host, existing) is { } denied) return denied;
        if (!isAdmin && ServerDataProblem(host, existing) is { } serverData) return Forbidden(serverData);

        // SRV records name their own ports, so they could lead to the Caddy admin API, which no check here can foresee.
        if (!isAdmin && SrvUpstreams(host).Except(existing is null ? [] : SrvUpstreams(existing)).Any())
            return Forbidden("Only administrators can add or change upstreams from SRV records, because the records can point to any port, including Caddy's admin API on this server.");

        // These decide which file PHP runs, and with which settings (PHP_VALUE, SCRIPT_FILENAME, ...).
        if (!isAdmin && host.Php is { } php && (!SameMap(php.Env, existing?.Php?.Env) || !string.Equals(php.RootPath, existing?.Php?.RootPath, StringComparison.Ordinal)))
            return Forbidden("Only administrators can change the PHP variables and the folder as PHP sees it.");

        var v = new Validator();
        var paths = http.RequestServices.GetRequiredService<AppPaths>();
        if (host.Kind == HostKind.Static)
        {
            // An administrator's UNC root stays editable for operators as long as they keep it unchanged.
            var rootUnchanged = existing is { Kind: HostKind.Static } &&
                                string.Equals(existing.RootPath?.Trim(), host.RootPath?.Trim(), StringComparison.OrdinalIgnoreCase);
            var problem = PathGuard.CheckStaticRoot(host.RootPath, paths, CertificateStore(http), isAdmin || rootUnchanged, SharedStorage(http));
            if (problem is { Status: 403 }) return Forbidden(problem.Message);
            if (problem is not null) v.Add(fieldPrefix + "rootPath", problem.Message);
        }
        var known = existing is null ? [] : WebsiteValidation.PublishedFiles(existing.ErrorPages, existing.Files).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, path) in WebsiteValidation.PublishedFiles(host.ErrorPages, host.Files))
        {
            var problem = PathGuard.CheckStaticRoot(WebsiteValidation.FolderOf(path), paths, CertificateStore(http), isAdmin || known.Contains(path), SharedStorage(http));
            if (problem is { Status: 403 }) return Forbidden("Only administrators can use files on a network share (UNC path).");
            if (problem is not null) v.Add(fieldPrefix + field, problem.Message);
        }
        foreach (var (field, message) in TargetProblems(host, Guard(store, includeUi: !isAdmin)))
            v.Add(fieldPrefix + field, message);
        return v.IsValid ? null : v.ToResult();
    }

    /// <summary>
    /// Caddy replaces {file.*} and {env.*} by a file or a variable of this server, which it reads as LocalSystem. Only
    /// administrators may add one, in any text of a host, stream or access list; an existing one stays while its field does.
    /// </summary>
    public static async Task<IResult?> CheckPlaceholdersAsync<T>(HttpContext http, T next, T? existing) where T : class
    {
        var added = ServerPlaceholders.Find(next).Except(existing is null ? [] : ServerPlaceholders.Find(existing)).Any();
        return added && !await IsAdminAsync(http)
            ? Forbidden("Only administrators can add or change the placeholders {file.…} and {env.…}, because they show files and variables of this server.")
            : null;
    }

    /// <summary>
    /// What else shows data of this server, or sends an administrator's placeholder somewhere, and so is not for operators:
    /// Go templates can read every environment variable, and a new upstream receives the headers that are already there.
    /// </summary>
    private static string? ServerDataProblem(SiteHost host, SiteHost? existing)
    {
        if (host.Enabled && existing is { Enabled: false } && ServerPlaceholders.UsedBy(host)) return EnableProblem;
        if (host.Kind == HostKind.Static)
        {
            var on = host.Templates is { Enabled: true };
            if (on && (!Same(host.Templates, existing?.Templates) || !string.Equals(host.RootPath, existing?.RootPath, StringComparison.OrdinalIgnoreCase)
                       || host.BrowsePlainTimeFormat != existing?.BrowsePlainTimeFormat))
                return "Only administrators can turn templates on, change them, or change the root folder or time format of a site that uses them, because templates can show variables of this server.";
            if (on && !Same(AnswerTexts(host), AnswerTexts(existing)))
                return "Only administrators can change the texts of URL rules and error pages on a site that uses templates, because a template can include such an answer and run it.";
            if (host.Files?.BrowseTemplatePath is { } page && !string.Equals(page, existing?.Files?.BrowseTemplatePath, StringComparison.OrdinalIgnoreCase))
                return "Only administrators can choose a listing page, because it is a template and can show variables of this server.";
        }
        // Whatever kind it is now: the headers of a proxy host stay stored when its kind changes, and are sent again after.
        if (existing is not null && ServerPlaceholders.Find(existing).Count > 0 && !Same(Destinations(host), Destinations(existing)))
            return "This host contains a placeholder {file.…} or {env.…}, which stands for a file or variable of the server. Only administrators can change its kind, upstreams, locations and health check, because they decide who receives it.";
        return null;
    }

    public const string EnableProblem = "Only administrators can enable this host, because it uses templates, a listing page of its own or the placeholders {file.…} or {env.…}, which show files and variables of this server.";

    private static object Destinations(SiteHost h) => new
    {
        h.Kind, h.Upstreams, h.Locations, h.UpstreamOptions, h.HealthCheck, h.LoadBalancing, h.Balancing, h.UpstreamHostHeader, h.UpstreamTlsInsecure, h.UpstreamNtlm,
        HostHeader = (h.RequestHeaders ?? []).Where(r => r.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)),
    };

    private static object AnswerTexts(SiteHost? h) => new
    {
        Rules = (h?.UrlRules ?? []).Select(r => r.Body).Where(b => !string.IsNullOrEmpty(b)),
        Pages = (h?.ErrorPages ?? []).Select(p => p.Body).Where(b => !string.IsNullOrEmpty(b)),
    };

    /// <summary>Equal as the API shows them. Password inputs are left out: they are empty when nothing changes.</summary>
    private static bool Same(object? a, object? b)
    {
        return JsonNode.DeepEquals(Plain(a), Plain(b));

        static JsonNode? Plain(object? value)
        {
            var node = JsonSerializer.SerializeToNode(value, JsonDefaults.Api);
            Strip(node);
            return node;
        }

        static void Strip(JsonNode? node)
        {
            if (node is JsonObject o)
            {
                foreach (var key in o.Select(x => x.Key).Where(k => k.EndsWith("Password", StringComparison.OrdinalIgnoreCase) || k.EndsWith("Secret", StringComparison.OrdinalIgnoreCase)).ToList()) o.Remove(key);
                foreach (var (_, child) in o) Strip(child);
            }
            else if (node is JsonArray array)
                foreach (var child in array) Strip(child);
        }
    }

    private static bool SameMap(Dictionary<string, string> a, Dictionary<string, string>? b) =>
        a.Count == (b?.Count ?? 0) && a.All(x => b!.TryGetValue(x.Key, out var y) && y == x.Value);

    /// <summary>Upstream / location / advanced-route targets that point at protected endpoints on this server.</summary>
    public static IEnumerable<(string Field, string Message)> TargetProblems(SiteHost host, LocalEndpointGuard guard)
    {
        if (host.Kind == HostKind.Proxy)
        {
            for (var i = 0; i < host.Upstreams.Count; i++)
                if (guard.Check(host.Upstreams[i].Host, host.Upstreams[i].Port) is { } m) yield return ($"upstreams[{i}].host", m);
            for (var l = 0; l < host.Locations.Count; l++)
                for (var i = 0; i < host.Locations[l].Upstreams.Count; i++)
                    if (guard.Check(host.Locations[l].Upstreams[i].Host, host.Locations[l].Upstreams[i].Port) is { } m)
                        yield return ($"locations[{l}].upstreams[{i}].host", m);
        }
        if (host.Kind == HostKind.Proxy)
        {
            if (host.HealthCheck is { Enabled: true, Port: int port })
                foreach (var u in host.Upstreams)
                    if (guard.Check(u.Host, port) is { } m) yield return ("healthCheck.port", m);
            foreach (var (field, o) in host.Locations.Select((l, i) => ($"locations[{i}].upstreamOptions", l.UpstreamOptions)).Prepend(("upstreamOptions", host.UpstreamOptions)))
            {
                foreach (var (source, i) in (o?.DnsSources() ?? []).Select((d, i) => (d, i)))
                    if (source.Kind == DynamicUpstreamKind.A && guard.Check(source.Name, source.Port) is { } dm)
                        yield return (field + (i == 0 ? ".dynamic" : $".additionalDynamic[{i - 1}]") + ".name", dm);
                if (o is { ForwardProxy: ForwardProxyMode.Url } && Generation.CaddyConfigGenerator.ForwardProxyUrlError(o.ForwardProxyUrl) is null
                    && Generation.CaddyConfigGenerator.CheckForwardProxy(o.ForwardProxyUrl!, guard) is { } pm)
                    yield return (field + ".forwardProxyUrl", pm);
            }
        }
        foreach (var address in host.Php?.Addresses ?? [])
            if (FastCgiProbe.TryParseAddress(address, out var phpHost, out var phpPort) && guard.Check(phpHost, phpPort) is { } phpProblem) yield return ("php.addresses", phpProblem);
        foreach (var m in guard.CheckRoutesJson(host.AdvancedRoutesJson))
            yield return ("advancedRoutesJson", m);
    }

    private static List<string> SrvUpstreams(SiteHost h) => h.AllUpstreamOptions().SelectMany(o => o.DnsSources())
        .Where(d => d.Kind == DynamicUpstreamKind.Srv).Select(d => (d.Name ?? "").Trim().TrimEnd('.').ToLowerInvariant()).ToList();

    /// <summary>Semantic comparison (whitespace/formatting changes are not changes).</summary>
    public static bool AdvancedRoutesChanged(string? next, string? previous)
    {
        if (string.IsNullOrWhiteSpace(next)) next = null;
        if (string.IsNullOrWhiteSpace(previous)) previous = null;
        if (next is null || previous is null) return next != previous;
        try
        {
            return !System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(next), System.Text.Json.Nodes.JsonNode.Parse(previous));
        }
        catch (System.Text.Json.JsonException)
        {
            return !string.Equals(next.Trim(), previous.Trim(), StringComparison.Ordinal);
        }
    }

    /// <summary>Enabled hosts and streams that would target a protected endpoint under the given guard.</summary>
    public static List<string> ExistingTargetProblems(IStore store, LocalEndpointGuard guard)
    {
        var list = new List<string>();
        foreach (var h in store.Col<SiteHost>().FindAll().Where(h => h.Enabled))
        {
            var first = TargetProblems(h, guard).Select(p => p.Message).FirstOrDefault();
            if (first is not null) list.Add($"host '{h.Domains.FirstOrDefault() ?? h.Id}': {first}");
        }
        foreach (var l in store.Col<AccessList>().FindAll())
        {
            if (l.SignIn is { } s && guard.Check(s.Host, s.Port) is { } m)
                list.Add($"access list '{l.Name}': {m}");
        }
        foreach (var st in store.Col<StreamHost>().FindAll().Where(s => s.Enabled))
        {
            if (guard.Check(st.UpstreamHost, st.UpstreamPort) is { } m)
                list.Add($"stream {st.Protocol.ToString().ToLowerInvariant()}/{st.ListenPort}: {m}");
        }
        return list;
    }
}
