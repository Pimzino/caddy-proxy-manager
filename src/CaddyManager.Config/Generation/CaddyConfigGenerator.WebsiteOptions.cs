using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CaddyManager.Config.Validation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Generation;

/// <summary>The optional website settings (WebsiteOptions.cs): PHP, file server, templates, compression, body size, URL rules and error pages.</summary>
public static partial class CaddyConfigGenerator
{
    /// <summary>First Caddy release with {http.request.orig_uri.path.file_escaped}.</summary>
    private const string EscapedFilePlaceholderVersion = "v2.11.8";
    /// <summary>First Caddy release whose zstd encoder has a checksum option.</summary>
    private const string ZstdChecksumMinVersion = "v2.11.4";

    /// <summary>
    /// Script files and their backup copies (config.php~, config.php.bak), which a file server would send as text. ":" and
    /// trailing dots or spaces: other names of the same file on Windows.
    /// </summary>
    [GeneratedRegex(ScriptPathPattern, RegexOptions.CultureInvariant)]
    internal static partial Regex ScriptPath();
    internal const string ScriptPathPattern = @"(?i)\.((php\d*|phtml|phar|phps)([.:~ _\-][^/]*)?|inc[.: ]*)(/|$)";
    /// <summary>
    /// The same for a site without PHP settings, where a script is only there by mistake. Files that people offer as
    /// downloads stay available: .phar (composer.phar) and archives (plugin.php.zip).
    /// </summary>
    internal const string SourcePathPattern = @"(?i)\.((php\d*|phtml|phps)(~[^/]*|:[^/]*|[. _\-]+(bak|backup|old|orig|save|sav|swp|swo|tmp|txt|copy|dist|\d+)[^/]*|[. ]*)|inc[.: ]*)(/|$)";

