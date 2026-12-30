using CaddyManager.Config.Generation;
using CaddyManager.Config.Validation;
using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CaddyManager.Config.Endpoints;

/// <summary>Access list wire shape: passwords are write-only.</summary>
public sealed record AccessListDto
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool SatisfyAny { get; init; }
    public bool PassAuthToUpstream { get; init; }
    public List<IpRule> Rules { get; init; } = new();
    public List<AccessUserDto> Users { get; init; } = new();
    public SignInService? SignIn { get; init; }
    public List<string> BypassPaths { get; init; } = new();
    public bool AllowClientCertificate { get; init; }
    public string? Realm { get; init; }
    public PasswordHashing HashAlgorithm { get; init; }
    public bool DisablePasswordCache { get; init; }
    public int UsedBy { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <param name="Hashing">Hash of the stored password (null = no password).</param>
public sealed record AccessUserDto(string Username, bool HasPassword, PasswordHashing? Hashing = null);

public sealed record AccessListInput
{
    public string? Name { get; init; }
    public bool SatisfyAny { get; init; }
    public bool PassAuthToUpstream { get; init; }
    public List<IpRule>? Rules { get; init; }
    public List<AccessUserInput>? Users { get; init; }
    public SignInService? SignIn { get; init; }
    public List<string>? BypassPaths { get; init; }
    public bool AllowClientCertificate { get; init; }
    public string? Realm { get; init; }
    public PasswordHashing HashAlgorithm { get; init; }
    public bool DisablePasswordCache { get; init; }
}

public sealed record AccessUserInput
{
    public string? Username { get; init; }
    /// <summary>Plain-text password. Null/empty on PUT keeps the existing hash for that username.</summary>
    public string? Password { get; init; }
}

internal static class AccessListEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/access-lists").RequireAuthorization(Policies.Viewer);

        g.MapGet("/", (IStore store) =>
        {
            var hosts = store.Col<SiteHost>().FindAll().ToList();
            return Results.Ok(store.Col<AccessList>().FindAll()
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(a => ToDto(a, hosts)).ToList());
        });

        g.MapGet("/{id}", (string id, IStore store) =>
            store.Col<AccessList>().FindById(id) is { } a
                ? Results.Ok(ToDto(a, store.Col<SiteHost>().FindAll().ToList()))
                : ApiResults.NotFound("Access list"));

        g.MapPost("/", async (AccessListInput? body, IStore store, HttpContext http) =>
        {
            if (body is null) return ApiResults.BadRequest("An access list object is required.");
            var list = new AccessList { Id = Entity.NewId() };
            if (Apply(body, list, previous: null, await GuardAsync(http, store)) is { } problem) return problem;
            if (await EndpointSecurity.CheckPlaceholdersAsync(http, list, null) is { } denied) return denied;
            var col = store.Col<AccessList>();
            return await ConfigTransaction.RunAsync(http, $"Access list created: {list.Name}",
                persist: () => col.Insert(list),
                rollback: () => col.Delete(list.Id),
                onSuccess: apply =>
                {
                    ConfigTransaction.Audit(http, "created", "accessList", list.Id, list.Name);
                    return Results.Ok(new { item = ToDto(list, store.Col<SiteHost>().FindAll().ToList()), apply });
                });
        }).RequireAuthorization(Policies.Operator).RejectOnManagedNode();

        g.MapPut("/{id}", async (string id, AccessListInput? body, IStore store, HttpContext http) =>
        {
            if (body is null) return ApiResults.BadRequest("An access list object is required.");
            var col = store.Col<AccessList>();
            var existing = col.FindById(id);
            if (existing is null) return ApiResults.NotFound("Access list");
            var list = new AccessList { Id = id, CreatedAt = existing.CreatedAt };
            if (Apply(body, list, existing, await GuardAsync(http, store)) is { } problem) return problem;
            if (await EndpointSecurity.CheckPlaceholdersAsync(http, list, existing) is { } denied) return denied;
            return await ConfigTransaction.RunAsync(http, $"Access list updated: {list.Name}",
                persist: () => col.Update(list),
                rollback: () => col.Upsert(existing),
                onSuccess: apply =>
                {
                    ConfigTransaction.Audit(http, "updated", "accessList", id, list.Name);
                    return Results.Ok(new { item = ToDto(list, store.Col<SiteHost>().FindAll().ToList()), apply });
                });
        }).RequireAuthorization(Policies.Operator).RejectOnManagedNode();

        g.MapDelete("/{id}", async (string id, IStore store, HttpContext http) =>
        {
            var col = store.Col<AccessList>();
            var existing = col.FindById(id);
            if (existing is null) return ApiResults.NotFound("Access list");
            var users = store.Col<SiteHost>().FindAll().Where(h => h.AccessListId == id).ToList();
            if (users.Count > 0)
                return ApiResults.Conflict($"The access list '{existing.Name}' is used by {users.Count} host(s): {string.Join(", ", users.Select(h => h.Domains.FirstOrDefault() ?? h.Id))}. Remove it from those hosts first.");
            return await ConfigTransaction.RunAsync(http, $"Access list deleted: {existing.Name}",
                persist: () => col.Delete(id),
                rollback: () => col.Upsert(existing),
                onSuccess: apply =>
                {
                    ConfigTransaction.Audit(http, "deleted", "accessList", id, existing.Name);
                    return Results.Ok(new { apply });
                });
        }).RequireAuthorization(Policies.Operator).RejectOnManagedNode();
    }

    internal static AccessListDto ToDto(AccessList a, List<SiteHost> hosts) => new()
    {
        Id = a.Id,
        Name = a.Name,
        SatisfyAny = a.SatisfyAny,
        PassAuthToUpstream = a.PassAuthToUpstream,
        Rules = a.Rules,
        Users = a.Users.Select(u => new AccessUserDto(u.Username, !string.IsNullOrEmpty(u.PasswordHash), string.IsNullOrEmpty(u.PasswordHash) ? null : u.PasswordHash.StartsWith("$argon2id$", StringComparison.Ordinal) ? PasswordHashing.Argon2id : PasswordHashing.Bcrypt)).ToList(),
        SignIn = a.SignIn,
        BypassPaths = a.BypassPaths ?? new(),
        AllowClientCertificate = a.AllowClientCertificate,
        Realm = a.Realm,
        HashAlgorithm = a.HashAlgorithm,
        DisablePasswordCache = a.DisablePasswordCache,
        UsedBy = hosts.Count(h => h.AccessListId == a.Id),
        CreatedAt = a.CreatedAt,
        UpdatedAt = a.UpdatedAt,
    };

    /// <summary>Like upstreams, the sign-in service may not be Caddy's admin API, nor (for operators) the manager itself.</summary>
    private static async Task<LocalEndpointGuard> GuardAsync(HttpContext http, IStore store) =>
        EndpointSecurity.Guard(store, includeUi: !await EndpointSecurity.IsAdminAsync(http));

    /// <summary>Validates the input and fills <paramref name="target"/>. Returns a problem result when invalid.</summary>
    private static IResult? Apply(AccessListInput input, AccessList target, AccessList? previous, LocalEndpointGuard guard)
    {
        var v = new Validator();
        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0) v.Add("name", "Name is required.");
        else if (name.Length > 100) v.Add("name", "Name must be at most 100 characters.");

        var rules = new List<IpRule>();
        var inRules = input.Rules ?? [];
        for (var i = 0; i < inRules.Count; i++)
        {
            var cidr = inRules[i]?.Cidr?.Trim() ?? "";
            if (!NetUtil.IsValidCidr(cidr)) v.Add($"rules[{i}].cidr", $"'{cidr}' is not an IP address, CIDR range or 'all'.");
            else rules.Add(new IpRule { Action = inRules[i].Action, Cidr = cidr.Equals("all", StringComparison.OrdinalIgnoreCase) ? "all" : cidr });
        }

        var users = new List<AccessUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inUsers = input.Users ?? [];
        for (var i = 0; i < inUsers.Count; i++)
        {
            var u = inUsers[i];
            var username = u?.Username?.Trim() ?? "";
            if (username.Length == 0) { v.Add($"users[{i}].username", "Username is required."); continue; }
            if (username.Contains(':') || username.Any(char.IsControl)) { v.Add($"users[{i}].username", "Username may not contain ':' or control characters."); continue; }
            if (!seen.Add(username)) { v.Add($"users[{i}].username", $"User '{username}' is listed twice."); continue; }
            if (!string.IsNullOrEmpty(u!.Password))
            {
                if (input.HashAlgorithm == PasswordHashing.Argon2id)
                {
                    if (u.Password.Length > 1000) { v.Add($"users[{i}].password", "Password must be at most 1,000 characters."); continue; }
                    users.Add(new AccessUser { Username = username, PasswordHash = Passwords.HashArgon2id(u.Password) });
                    continue;
                }
                if (u.Password.Length > 72) { v.Add($"users[{i}].password", "Password must be at most 72 characters (bcrypt limit)."); continue; }
                users.Add(new AccessUser { Username = username, PasswordHash = Passwords.Hash(u.Password) });
            }
            else
            {
                var old = previous?.Users.FirstOrDefault(x => x.Username == username);
                if (old is null || string.IsNullOrEmpty(old.PasswordHash))
                    v.Add($"users[{i}].password", $"A password is required for new user '{username}'.");
                else users.Add(new AccessUser { Username = username, PasswordHash = old.PasswordHash });
            }
        }

        var service = input.SignIn;
        if (service is not null)
        {
            ModelValidation.Normalize(service);
            if (CaddyConfigGenerator.SignInFieldProblem(service) is { } problem) v.Add("signIn." + problem.Field, problem.Message);
            else if (guard.Check(service.Host, service.Port) is { } target2) v.Add("signIn.host", target2);
            if (users.Count > 0 && CaddyConfigGenerator.CopiedHeaders(service).Any(h => h.To == "Authorization"))
                v.Add("signIn.copiedHeaders", "Authorization cannot be copied from the service in a list with users: both would use it.");
        }
        var bypass = (input.BypassPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList();
        for (var i = 0; i < bypass.Count; i++)
            if (CaddyConfigGenerator.BypassPathError(bypass[i]) is { } e) v.Add($"bypassPaths[{i}]", e);
        if (bypass.Count > 100) v.Add("bypassPaths", "At most 100 paths.");
        if (bypass.Count > 0 && users.Count == 0 && service is null) v.Add("bypassPaths", "These paths are exempt from the login, but the list has no users and no sign-in service.");
        if (input.AllowClientCertificate && !input.SatisfyAny) v.Add("allowClientCertificate", "A certificate can only stand in for the login with 'Satisfy any'.");
        if (input.AllowClientCertificate && users.Count == 0 && service is null && rules.Count == 0) v.Add("allowClientCertificate", "Add IP rules, users or a sign-in service for visitors without a certificate.");
        var realm = string.IsNullOrWhiteSpace(input.Realm) ? null : input.Realm.Trim();
        if (realm is not null && (realm.Length > 100 || realm.Any(c => char.IsControl(c) || c is '"' or '\\' or '{' or '}'))) v.Add("realm", "At most 100 characters, without quotes, backslashes or braces.");
        if (!Enum.IsDefined(input.HashAlgorithm)) v.Add("hashAlgorithm", "Choose bcrypt or argon2id.");

        if (!v.IsValid) return v.ToResult();
        (target.SignIn, target.BypassPaths, target.AllowClientCertificate) = (service, bypass, input.AllowClientCertificate);
        (target.Realm, target.HashAlgorithm, target.DisablePasswordCache) = (realm, input.HashAlgorithm, input.DisablePasswordCache);
        target.Name = name;
        target.SatisfyAny = input.SatisfyAny;
        target.PassAuthToUpstream = input.PassAuthToUpstream;
        target.Rules = rules;
        target.Users = users;
        target.UpdatedAt = DateTime.UtcNow;
        return null;
    }
}
