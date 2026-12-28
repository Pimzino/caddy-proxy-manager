using System.Text;
using System.Text.Json.Nodes;
using CaddyManager.Config.Validation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Generation;

/// <summary>
/// Who may reach a host: access lists (IP rules, basic auth, sign-in through another service) and client certificates.
/// Everything here fails closed: what cannot be checked is refused.
/// </summary>
public static partial class CaddyConfigGenerator
{
    public const string Argon2idModule = "http.authentication.hashes.argon2id";
    public const string CombinedCaPoolModule = "tls.ca_pool.source.combined";
    /// <summary>First Caddy release that drops request headers with "_" or "." in their name unless they are listed.</summary>
    private const string HeaderAliasMinVersion = "v2.11.6";
    /// <summary>Most "-", "_" and "." in the name of an identity header (every spelling of it is removed).</summary>
    public const int MaxHeaderSeparators = 5;
    /// <summary>
    /// Empty exactly when the visitor presented no certificate. Not the fingerprint: without a certificate Caddy fills the
    /// client placeholders from an empty one, whose fingerprint is the hash of nothing (replacer.go getTLSReplacement).
    /// </summary>
    private const string ClientCertificateData = "{http.request.tls.client.certificate_der_base64}";
    private const string BasicAuthorization = "(?i)^basic ";

    // ------------------------------------------------------------------ access lists