    private static JsonObject Match(JsonObject matcher, params JsonNode[] handlers) => new() { ["match"] = new JsonArray(matcher), ["handle"] = new JsonArray(handlers) };
    private static JsonObject Handle(params JsonNode[] handlers) => new() { ["handle"] = new JsonArray(handlers) };
    private static JsonObject PlainText(int status, string body) => new()
    {
        ["handler"] = "static_response", ["status_code"] = status, ["body"] = body,
        ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray("text/plain; charset=utf-8") },
    };
    private static JsonObject Subroute(JsonArray routes) => new() { ["handler"] = "subroute", ["routes"] = routes };
    private static JsonObject StringMap(IEnumerable<KeyValuePair<string, string>> map, Func<string, JsonNode> value)
    {
        var o = new JsonObject();
        foreach (var (k, v) in map.OrderBy(x => x.Key, StringComparer.Ordinal)) o[k] = value(v);
        return o;
    }

    /// <summary>False (with a warning) when a stored value is no longer valid.</summary>
    private static bool Usable((string Field, string Message)? error, string what, string label, Ctx ctx)
    {
        if (error is not { } e) return true;
        ctx.Warn($"Host '{label}': {what} not applied: {e.Message}");
        return false;
    }

    // ------------------------------------------------------------------ request body, compression

    private static void AddBodyLimit(JsonArray routes, SiteHost h, Ctx ctx)
    {
        if ((h.MaxRequestBodyKb ?? ctx.Input.Settings.MaxRequestBodyKb) is int kb and > 0)
            routes.Add(Handle(new JsonObject { ["handler"] = "request_body", ["max_size"] = kb * 1024L }));
    }

    private static JsonObject EncodeHandler(SiteHost h, string label, Ctx ctx)
    {
        var gzip = new JsonObject();
        var zstd = new JsonObject();
        var o = new JsonObject
        {
            ["handler"] = "encode",
            ["encodings"] = new JsonObject { ["gzip"] = gzip, ["zstd"] = zstd },
            ["prefer"] = new JsonArray("zstd", "gzip"),
        };
        if (h.CompressionOptions is not { } c || !Usable(WebsiteValidation.CompressionError(c), "the compression options were", label, ctx)) return o;
        if (c.GzipLevel is int level) gzip["level"] = level;
        if (c.ZstdLevel is { } zl) zstd["level"] = zl;
        if (c.ZstdChecksum is bool checksum)
        {
            if (InstalledCaddyOlderThan(ctx.Input.InstalledVersion, ZstdChecksumMinVersion))
                ctx.Warn($"Host '{label}': the zstd checksum option needs Caddy {ZstdChecksumMinVersion} or later (installed: {ctx.Input.InstalledVersion}); it was not applied.");
            else zstd["checksum"] = checksum;
        }
        if (c.Encodings.Count > 0)
        {
            foreach (var name in WebsiteValidation.CompressionEncodings.Except(c.Encodings)) o["encodings"]!.AsObject().Remove(name);
            o["prefer"] = StringArray(c.Encodings);
        }
        if (c.MinLengthBytes is int min) o["minimum_length"] = min;
        if (c.ContentTypes.Count > 0)
            // Content-Type usually carries a charset: "text/html" has to match "text/html; charset=utf-8" as well.
            o["match"] = new JsonObject { ["headers"] = new JsonObject { ["Content-Type"] = StringArray(c.ContentTypes.Select(t => t.EndsWith('*') ? t : t + "*")) } };
        return o;
    }

    // ------------------------------------------------------------------ URL rules

    private static void AddUrlRules(JsonArray routes, SiteHost h, string label, Ctx ctx)
    {
        for (var i = 0; i < (h.UrlRules?.Count ?? 0); i++)
        {
            var r = h.UrlRules![i];
            if (!Usable(WebsiteValidation.UrlRuleError(r), $"URL rule {i + 1} was", label, ctx)) continue;
            foreach (var p in r.Paths) WarnPathPlaceholder(p, $"Host '{label}': the path of URL rule {i + 1}", ctx);
            var m = new JsonObject();
            if (r.Paths.Count > 0 && !r.Paths.Contains("*")) m["path"] = StringArray(r.Paths);
            if (r.PathRegex is { } re) m["path_regexp"] = new JsonObject { ["name"] = "rule", ["pattern"] = re };
            if (r.Methods.Count > 0) m["method"] = StringArray(r.Methods);
            if (r.Headers.Count > 0) m["header"] = StringMap(r.Headers, v => new JsonArray(v));
            if (r.Query.Count > 0) m["query"] = StringMap(r.Query, v => new JsonArray(v));

            // One group: only the first rule that matches is used, so a rewritten path does not start another rule.
            var route = new JsonObject { ["group"] = "cpm_rules" };
            if (m.Count > 0) route["match"] = new JsonArray(m);
            route["handle"] = new JsonArray(r.Action switch
            {
                UrlRuleAction.Redirect => new JsonObject
                {
                    ["handler"] = "static_response", ["status_code"] = r.StatusCode ?? 302,
                    ["headers"] = new JsonObject { ["Location"] = new JsonArray(EscapeLiteralBraces(r.Target!)) },
                },
                UrlRuleAction.Respond => PlainText(r.StatusCode ?? 403, r.Body ?? ""),
                _ => RewriteHandler(r),
            });
            routes.Add(route);
        }
    }

    private static JsonObject RewriteHandler(UrlRule r)
    {
        var o = new JsonObject { ["handler"] = "rewrite" };
        if (r.Target is { } uri) o["uri"] = EscapeLiteralBraces(uri);
        if (r.StripPrefix is { } prefix) o["strip_path_prefix"] = EscapeLiteralBraces(prefix);
        if (r.StripSuffix is { } suffix) o["strip_path_suffix"] = EscapeLiteralBraces(suffix);
        List(o, "uri_substring", r.Replacements.Where(x => !x.Regex), x =>
        {
            var s = new JsonObject { ["find"] = EscapeLiteralBraces(x.Find), ["replace"] = EscapeLiteralBraces(x.Replace) };
            if (x.Limit is int limit) s["limit"] = limit;
            return s;
        });
        List(o, "path_regexp", r.Replacements.Where(x => x.Regex), x => new JsonObject { ["find"] = x.Find, ["replace"] = EscapeLiteralBraces(x.Replace) });
        if (r.SetQuery.Count > 0 || r.DeleteQuery.Count > 0 || r.QueryChanges.Count > 0)
        {
            var q = new JsonObject();
            foreach (var (kind, key) in new[] { (QueryChangeKind.Rename, "rename"), (QueryChangeKind.Add, "add") })
                List(q, key, r.QueryChanges.Where(x => x.Kind == kind), x => new JsonObject { ["key"] = EscapeLiteralBraces(x.Name), ["val"] = EscapeLiteralBraces(x.Value) });
            List(q, "replace", r.QueryChanges.Where(x => x.Kind == QueryChangeKind.Replace), x => new JsonObject
            {
                ["key"] = EscapeLiteralBraces(x.Name),
                [x.Regex ? "search_regexp" : "search"] = x.Regex ? x.Find : EscapeLiteralBraces(x.Find ?? ""),
                ["replace"] = EscapeLiteralBraces(x.Value),
            });
            if (r.SetQuery.Count > 0)
                q["set"] = new JsonArray(r.SetQuery.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (JsonNode)new JsonObject { ["key"] = EscapeLiteralBraces(x.Key), ["val"] = EscapeLiteralBraces(x.Value) }).ToArray());
            if (r.DeleteQuery.Count > 0) q["delete"] = StringArray(r.DeleteQuery.Select(EscapeLiteralBraces));
            o["query"] = q;
        }
        return o;

        static void List<T>(JsonObject to, string key, IEnumerable<T> items, Func<T, JsonObject> json)
        {
            if (items.Select(x => (JsonNode)json(x)).ToArray() is { Length: > 0 } list) to[key] = new JsonArray(list);
        }
    }

    // ------------------------------------------------------------------ error pages

    /// <summary>The host's error pages followed by the global ones, without those that cannot be used on this server.</summary>
    private static List<ErrorPage> UsablePages(SiteHost? h, string label, Ctx ctx)
    {
        var list = new List<ErrorPage>();
        foreach (var (p, where) in (h?.ErrorPages ?? []).Select(p => (p, $"Host '{label}': the error page"))
                     .Concat((ctx.Input.Settings.ErrorPages ?? []).Select(p => (p, "Settings > Caddy: the error page"))))
        {
            var problem = WebsiteValidation.ErrorPageError(p)?.Message
                          ?? (p.Kind == ErrorPageKind.File ? Services.CaddyStorage.StaticRootProblem(WebsiteValidation.FolderOf(p.FilePath!), ctx.Input.Settings, ctx.Input.Paths)?.Message : null);
            if (problem is null) list.Add(p);
            else ctx.Warn($"{where} for {p.Status} was not applied: {problem}");
        }
        return list;
    }

    private static void SetPageStatuses(List<ErrorPage> pages, Ctx ctx)
    {
        ctx.PageStatuses.Clear();
        ctx.PageStatuses.UnionWith(pages.SelectMany(p => WebsiteValidation.ErrorStatuses(p.Status)!));
    }

    /// <summary>A refusal the manager answers itself (hidden file, access list, exploit pattern), raised as an error when there is an error page for it.</summary>
    private static JsonObject Refuse(JsonObject answer, Ctx ctx)
    {
        var status = answer["status_code"]!.GetValue<int>();
        return ctx.PageStatuses.Contains(status) || ctx.PageStatuses.Contains(status / 100) ? new JsonObject { ["handler"] = "error", ["status_code"] = status } : answer;
    }

    /// <summary>
    /// Error route of a host: its response headers (Caddy drops the headers of the failed request), then the error page.
    /// Null when it has neither. Without pages this is exactly <see cref="ErrorHeadersHandler"/>.
    /// </summary>
    private static JsonObject? ErrorHandler(Site site, bool plainHttp, Ctx ctx)
    {
        var headers = ErrorHeadersHandler(site.Host, plainHttp);
        var pages = UsablePages(site.Host, site.Domains[0], ctx);
        return pages.Count == 0 ? headers : ErrorSubroute(headers, pages);
    }

    private static JsonObject ErrorSubroute(JsonObject? headers, List<ErrorPage> pages)
    {
        var routes = new JsonArray();
        if (headers is not null) routes.Add(Handle(headers));
        foreach (var p in pages)
        {
            var codes = WebsiteValidation.ErrorStatuses(p.Status)!;
            var exact = codes.Where(c => c > 9).ToList();
            var parts = codes.Where(c => c <= 9).Select(c => $"({{http.error.status_code}} >= {c}00 && {{http.error.status_code}} <= {c}99)").ToList();
            if (exact.Count > 0) parts.Insert(0, $"{{http.error.status_code}} in [{string.Join(", ", exact)}]");
            routes.Add(Match(new JsonObject { ["expression"] = string.Join(" || ", parts) }, PageHandlers(p, "{http.error.status_code}")));
        }
        return Subroute(routes);
    }

    /// <summary>"intercept": the same pages for error responses that a backend, PHP or a custom route sends itself.</summary>
    private static void AddIntercept(JsonArray routes, Site site, Ctx ctx)
    {
        if (!site.Host.ErrorPagesForResponses) return;
        var pages = UsablePages(site.Host, site.Domains[0], ctx);
        if (pages.Count == 0) return;
        var handlers = new JsonArray();
        foreach (var p in pages)
        {
            // Headers that describe the body being replaced; the original ones are already set on the response.
            var clean = new JsonObject
            {
                ["handler"] = "headers",
                ["response"] = new JsonObject { ["delete"] = new JsonArray("Content-Length", "Content-Encoding", "Content-Type", "Content-Range", "Content-Disposition", "Etag", "Last-Modified", "Accept-Ranges") },
            };
            // The file server only answers GET and HEAD, and the failed request may have been a POST.
            JsonNode[] prepare = p.Kind == ErrorPageKind.File ? [clean, new JsonObject { ["handler"] = "rewrite", ["method"] = "GET" }] : [clean];
            handlers.Add(new JsonObject
            {
                ["match"] = new JsonObject { ["status_code"] = new JsonArray(WebsiteValidation.ErrorStatuses(p.Status)!.Select(c => (JsonNode)c).ToArray()) },
                ["routes"] = new JsonArray(Handle([.. prepare, .. PageHandlers(p, "{http.intercept.status_code}")])),
            });
        }
        routes.Add(Handle(new JsonObject { ["handler"] = "intercept", ["handle_response"] = handlers }));
    }

    private static JsonNode[] PageHandlers(ErrorPage p, string statusPlaceholder)
    {
        JsonNode status = p.ResponseStatus is int s ? s : statusPlaceholder;
        switch (p.Kind)
        {
            case ErrorPageKind.Redirect:
                return [new JsonObject { ["handler"] = "static_response", ["status_code"] = 302, ["headers"] = new JsonObject { ["Location"] = new JsonArray(EscapeLiteralBraces(p.RedirectUrl!)) } }];
            case ErrorPageKind.File:
                return
                [
                    new JsonObject { ["handler"] = "rewrite", ["uri"] = "/" + WebsiteValidation.FileName(p.FilePath!) },
                    new JsonObject { ["handler"] = "file_server", ["root"] = WebsiteValidation.FolderOf(p.FilePath!), ["status_code"] = status, ["canonical_uris"] = false },
                ];
            default:
                return [new JsonObject { ["handler"] = "static_response", ["status_code"] = status, ["body"] = p.Body ?? "", ["headers"] = new JsonObject { ["Content-Type"] = new JsonArray(p.ContentType) } }];
        }
    }

    // ------------------------------------------------------------------ static sites

    private static JsonObject NotFound(Ctx ctx) => Refuse(PlainText(404, "404 Not Found\n"), ctx);

    /// <summary>
    /// 404 for SiteHost.Files.Hidden. By request path, because file_server's "hide" is case-sensitive while Windows is not;
    /// "hide" is set as well (<see cref="ApplyFileOptions(JsonObject, string, WebsiteFileOptions)"/>) to keep them out of listings.
    /// </summary>
    private static void AddHiddenFiles(JsonArray routes, WebsiteFileOptions f, Ctx ctx)
    {
        if (f.Hidden.Count == 0) return;
        static string Glob(string x) => Regex.Escape(x).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal).Replace(@"\ ", " ", StringComparison.Ordinal);
        var patterns = f.Hidden.Select(x => x.StartsWith('/') ? "^" + Glob(x.TrimEnd('/')) : "/" + Glob(x));
        routes.Add(Match(new JsonObject { ["path_regexp"] = new JsonObject { ["name"] = "cpm_hidden_own", ["pattern"] = $"(?i)({string.Join("|", patterns)})[. ]*(/|$)" } }, NotFound(ctx)));
    }

    private static void ApplyFileOptions(JsonObject fs, string root, WebsiteFileOptions f)
    {
        if (f.Hidden.Count > 0)
        {
            var hide = fs["hide"] as JsonArray ?? new JsonArray();
            var sep = root.Contains('\\') ? '\\' : '/';
            foreach (var x in f.Hidden) hide.Add(x.StartsWith('/') ? root.TrimEnd('\\', '/') + x.TrimEnd('/').Replace('/', sep) : x);
            fs["hide"] = hide;
        }
        if (f.IndexNames.Count > 0) fs["index_names"] = StringArray(f.IndexNames);
        if (f.CanonicalUris is bool canonical) fs["canonical_uris"] = canonical;
        if (f.StatusCode is int status) fs["status_code"] = status;
        if (f.Precompressed.Count > 0)
        {
            var o = new JsonObject();
            foreach (var x in f.Precompressed) o[x] = new JsonObject();
            fs["precompressed"] = o;
            fs["precompressed_order"] = StringArray(f.Precompressed);
        }
        if (f.EtagExtensions.Count > 0) fs["etag_file_extensions"] = StringArray(f.EtagExtensions);
    }

    private static void ApplyBrowseOptions(JsonObject browse, WebsiteFileOptions f, string label, Ctx ctx)
    {
        if (f.BrowseSort is not null || f.BrowseDescending) browse["sort"] = f.BrowseDescending ? new JsonArray(f.BrowseSort ?? "name", "desc") : new JsonArray(f.BrowseSort!);
        if (f.BrowseLimit is int limit) browse["file_limit"] = limit;
        if (f.BrowseRevealSymlinks) browse["reveal_symlinks"] = true;
        if (f.BrowseTemplatePath is { } template)
        {
            if (Services.CaddyStorage.StaticRootProblem(WebsiteValidation.FolderOf(template), ctx.Input.Settings, ctx.Input.Paths) is { } problem)
                ctx.Warn($"Host '{label}': the listing template was not applied: {problem.Message}");
            // With backslashes Caddy names the template after the whole path (path.Base in browse.go makeBrowseTemplate) while
            // Go names the parsed file "list.html", so the listing stays empty. Windows accepts forward slashes.
            // Reported: https://github.com/caddyserver/caddy/issues/8612 (remove this once the pinned Caddy has the fix).
            else browse["template_file"] = template.Replace('\\', '/');
        }
    }

    private static void AddTemplates(JsonArray routes, SiteHost h, string root, string label, Ctx ctx)
    {
        if (h.Templates is not { Enabled: true } t || h.Php is { Enabled: true } || !Usable(WebsiteValidation.TemplatesError(t), "templates were", label, ctx)) return;
        var o = new JsonObject { ["handler"] = "templates", ["file_root"] = root };
        if (t.MimeTypes.Count > 0) o["mime_types"] = StringArray(t.MimeTypes);
        if (t.OpenDelimiter is not null) o["delimiters"] = new JsonArray(t.OpenDelimiter, t.CloseDelimiter);
        routes.Add(Handle(o));
    }

    /// <summary>
    /// PHP: what Caddy's php_fastcgi directive expands to, with two differences. A script only reaches PHP when the file
    /// matcher found it (or the index script), so "/upload/image.jpg/x.php" never runs image.jpg. And whatever PHP does not
    /// take is answered with 404 when it is a script file, so its source is never sent: not on a site without PHP, not while
    /// PHP is switched off, not when the settings are unusable, and not for backup copies such as config.php.bak. When PHP is
    /// stopped, the proxy answers 502; the file server never sees the request.
    /// https://github.com/caddyserver/caddy/blob/v2.11.9/modules/caddyhttp/reverseproxy/fastcgi/caddyfile.go
    /// </summary>
    private static void AddPhp(JsonArray routes, SiteHost h, string root, string label, Ctx ctx)
    {
        var p = h.Php;
        if (p is { Enabled: true } && Usable(WebsiteValidation.PhpError(p), "PHP was", label, ctx))
        {
            var upstreams = new JsonArray();
            foreach (var address in p.Addresses)
            {
                FastCgiProbe.TryParseAddress(address, out var host, out var port);
                if (ctx.Input.EndpointGuard?.Check(host, port) is { } problem) ctx.Warn($"Host '{label}': the PHP address {address} was not used: {problem}");
                else upstreams.Add(new JsonObject { ["dial"] = NetUtil.HostPort(host, port) });
            }
            if (upstreams.Count > 0) AddPhpRoutes(routes, p, root, upstreams, ctx);
        }
        // Extensions of the site's own ("split" in a Caddyfile) are scripts as well.
        var own = (p?.Extensions ?? []).Select(e => e[1..]).Where(e => Regex.IsMatch(e, "^[a-z0-9]+$")).ToList();
        routes.Add(new JsonObject
        {
            ["match"] = new JsonArray(new[] { p is null ? SourcePathPattern : ScriptPathPattern }.Concat(own.Count == 0 ? [] : [$@"(?i)\.({string.Join("|", own)})([.:~ _\-][^/]*)?(/|$)"])
                .Select((pattern, i) => (JsonNode)new JsonObject { ["path_regexp"] = new JsonObject { ["name"] = "cpm_script" + i, ["pattern"] = pattern } }).ToArray()),
            ["handle"] = new JsonArray(NotFound(ctx)),
        });
    }

    private static void AddPhpRoutes(JsonArray routes, PhpOptions p, string root, JsonArray upstreams, Ctx ctx)
    {
        var extensions = p.Extensions.Count == 0 ? [".php"] : p.Extensions;
        var index = p.Index ?? "index.php";
        var folderIndex = "{http.request.uri.path}/" + index;

        // /folder → /folder/. Relative to the last path segment, so it cannot leave this host (caddy PR #8285).
        var last = InstalledCaddyOlderThan(ctx.Input.InstalledVersion, EscapedFilePlaceholderVersion) ? "file" : "file_escaped";
        routes.Add(Match(new JsonObject
        {
            ["file"] = new JsonObject { ["root"] = root, ["try_files"] = new JsonArray(folderIndex) },
            ["not"] = new JsonArray(new JsonObject { ["path"] = new JsonArray("*/") }),
        }, new JsonObject
        {
            ["handler"] = "static_response", ["status_code"] = 308,
            ["headers"] = new JsonObject { ["Location"] = new JsonArray($"./{{http.request.orig_uri.path.{last}}}/{{http.request.orig_uri.prefixed_query}}") },
        }));

        var file = new JsonObject { ["root"] = root, ["try_files"] = new JsonArray("{http.request.uri.path}", folderIndex), ["split_path"] = StringArray(extensions) };
        if (p.FrontController)
        {
            file["try_files"]!.AsArray().Add(index);
            file["try_policy"] = "first_exist_fallback";
        }

        var transport = new JsonObject { ["protocol"] = "fastcgi", ["root"] = p.RootPath ?? root, ["split_path"] = StringArray(extensions) };
        if (p.Env.Count > 0) transport["env"] = StringMap(p.Env, v => EscapeLiteralBraces(v));
        if (p.DialTimeoutSeconds is int dial) transport["dial_timeout"] = Seconds(dial);
        if (p.ReadTimeoutSeconds is int read) transport["read_timeout"] = Seconds(read);
        if (p.WriteTimeoutSeconds is int write) transport["write_timeout"] = Seconds(write);
        if (p.LogErrors) transport["capture_stderr"] = true;
        if (p.ResolveRootSymlink) transport["resolve_root_symlink"] = true;
        var proxy = new JsonObject { ["handler"] = "reverse_proxy", ["transport"] = transport };
        if (p.RequestBuffersKb is int buffers) proxy["request_buffers"] = buffers * 1024L;
        // Another server is only tried when PHP could not be reached (always retried). Without retry_match Caddy also repeats
        // a GET that failed later, for example at the read timeout, and so would run a slow script again and again.
        if (upstreams.Count > 1)
            proxy["load_balancing"] = new JsonObject
            {
                ["selection_policy"] = new JsonObject { ["policy"] = "least_conn" }, ["try_duration"] = "5s",
                ["retry_match"] = new JsonArray(new JsonObject { ["expression"] = "false" }),
            };
        proxy["upstreams"] = upstreams;

        routes.Add(Match(new JsonObject { ["file"] = file },
            new JsonObject { ["handler"] = "rewrite", ["uri"] = "{http.matchers.file.relative}" },
            Subroute(new JsonArray(Match(new JsonObject { ["path"] = StringArray(extensions.Select(e => "*" + e)) }, proxy)))));
    }
}