    /// <summary>
    /// Adds the routes of an access list. Returns true when the Authorization header must be stripped before proxying.
    /// Order: identity headers removed, IP rules, basic auth, the service's own pages, the sign-in service.
    /// </summary>
    private static bool AddAccessListRoutes(JsonArray routes, AccessList al, Site site, bool plainHttp, Ctx ctx)
    {
        var rules = al.Rules.Where(r => NetUtil.IsValidCidr(r.Cidr)).ToList();
        foreach (var bad in al.Rules.Where(r => !NetUtil.IsValidCidr(r.Cidr)))
            ctx.Warn($"Access list '{al.Name}': invalid address '{bad.Cidr}' was ignored.");
        var users = al.Users
            .Where(u => !string.IsNullOrWhiteSpace(u.Username) && !string.IsNullOrWhiteSpace(u.PasswordHash))
            .GroupBy(u => u.Username, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(u => u.Username, StringComparer.Ordinal)
            .ToList();
        var hasIp = rules.Count > 0;
        var hasAuth = users.Count > 0;
        var service = al.SignIn;
        var hasLogin = hasAuth || service is not null;

        if (service is not null)
        {
            if (IdentityHeaderRoute(CopiedHeaders(service).Select(h => h.To).Where(h => !IsAuthorization(h)), ctx) is { } strip) routes.Add(strip);
            if ((SignInFieldProblem(service)?.Message ?? ctx.Input.EndpointGuard?.Check(service.Host, service.Port)) is { } problem)
            {
                ctx.Warn($"Access list '{al.Name}': the sign-in service cannot be used: {problem} All requests to '{site.Domains[0]}' are denied.");
                routes.Add(new JsonObject { ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) });
                return hasAuth && !al.PassAuthToUpstream;
            }
        }

        if (hasIp)
        {
            // First-match-wins evaluation that records the decision in a variable. Caddy's "terminal" would end the
            // whole handler chain, so instead the implicit default is set first and the rules follow in REVERSE order:
            // the last assignment that runs belongs to the first matching rule.
            var implicitDecision = rules.Any(r => r.Action == IpRuleAction.Allow) ? "deny" : "allow";
            var decision = new JsonArray { new JsonObject { ["handle"] = new JsonArray(SetIpVar(implicitDecision)) } };
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                decision.Add(new JsonObject
                {
                    ["match"] = new JsonArray(new JsonObject
                    {
                        [ctx.IpMatcher] = new JsonObject { ["ranges"] = StringArray(NetUtil.ExpandCidr(rule.Cidr)) },
                    }),
                    ["handle"] = new JsonArray(SetIpVar(rule.Action == IpRuleAction.Allow ? "allow" : "deny")),
                });
            }
            routes.Add(new JsonObject
            {
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "subroute", ["routes"] = decision }),
            });
        }

        // A certificate only counts where Caddy checked it: over HTTPS, on a host that asks for trusted ones.
        var certificate = al is { SatisfyAny: true, AllowClientCertificate: true } && !plainHttp && ClientAuthentication(site, ctx, out var broken) is not null
            && !broken && site.Host.ClientCertificates is { Checked: true };
        // What makes a login unnecessary (any of these matcher sets).
        var skipLogin = new JsonArray();
        if (hasIp && hasLogin && al.SatisfyAny)
        {
            // Allowed IPs pass without credentials; everyone else must authenticate.
            skipLogin.Add(new JsonObject { ["vars"] = new JsonObject { [IpVar] = new JsonArray("allow") } });
        }
        else if (hasIp)
        {
            var denied = new JsonObject { ["vars"] = new JsonObject { [IpVar] = new JsonArray("deny") } };
            if (certificate) denied["not"] = new JsonArray(HasClientCertificate());
            routes.Add(new JsonObject { ["match"] = new JsonArray(denied), ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) });
        }
        if (certificate) skipLogin.Add(HasClientCertificate());
        if (hasLogin && BypassMatcher(al) is { } bypass) skipLogin.Add(bypass);

        // With "any", requests that carry basic credentials are checked against the users and all others by the service.
        var either = hasAuth && service is not null && al.SatisfyAny;
        if (hasAuth) AddBasicAuthRoutes(routes, al, users, skipLogin, onlyWithCredentials: either, ctx);
        if (service is not null)
        {
            if (Text(service.ServicePath) is { } pages)
                routes.Add(new JsonObject
                {
                    ["match"] = new JsonArray(new JsonObject { ["path"] = StringArray([pages.TrimEnd('/'), pages.TrimEnd('/') + "/*"]) }),
                    ["handle"] = new JsonArray(SignInProxy(service, verify: false, stripAuthorization: hasAuth, ctx)),
                });
            var except = skipLogin.DeepClone().AsArray();
            if (either) except.Add(HeaderPattern("cpm_basic", BasicAuthorization));
            routes.Add(LoginRoute(except, null, SignInProxy(service, verify: true, stripAuthorization: hasAuth, ctx)));
        }
        return hasAuth && !al.PassAuthToUpstream;
    }

    private static JsonObject SetIpVar(string value) => new() { ["handler"] = "vars", [IpVar] = value };

    private static JsonObject HasClientCertificate() => new() { ["not"] = new JsonArray(NoClientCertificate()) };
    private static JsonObject NoClientCertificate() => new() { ["vars"] = new JsonObject { [ClientCertificateData] = new JsonArray("") } };
    private static JsonObject HeaderPattern(string name, string pattern) =>
        new() { ["header_regexp"] = new JsonObject { ["Authorization"] = new JsonObject { ["name"] = name, ["pattern"] = pattern } } };

    /// <summary>A route for requests that match <paramref name="only"/> and none of <paramref name="except"/>.</summary>
    private static JsonObject LoginRoute(JsonArray except, JsonObject? only, JsonObject handler)
    {
        var match = only?.DeepClone().AsObject() ?? new JsonObject();
        if (except.Count > 0) match["not"] = except;
        var route = new JsonObject();
        if (match.Count > 0) route["match"] = new JsonArray(match);
        route["handle"] = new JsonArray(handler);
        return route;
    }

    /// <summary>
    /// Paths that need no login. Caddy compares the decoded, cleaned path, so "/public/../admin" is not under "/public";
    /// requests whose raw target still has an encoded ".." segment are never exempt, because the site may decode it later.
    /// </summary>
    private static JsonObject? BypassMatcher(AccessList al)
    {
        var paths = (al.BypassPaths ?? []).Where(p => BypassPathError(p) is null).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (paths.Count == 0) return null;
        return new JsonObject
        {
            ["path"] = StringArray(paths),
            ["not"] = new JsonArray(new JsonObject
            {
                ["vars_regexp"] = new JsonObject { ["{http.request.orig_uri}"] = new JsonObject { ["name"] = "cpm_bypass_raw", ["pattern"] = ExploitRawTraversalPattern } },
            }),
        };
    }

    public static string? BypassPathError(string? path)
    {
        var p = path?.Trim() ?? "";
        if (!p.StartsWith('/')) return "A path starts with '/', for example /public/*.";
        if (p.Contains('{') || p.Contains('}') || p.Contains('?') || p.Contains('#') || p.Contains('%') || p.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return $"'{p}' may not contain spaces, placeholders, '%', '?' or '#'.";
        if (p.IndexOf('*') is >= 0 and var star && star != p.Length - 1) return $"'{p}' may only have a * at the end.";
        if (p is "/*" or "/**") return "This would remove the login from the whole site.";
        return p.Split('/').Any(s => s is "." or "..") ? $"'{p}' may not contain '.' or '..' segments." : null;
    }

    // ---- basic auth

    private static void AddBasicAuthRoutes(JsonArray routes, AccessList al, List<AccessUser> users, JsonArray skipLogin, bool onlyWithCredentials, Ctx ctx)
    {
        // One handler checks one kind of hash. Which one a request needs follows from its user name.
        var argon = users.Where(u => IsArgon2id(u.PasswordHash)).ToList();
        var bcrypt = users.Where(u => !IsArgon2id(u.PasswordHash)).ToList();
        if (argon.Count > 0 && ctx.Input.InstalledModules is { } modules && !modules.Contains(Argon2idModule, StringComparer.Ordinal))
        {
            ctx.Warn($"Access list '{al.Name}': the installed Caddy cannot check argon2id passwords, so {string.Join(", ", argon.Select(u => $"'{u.Username}'"))} cannot log in. Update Caddy, or set their passwords again with bcrypt.");
            argon = [];
        }
        if (argon.Count > 0 && bcrypt.Count > 0)
        {
            var pattern = CredentialsPattern(argon.Select(u => u.Username));
            routes.Add(LoginRoute(skipLogin.DeepClone().AsArray(), HeaderPattern("cpm_argon2id", pattern), AuthenticationHandler(al, argon, "argon2id")));
            var others = skipLogin.DeepClone().AsArray();
            others.Add(HeaderPattern("cpm_argon2id_user", pattern));
            routes.Add(LoginRoute(others, onlyWithCredentials ? HeaderPattern("cpm_basic_user", BasicAuthorization) : null, AuthenticationHandler(al, bcrypt, "bcrypt")));
            return;
        }
        // Also without any usable user: the handler then refuses everybody.
        routes.Add(LoginRoute(skipLogin.DeepClone().AsArray(), onlyWithCredentials ? HeaderPattern("cpm_basic_user", BasicAuthorization) : null,
            argon.Count > 0 ? AuthenticationHandler(al, argon, "argon2id") : AuthenticationHandler(al, bcrypt, "bcrypt")));
    }

    private static bool IsArgon2id(string hash) => hash.StartsWith("$argon2id$", StringComparison.Ordinal);

    private static JsonObject AuthenticationHandler(AccessList al, List<AccessUser> users, string algorithm)
    {
        var accounts = new JsonArray();
        foreach (var u in users)
            accounts.Add(new JsonObject { ["username"] = u.Username, ["password"] = u.PasswordHash });
        var basic = new JsonObject
        {
            ["accounts"] = accounts,
            ["hash"] = new JsonObject { ["algorithm"] = algorithm },
        };
        // The hashes are deliberately slow; cache successful comparisons.
        if (!al.DisablePasswordCache) basic["hash_cache"] = new JsonObject();
        basic["realm"] = (Text(al.Realm) ?? (string.IsNullOrWhiteSpace(al.Name) ? "restricted" : al.Name)).Replace("\"", "'");
        return new JsonObject { ["handler"] = "authentication", ["providers"] = new JsonObject { ["http_basic"] = basic } };
    }

    /// <summary>
    /// Regular expression for an Authorization header whose user name is one of <paramref name="names"/>. Base64 turns three
    /// bytes into four characters, so the last characters that "name:" determines depend partly on the password.
    /// </summary>
    internal static string CredentialsPattern(IEnumerable<string> names)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var parts = names.Select(name =>
        {
            var bytes = Encoding.UTF8.GetBytes(name + ":");
            var rest = bytes.Length % 3;
            var text = System.Text.RegularExpressions.Regex.Escape(Convert.ToBase64String(bytes, 0, bytes.Length - rest));
            string Range(int from, int count) => "[" + alphabet.Substring(from, count) + "]";
            return text + rest switch
            {
                1 => Range(bytes[^1] >> 2, 1) + Range((bytes[^1] & 3) << 4, 16),
                2 => Range(bytes[^2] >> 2, 1) + Range((bytes[^2] & 3) << 4 | bytes[^1] >> 4, 1) + Range((bytes[^1] & 15) << 2, 4),
                _ => "",
            };
        });
        return $"^(?i:basic) +(?:{string.Join('|', parts)})";
    }

    // ---- sign-in service

    private static bool IsAuthorization(string header) => header.Equals("Authorization", StringComparison.OrdinalIgnoreCase);

    /// <summary>"X-User>Remote-User" → (X-User, Remote-User); a plain name is both.</summary>
    internal static List<(string From, string To)> CopiedHeaders(SignInService s) => (s.CopiedHeaders ?? []).Select(h =>
    {
        var parts = (h ?? "").Split('>', 2);
        return (From: CanonicalHeader(parts[0].Trim()), To: CanonicalHeader(parts[^1].Trim()));
    }).Distinct().ToList();

    /// <summary>Headers Caddy or HTTP itself owns; a copy would break the request or say something else than it seems.</summary>
    private static readonly HashSet<string> NotCopyable = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Content-Length", "Content-Type", "Content-Encoding", "Transfer-Encoding", "Upgrade", "Te", "Trailer", "Keep-Alive", "Cookie", "Expect",
        "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Forwarded-Uri", "X-Forwarded-Method", "X-Real-Ip", "Proxy", "Forwarded", "Via",
    };

    public static string? IdentityHeaderError(string? name)
    {
        var n = name?.Trim() ?? "";
        if (!NetUtil.IsValidHeaderName(n) || n.Contains('*')) return $"'{n}' is not a header name.";
        if (NotCopyable.Contains(n)) return $"'{n}' cannot be used here: Caddy or HTTP sets it.";
        return n.Count(c => c is '-' or '_' or '.') > MaxHeaderSeparators ? $"'{n}' has too many '-', '_' or '.' (at most {MaxHeaderSeparators})." : null;
    }

    /// <summary>Why the service cannot be used (field name and message), or null.</summary>
    public static (string Field, string Message)? SignInFieldProblem(SignInService s)
    {
        if (!NetUtil.IsValidHost(s.Host)) return ("host", "Enter the host name or IP address of the sign-in service.");
        if (!NetUtil.IsValidPort(s.Port)) return ("port", "Port must be 1-65535.");
        if (UriError(s.VerifyUri) is { } uri) return ("verifyUri", uri);
        foreach (var h in s.CopiedHeaders ?? [])
            foreach (var part in (h ?? "").Split('>', 2))
                if (IdentityHeaderError(part) is { } e) return ("copiedHeaders", e);
        foreach (var h in s.ReturnedHeaders ?? [])
            if (!NetUtil.IsValidHeaderName(h?.Trim() ?? "") || h!.Contains('*') || (NotCopyable.Contains(h.Trim()))) return ("returnedHeaders", $"'{h}' cannot be passed to the client.");
        if (s.AcceptedStatus is < 200 or > 299) return ("acceptedStatus", "Enter a status from 200 to 299, or leave empty for all of them.");
        if (Text(s.RequiredHeader) is { } required && (!NetUtil.IsValidHeaderName(required) || required.Contains('*'))) return ("requiredHeader", $"'{required}' is not a header name.");
        if (Text(s.ServicePath) is { } path && (BypassPathError(path) ?? (path.Contains('*') || path.TrimEnd('/').Length == 0 ? "Enter a path without *, for example /oauth2." : null)) is { } pathError)
            return ("servicePath", pathError);
        if (Text(s.SignInUrl) is { } url && SignInUrlError(url) is { } urlError) return ("signInUrl", urlError);
        if (s.TimeoutSeconds is < 1 or > 300) return ("timeoutSeconds", "Enter 1 to 300 seconds, or leave empty for no limit.");
        if (s.Scheme == UpstreamScheme.Https && !s.TlsInsecure && CaCertificates(s.TrustedCaPem, out var pem) is null && pem is not null) return ("trustedCaPem", pem);
        if (Text(s.ServerName) is { } name && !NetUtil.IsValidHost(name)) return ("serverName", $"'{name}' is not a valid name.");
        return null;

        static string? UriError(string? uri)
        {
            var u = uri?.Trim() ?? "";
            if (!u.StartsWith('/') || u.StartsWith("//", StringComparison.Ordinal)) return "Enter the path that checks a request, starting with '/'.";
            return u.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '{' or '}' or '#') ? "The path may not contain spaces, placeholders or '#'." : null;
        }

        static string? SignInUrlError(string url)
        {
            var plain = url.Replace("{url}", "x", StringComparison.Ordinal);
            if (plain.Contains('{') || plain.Contains('}') || plain.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return "Only {url} may be used as a placeholder.";
            return (plain.StartsWith('/') && !plain.StartsWith("//", StringComparison.Ordinal) && !plain.Contains('\\')) || NetUtil.IsHttpUrl(plain) ? null
                : "Enter a path such as /oauth2/sign_in?rd={url}, or an http(s) URL.";
        }
    }

    /// <summary>
    /// Every spelling of the names that an application may read as the same header (CGI, WSGI and IIS turn "-", "_" and "."
    /// into "_"), limited to those that can reach the site: Caddy drops names with "_" or "." itself since v2.11.6 unless
    /// the manager's or the raw server options keep them.
    /// </summary>
    private static JsonObject? IdentityHeaderRoute(IEnumerable<string> names, Ctx ctx)
    {
        var all = InstalledCaddyOlderThan(ctx.Input.InstalledVersion, HeaderAliasMinVersion)
            || ctx.Input.Settings.ServerOptionsJson?.Contains("expected_", StringComparison.Ordinal) == true;
        var delete = names.SelectMany(n => Spellings(n).Where(s => s == n || all || ctx.KeepsRequestHeader(s) || !(s.Contains('_') || s.Contains('.'))))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        return delete.Count == 0 ? null : new JsonObject
        {
            ["handle"] = new JsonArray(new JsonObject { ["handler"] = "headers", ["request"] = new JsonObject { ["delete"] = StringArray(delete) } }),
        };

        static IEnumerable<string> Spellings(string name)
        {
            IEnumerable<string> found = [""];
            foreach (var c in name) found = c is '-' or '_' or '.' ? found.SelectMany(f => new[] { f + '-', f + '_', f + '.' }).ToList() : found.Select(f => f + c).ToList();
            return found.Prepend(name);
        }
    }

    /// <summary>
    /// The proxy to the sign-in service: as the check of a request (<paramref name="verify"/>), which is what Caddy's
    /// forward_auth directive expands to, or for the service's own pages below ServicePath.
    /// https://github.com/caddyserver/caddy/blob/v2.11.9/modules/caddyhttp/reverseproxy/forwardauth/caddyfile.go
    /// </summary>
    private static JsonObject SignInProxy(SignInService s, bool verify, bool stripAuthorization, Ctx ctx)
    {
        var https = s.Scheme == UpstreamScheme.Https;
        var transport = new JsonObject { ["protocol"] = "http" };
        if (s.TimeoutSeconds is int timeout) (transport["dial_timeout"], transport["response_header_timeout"]) = (Secs(timeout), Secs(timeout));
        if (https)
        {
            var tls = new JsonObject();
            if (s.TlsInsecure) tls["insecure_skip_verify"] = true;
            else if (CaCertificates(s.TrustedCaPem, out _) is { Count: > 0 } roots) tls["ca"] = new JsonObject { ["provider"] = "inline", ["trusted_ca_certs"] = StringArray(roots) };
            if (Text(s.ServerName) is { } name) tls["server_name"] = name;
            transport["tls"] = tls;
        }
        // Services read the original request from these; a client must not be able to say something else. Caddy sets
        // X-Forwarded-For, -Proto and -Host itself.
        var remove = new List<string> { "X-Original-Url", "X-Original-Uri", "X-Original-Method", "X-Rewrite-Url" };
        if (verify) remove.Add("X-Auth-Request-Redirect");
        if (stripAuthorization) remove.Add("Authorization"); // the access list's own users, which the service does not know
        var rp = new JsonObject
        {
            ["handler"] = "reverse_proxy",
            ["upstreams"] = new JsonArray(new JsonObject { ["dial"] = NetUtil.HostPort(s.Host.Trim(), s.Port) }),
            ["headers"] = new JsonObject
            {
                ["request"] = new JsonObject
                {
                    ["set"] = new JsonObject
                    {
                        ["X-Forwarded-Method"] = new JsonArray("{http.request.method}"),
                        ["X-Forwarded-Uri"] = new JsonArray("{http.request.uri}"),
                        ["X-Real-Ip"] = new JsonArray("{http.vars.client_ip}"),
                    },
                    ["delete"] = StringArray(remove),
                },
            },
        };
        if (transport.Count > 1) rp["transport"] = transport;
        if (!verify) return rp;

        // Without a "?" Caddy would append the visitor's own query, which services read as parameters of the check (such as
        // where to send people to sign in).
        var uri = s.VerifyUri.Trim();
        rp["rewrite"] = new JsonObject { ["method"] = "GET", ["uri"] = uri.Contains('?') ? uri : uri + "?" };
        var accepted = new JsonObject { ["status_code"] = new JsonArray(s.AcceptedStatus ?? 2) };
        if (Text(s.RequiredHeader) is { } required) accepted["headers"] = new JsonObject { [CanonicalHeader(required)] = new JsonArray("*") };
        // An empty route list would make Caddy skip the entry and send the service's answer to the client.
        var good = new JsonArray { new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "vars" }) } };
        foreach (var (from, to) in CopiedHeaders(s))
        {
            var value = $"{{http.reverse_proxy.header.{from}}}";
            // Removed even when the service sends no value: a client's own header must never look like the service's.
            good.Add(new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "headers", ["request"] = new JsonObject { ["delete"] = new JsonArray(to) } }) });
            good.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["not"] = new JsonArray(new JsonObject { ["vars"] = new JsonObject { [value] = new JsonArray("") } }) }),
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "headers", ["request"] = new JsonObject { ["set"] = new JsonObject { [to] = new JsonArray(value) } } }),
            });
        }
        if (Texts(s.ReturnedHeaders) is { Count: > 0 } returned)
            good.Add(new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "copy_response_headers", ["include"] = StringArray(returned) }) });

        var responses = new JsonArray { new JsonObject { ["match"] = accepted, ["routes"] = good } };
        // A positive answer that lacks what was asked for is no sign-in (for example the service's home page).
        if (accepted.Count > 1 || s.AcceptedStatus is not null)
            responses.Add(new JsonObject { ["match"] = new JsonObject { ["status_code"] = new JsonArray(2) }, ["routes"] = new JsonArray(new JsonObject { ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) }) });
        if (Text(s.SignInUrl) is { } url)
        {
            // Only pages a person opens are redirected: scripts and API clients get the service's 401.
            var redirect = new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["method"] = new JsonArray("GET", "HEAD"), ["header"] = new JsonObject { ["Accept"] = new JsonArray("*text/html*") } }),
                ["handle"] = new JsonArray(new JsonObject
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 302,
                    ["headers"] = new JsonObject
                    {
                        ["Cache-Control"] = new JsonArray("no-store"),
                        ["Location"] = new JsonArray(url.Replace("{url}", "{http.request.scheme}%3A%2F%2F{http.request.hostport}{http.request.uri_escaped}", StringComparison.Ordinal)),
                    },
                }),
            };
            responses.Add(new JsonObject
            {
                ["match"] = new JsonObject { ["status_code"] = new JsonArray(401) },
                ["routes"] = new JsonArray(redirect, new JsonObject { ["handle"] = new JsonArray(new JsonObject { ["handler"] = "copy_response" }) }),
            });
        }
        rp["handle_response"] = responses;
        return rp;
    }

    // ------------------------------------------------------------------ client certificates

    /// <summary>
    /// client_authentication of the host's TLS policy, or null when it asks for no certificates. <paramref name="broken"/>:
    /// the host must be refused, because its trusted certificates are missing.
    /// </summary>
    private static JsonObject? ClientAuthentication(Site site, Ctx ctx, out bool broken)
    {
        broken = false;
        if (site.Host.Tls == TlsMode.None || site.Host.ClientCertificates is not { } o) return null;
        var optional = o.Mode is VisitorCertificateMode.Optional or VisitorCertificateMode.OptionalUnchecked;
        if (!o.Checked) return new JsonObject { ["mode"] = optional ? "request" : "require" };

        string? problem = null;
        var sources = new List<JsonObject>();
        if (CaCertificates(o.TrustedCaPem, out var pemError) is { Count: > 0 } roots)
            sources.Add(new JsonObject { ["provider"] = "inline", ["trusted_ca_certs"] = StringArray(roots) });
        problem ??= pemError;
        if (!string.IsNullOrWhiteSpace(o.CertificateId))
        {
            if (!ctx.Certificates.TryGetValue(o.CertificateId, out var cert)) problem ??= "the CA certificate no longer exists.";
            else if (ctx.Input.UnavailableCertificateIds.Contains(cert.Id)) problem ??= $"the files of the CA certificate '{cert.Name}' are missing or unreadable ({cert.CertPath}).";
            else sources.Add(new JsonObject { ["provider"] = "file", ["pem_files"] = new JsonArray(cert.CertPath) });
        }
        if (o.TrustInternalCa) sources.Add(new JsonObject { ["provider"] = "pki_root", ["authority"] = new JsonArray("local") });
        var pins = CaCertificates(o.PinnedPem, out var pinError);
        problem ??= pinError;
        if (sources.Count > 1 && ctx.Input.InstalledModules is { } modules && !modules.Contains(CombinedCaPoolModule, StringComparer.Ordinal))
            problem ??= "the installed Caddy cannot use several trusted CAs together. Update Caddy, or paste all of them in one field.";
        if (sources.Count == 0 && pins is null) problem ??= "no trusted CA or certificate is set.";
        if (problem is not null)
        {
            ctx.Warn($"Host '{site.Domains[0]}': visitors' certificates cannot be checked: {problem} All requests are denied.");
            broken = true;
            return null;
        }
        // Without a CA the chain cannot be verified; the pinned certificates are compared instead (the handshake proves the key).
        var policy = new JsonObject { ["mode"] = sources.Count > 0 ? (optional ? "verify_if_given" : "require_and_verify") : optional ? "request" : "require" };
        if (sources.Count == 1) policy["ca"] = sources[0];
        else if (sources.Count > 1) policy["ca"] = new JsonObject { ["provider"] = "combined", ["sources"] = new JsonArray(sources.ToArray<JsonNode?>()) };
        if (pins is not null)
            policy["verifiers"] = new JsonArray(new JsonObject
            {
                ["verifier"] = "leaf",
                ["leaf_certs_loaders"] = new JsonArray(new JsonObject { ["loader"] = "pem", ["certificates"] = StringArray(pins.Select(ToPem)) }),
            });
        return policy;
    }

    private static string ToPem(string der) => "-----BEGIN CERTIFICATE-----\n" + string.Join('\n', der.Chunk(64).Select(c => new string(c))) + "\n-----END CERTIFICATE-----\n";

    private static JsonObject WithClientCertificates(JsonObject options, Site site, Ctx ctx)
    {
        if (ClientAuthentication(site, ctx, out _) is { } auth) options["client_authentication"] = auth;
        return options;
    }

    private static void AddClientCertificateRoutes(JsonArray routes, Site site, bool plainHttp, Ctx ctx)
    {
        if (site.Host.ClientCertificates is not { } o) return;
        var headers = (o.Headers ?? []).Where(h => IdentityHeaderError(h.Name) is null).GroupBy(h => CanonicalHeader(h.Name.Trim()), StringComparer.Ordinal).Select(g => (Name: g.Key, g.First().Field)).ToList();
        if (IdentityHeaderRoute(headers.Select(h => h.Name), ctx) is { } strip) routes.Add(strip);
        if (site.Host.Tls == TlsMode.None) return;
        ClientAuthentication(site, ctx, out var broken);
        if (broken)
        {
            routes.Add(new JsonObject { ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) });
            return;
        }
        // The handshake already refuses visitors without a certificate; this covers plain HTTP (Force HTTPS off), which has none.
        if (o.Mode is VisitorCertificateMode.Required or VisitorCertificateMode.RequiredUnchecked)
            routes.Add(new JsonObject { ["match"] = new JsonArray(NoClientCertificate()), ["handle"] = new JsonArray(Refuse(Forbidden(), ctx)) });
        // An unchecked certificate can say anything.
        if (headers.Count == 0 || !o.Checked || plainHttp) return;
        foreach (var (name, field) in headers)
        {
            var value = $"{{http.request.tls.client.{Placeholder(field)}}}";
            routes.Add(new JsonObject
            {
                ["match"] = new JsonArray(new JsonObject { ["not"] = new JsonArray(NoClientCertificate(), new JsonObject { ["vars"] = new JsonObject { [value] = new JsonArray("") } }) }),
                ["handle"] = new JsonArray(new JsonObject { ["handler"] = "headers", ["request"] = new JsonObject { ["set"] = new JsonObject { [name] = new JsonArray(value) } } }),
            });
        }

        static string Placeholder(ClientCertificateField f) => f switch
        {
            ClientCertificateField.Issuer => "issuer",
            ClientCertificateField.Serial => "serial",
            ClientCertificateField.Fingerprint => "fingerprint",
            ClientCertificateField.DnsName => "san.dns_names.0",
            ClientCertificateField.Email => "san.emails.0",
            ClientCertificateField.Certificate => "certificate_der_base64",
            _ => "subject",
        };
    }

    /// <summary>
    /// A TLS policy is chosen by the name in the handshake, the site by the Host header. Without strict SNI a visitor could
    /// open a connection to an unprotected host and ask for the protected one on it (HTTP/2 even reuses connections that
    /// way), so it is always on when a host asks for certificates, and the raw server options cannot replace the policies.
    /// </summary>
    private static void ProtectClientCertificates(JsonObject srv, JsonArray? policies, List<Site> sites, Ctx ctx)
    {
        if (!sites.Any(x => x.Host.ClientCertificates is not null)) return;
        if (!ReferenceEquals(srv["tls_connection_policies"], policies))
        {
            ctx.Warn("Server option 'tls_connection_policies' was ignored, because hosts with client certificates need their own TLS policies.");
            srv["tls_connection_policies"] = policies;
        }
        if (srv["strict_sni_host"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False)
            ctx.Warn("'Require the same name in TLS and HTTP' stays on, because hosts with client certificates could be reached without one otherwise.");
        srv["strict_sni_host"] = true;
        if (sites.SelectMany(x => x.Domains).FirstOrDefault(d => NetUtil.TryParseIp(d.Trim('[', ']'), out _)) is { } ip)
            ctx.Warn($"'{ip}' is an IP address. Clients send no name for it in TLS, so requests to it are refused (421) while another host asks for client certificates.");
    }
}
