using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CaddyManager.Config.Generation;
using CaddyManager.Config.Validation;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Import;

/// <summary>php_fastcgi, file_server options, templates, encode options, request_body, rewrite / uri / redir / respond with matchers, and handle_errors.</summary>
public static partial class CaddyfileImporter
{
    private static List<string>? Strings(JsonNode? n) => n is JsonArray a && a.All(x => Str(x) is not null) ? a.Select(x => Str(x)!).ToList() : null;
    private static bool Only(JsonObject o, params string[] keys) => o.All(p => keys.Contains(p.Key));

    // ------------------------------------------------------------------ handlers

    private static bool TryBodyLimit(JsonObject h, SiteState site, ImportContext ctx)
    {
        if (!Only(h, "handler", "max_size") || h["max_size"] is not JsonValue v || !v.TryGetValue<long>(out var bytes) || bytes <= 0 || bytes > WebsiteValidation.MaxBodyKb * 1024L) return false;
        site.Host.MaxRequestBodyKb = (int)((bytes + 1023) / 1024);
        if (bytes % 1024 != 0) ctx.Warn($"'{site.Label}': the largest request body ({bytes} bytes) was rounded up to {site.Host.MaxRequestBodyKb} KiB.");
        return true;
    }

    private static void ImportEncode(JsonObject h, SiteState site, ImportContext ctx)
    {
        var c = new CompressionOptions();
        var encodings = h["encodings"] as JsonObject ?? new JsonObject();
        var prefer = Strings(h["prefer"]) ?? encodings.Select(e => e.Key).ToList();
        if (!prefer.SequenceEqual(["zstd", "gzip"])) c.Encodings = prefer;
        c.GzipLevel = Int(encodings["gzip"]?["level"]);
        c.ZstdLevel = Str(encodings["zstd"]?["level"]);
        if (encodings["zstd"]?["checksum"] is JsonValue checksum) c.ZstdChecksum = checksum.GetValueKind() == JsonValueKind.True;
        c.MinLengthBytes = Int(h["minimum_length"]);
        if (h["match"] is JsonObject m)
        {
            if (Only(m, "headers") && m["headers"] is JsonObject mh && Only(mh, "Content-Type") && Strings(mh["Content-Type"]) is { } types) c.ContentTypes = types;
            else ctx.Warn($"'{site.Label}': the response matcher of encode is not imported: {Compact(m)}");
        }
        site.Host.Compression = true;
        if (WebsiteValidation.CompressionError(c) is { } e) ctx.Warn($"'{site.Label}': the encode options are not imported: {e.Message}");
        else site.Host.CompressionOptions = c; // Normalize drops it when nothing is set
    }

    private static bool TryTemplates(JsonObject h, SiteState site)
    {
        if (!Only(h, "handler", "file_root", "mime_types", "delimiters")) return false;
        var delimiters = Strings(h["delimiters"]);
        if (delimiters is not null && delimiters.Count != 2) return false;
        site.Host.Templates = new TemplateOptions { Enabled = true, MimeTypes = Strings(h["mime_types"]) ?? new(), OpenDelimiter = delimiters?[0], CloseDelimiter = delimiters?[1] };
        site.TemplatesRoute = new JsonObject { ["handle"] = new JsonArray(h.DeepClone()) };
        return true;
    }

    private static void ImportFileServer(JsonObject h, SiteState site, ImportContext ctx)
    {
        var f = new WebsiteFileOptions
        {
            IndexNames = Strings(h["index_names"]) ?? new(),
            Precompressed = Strings(h["precompressed_order"]) ?? (h["precompressed"] as JsonObject)?.Select(p => p.Key).ToList() ?? new(),
            EtagExtensions = Strings(h["etag_file_extensions"]) ?? new(),
            StatusCode = Int(h["status_code"]) ?? (int.TryParse(Str(h["status_code"]), out var s) ? s : null),
        };
        if (f.StatusCode == 200) f.StatusCode = null;
        if (h["canonical_uris"] is JsonValue canonical) f.CanonicalUris = canonical.GetValueKind() == JsonValueKind.True;
        foreach (var x in Strings(h["hide"]) ?? [])
        {
            if (x.EndsWith("Caddyfile", StringComparison.OrdinalIgnoreCase)) continue; // added by the adapter
            if (x.IndexOfAny(['/', '\\']) < 0 && WebsiteValidation.HiddenError(x) is null) f.Hidden.Add(x);
            else ctx.Warn($"'{site.Label}': file_server hides '{x}', which is a path on the server. Add it under Hidden files as a path from the root folder, such as /private.");
        }
        if (h["browse"] is JsonObject b)
        {
            site.Host.Browse = true;
            site.Host.BrowsePlainTimeFormat = Str(b["plain_time_format"]);
            var sort = Strings(b["sort"]) ?? [];
            (f.BrowseSort, f.BrowseDescending) = (sort.FirstOrDefault(x => x is not ("asc" or "desc")), sort.Contains("desc"));
            (f.BrowseLimit, f.BrowseTemplatePath) = (Int(b["file_limit"]), Str(b["template_file"]));
            f.BrowseRevealSymlinks = b["reveal_symlinks"] is JsonValue r && r.GetValueKind() == JsonValueKind.True;
            foreach (var key in b.Select(p => p.Key).Where(k => k is not ("plain_time_format" or "sort" or "file_limit" or "template_file" or "reveal_symlinks")))
                ctx.Warn($"'{site.Label}': file_server browse option '{key}' is not supported and was ignored.");
        }
        foreach (var key in h.Select(p => p.Key).Where(k => k is not ("handler" or "root" or "browse" or "hide" or "index_names" or "precompressed" or "precompressed_order" or "etag_file_extensions" or "status_code" or "canonical_uris")))
            ctx.Warn($"'{site.Label}': file_server option '{key}' is not supported and was ignored.");
        if (WebsiteValidation.FilesError(f) is { } e) ctx.Warn($"'{site.Label}': the file_server options are not imported: {e.Message}");
        else site.Host.Files = f;
    }

    // ------------------------------------------------------------------ php_fastcgi

    /// <summary>The three routes php_fastcgi expands to (folder redirect, rewrite, proxy), starting at <paramref name="i"/>; false when they do not all map.</summary>
    private static bool TryPhp(List<JsonObject> routes, int i, SiteState site)
    {
        if (i + 2 >= routes.Count || site.PhpRoutes.Count > 0) return false;
        static JsonObject? Matcher(JsonObject r) => r["match"] is JsonArray { Count: 1 } m ? m[0] as JsonObject : null;
        static JsonObject? Single(JsonObject r) => r["handle"] is JsonArray { Count: 1 } h ? h[0] as JsonObject : null;
        const string path = "{http.request.uri.path}";

        if (Matcher(routes[i])?["file"] is not JsonObject dir || Strings(dir["try_files"]) is not [var dirIndex] || !dirIndex.StartsWith(path + "/", StringComparison.Ordinal)
            || Single(routes[i]) is not { } redirect || Str(redirect["handler"]) != "static_response" || Int(redirect["status_code"]) != 308) return false;
        var index = dirIndex[(path.Length + 1)..];
        if (Matcher(routes[i + 1])?["file"] is not JsonObject file || Strings(file["split_path"]) is not { } split || Strings(file["try_files"]) is not { } tries
            || Single(routes[i + 1]) is not { } rewrite || Str(rewrite["uri"]) != "{http.matchers.file.relative}") return false;
        var front = tries.SequenceEqual([path, dirIndex, index]) && Str(file["try_policy"]) == "first_exist_fallback";
        if (!front && !(tries.SequenceEqual([path, dirIndex]) && file["try_policy"] is null)) return false;
        if (Strings(Matcher(routes[i + 2])?["path"]) is not { } paths || !paths.SequenceEqual(split.Select(x => "*" + x)) || Single(routes[i + 2]) is not { } proxy
            || !Only(proxy, "handler", "transport", "upstreams", "request_buffers") || proxy["transport"] is not JsonObject t || Str(t["protocol"]) != "fastcgi"
            || !Only(t, "protocol", "root", "split_path", "env", "dial_timeout", "read_timeout", "write_timeout", "capture_stderr", "resolve_root_symlink")) return false;

        static bool On(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;
        var p = new PhpOptions
        {
            Enabled = true, FrontController = front, Index = index == "index.php" ? null : index, RootPath = Str(t["root"]),
            Addresses = (proxy["upstreams"] as JsonArray)?.Select(u => Str(u?["dial"]) ?? "").ToList() ?? new(),
            Extensions = split is [".php"] ? new() : split,
            Env = (t["env"] as JsonObject)?.ToDictionary(e => e.Key, e => Str(e.Value) ?? "") ?? new(),
            LogErrors = On(t["capture_stderr"]), ResolveRootSymlink = On(t["resolve_root_symlink"]),
        };
        foreach (var (key, set) in new (string, Action<int>)[] { ("dial_timeout", v => p.DialTimeoutSeconds = v), ("read_timeout", v => p.ReadTimeoutSeconds = v), ("write_timeout", v => p.WriteTimeoutSeconds = v) })
            if (t[key] is not null && !Set(Whole(t[key], Second), set)) return false;
        if (proxy["request_buffers"] is { } buffers && !Set(Whole(buffers, 1024), v => p.RequestBuffersKb = v)) return false;
        if (WebsiteValidation.PhpError(p) is not null) return false;
        site.Host.Php = p;
        site.PhpRoutes.AddRange([routes[i], routes[i + 1], routes[i + 2]]);
        site.StaticRoot ??= Str(file["root"]);
        return true;
    }

    // ------------------------------------------------------------------ rules

    /// <summary>
    /// A rewrite, uri, redir or respond route → URL rule. The host uses only the first rule that matches, while a Caddyfile
    /// applies several rewrites one after another; so only what comes before the first rewrite, that rewrite, and others of
    /// its group ("rewrite" directives exclude each other) are mapped. Later ones stay advanced routes, which run after the rules.
    /// </summary>
    /// <summary>
    /// The only handler, or several "uri" lines of one route as one rewrite. That is the same only when no line does something
    /// Caddy runs before what an earlier line did.
    /// </summary>
    private static JsonObject? SingleHandler(JsonArray handle)
    {
        if (handle.Count == 1) return handle[0] as JsonObject;
        string[] order = ["uri", "strip_path_prefix", "strip_path_suffix", "uri_substring", "path_regexp", "rename", "set", "add", "replace", "delete"];
        var merged = new JsonObject { ["handler"] = "rewrite" };
        var last = -1;
        foreach (var item in handle)
        {
            if (item is not JsonObject h || Str(h["handler"]) != "rewrite") return null;
            var steps = h.Where(x => x.Key is not ("handler" or "query")).Concat(h["query"] as JsonObject ?? new JsonObject())
                .Select(x => (x.Key, x.Value, Step: Array.IndexOf(order, x.Key))).OrderBy(x => x.Step).ToList();
            if (steps.Count == 0 || steps[0].Step < 0 || steps[0].Step < last) return null;
            foreach (var (key, value, step) in steps)
            {
                var to = step < 5 ? merged : (JsonObject)(merged["query"] ??= new JsonObject());
                if (to[key] is null) to[key] = value?.DeepClone();
                else if (to[key] is JsonArray list && value is JsonArray more) foreach (var x in more) list.Add(x?.DeepClone());
                else return null;
                last = step;
            }
        }
        return last < 0 ? null : merged;
    }

    private static bool TryRule(JsonObject route, SiteState site)
    {
        if (site.Advanced.Count > 0 || route["handle"] is not JsonArray handle || SingleHandler(handle) is not { } h) return false;
        // "handle /path { respond ... }" wraps the handler in a subroute.
        if (Str(h["handler"]) == "subroute" && Flatten([new JsonObject { ["handle"] = handle.DeepClone() }]).ToList() is [{ } inner] && inner["match"] is null && inner["handle"] is JsonArray several && SingleHandler(several) is { } wrapped)
            h = wrapped;
        var group = Str(route["group"]);
        if (site.Rewrote && (group is null || group != site.RewriteGroup)) return false;
        var r = new UrlRule();
        if (route["match"] is JsonArray match)
        {
            if (match.Count != 1 || match[0] is not JsonObject m || !Only(m, "path", "path_regexp", "method", "header", "query")) return false;
            var regexName = "";
            if (m["path"] is not null) { if (Strings(m["path"]) is not { } p) return false; r.Paths = p; }
            if (m["method"] is not null) { if (Strings(m["method"]) is not { } methods) return false; r.Methods = methods; }
            if (m["path_regexp"] is JsonObject re) (r.PathRegex, regexName) = (Str(re["pattern"]), Str(re["name"]) ?? "");
            foreach (var (key, map) in new[] { ("header", r.Headers), ("query", r.Query) })
                foreach (var (name, values) in m[key] as JsonObject ?? new JsonObject())
                {
                    if (Strings(values) is not [var value]) return false;
                    map[name] = value;
                }
            // Groups of the expression are called {http.regexp.rule.N} here.
            if (r.PathRegex is not null)
                h = (JsonObject)JsonNode.Parse(h.ToJsonString().Replace(regexName.Length > 0 ? $"{{http.regexp.{regexName}." : "{http.regexp.", "{http.regexp.rule.", StringComparison.Ordinal))!;
        }
        switch (Str(h["handler"]))
        {
            case "static_response" when h["abort"] is null && h["close"] is null:
                var status = Int(h["status_code"]) ?? (int.TryParse(Str(h["status_code"]), out var code) ? code : 200);
                if (h["headers"] is JsonObject headers)
                {
                    if (!Only(headers, "Location") || Strings(headers["Location"]) is not [var location] || h["body"] is not null) return false;
                    (r.Action, r.Target, r.StatusCode) = (UrlRuleAction.Redirect, location, status);
                }
                else (r.Action, r.StatusCode, r.Body) = (UrlRuleAction.Respond, status, Str(h["body"]));
                break;
            case "rewrite":
                if (!Only(h, "handler", "uri", "strip_path_prefix", "strip_path_suffix", "uri_substring", "path_regexp", "query")) return false;
                (r.Target, r.StripPrefix, r.StripSuffix) = (Str(h["uri"]), Str(h["strip_path_prefix"]), Str(h["strip_path_suffix"]));
                foreach (var (key, regex) in new[] { ("uri_substring", false), ("path_regexp", true) })
                    foreach (var item in h[key] as JsonArray ?? new JsonArray())
                    {
                        if (item is not JsonObject x || !Only(x, "find", "replace", "limit")) return false;
                        r.Replacements.Add(new UrlReplacement { Regex = regex, Find = Str(x["find"]) ?? "", Replace = Str(x["replace"]) ?? "", Limit = Int(x["limit"]) is int limit and not 0 ? limit : null });
                    }
                if (h["query"] is JsonObject q)
                {
                    if (!Only(q, "rename", "set", "add", "replace", "delete")) return false;
                    foreach (var (key, kind) in new[] { ("rename", QueryChangeKind.Rename), ("add", QueryChangeKind.Add), ("replace", QueryChangeKind.Replace) })
                        foreach (var item in q[key] as JsonArray ?? new JsonArray())
                        {
                            if (item is not JsonObject x || !Only(x, "key", "val", "search", "search_regexp", "replace")) return false;
                            var regex = Str(x["search_regexp"]) is { Length: > 0 };
                            r.QueryChanges.Add(new QueryChange
                            {
                                Kind = kind, Name = Str(x["key"]) ?? "", Value = Str(x[kind == QueryChangeKind.Replace ? "replace" : "val"]) ?? "",
                                Find = kind == QueryChangeKind.Replace ? Str(x[regex ? "search_regexp" : "search"]) ?? "" : null, Regex = regex,
                            });
                        }
                    foreach (var item in q["set"] as JsonArray ?? new JsonArray()) r.SetQuery[Str(item?["key"]) ?? ""] = Str(item?["val"]) ?? "";
                    r.DeleteQuery = Strings(q["delete"]) ?? new();
                }
                break;
            default: return false;
        }
        if (WebsiteValidation.UrlRuleError(r) is not null) return false;
        site.Host.UrlRules.Add(r);
        if (r.Action == UrlRuleAction.Rewrite) (site.Rewrote, site.RewriteGroup) = (true, group);
        return true;
    }

    // ------------------------------------------------------------------ handle_errors

    [GeneratedRegex(@"\{http\.error\.status_code\} in \[([\d, ]+)\]")]
    private static partial Regex StatusList();
    [GeneratedRegex(@"\{http\.error\.status_code\} >= ([45])00 && \{http\.error\.status_code\} <= \1(99)")]
    private static partial Regex StatusClass();

    private static void ImportErrorPages(SiteHost d, JsonObject server, ImportContext ctx)
    {
        foreach (var site in (server["errors"]?["routes"] as JsonArray)?.OfType<JsonObject>().Where(r => HostMatch(r)?.Intersect(d.Domains, StringComparer.OrdinalIgnoreCase).Any() == true) ?? [])
        {
            foreach (var r in Flatten(site["handle"] is JsonArray { Count: 1 } only && Str(only[0]?["handler"]) == "subroute" ? only[0]!["routes"] as JsonArray ?? [] : [new JsonObject { ["handle"] = site["handle"]?.DeepClone() }]))
            {
                if (ErrorPageOf(r, d) is { } page) d.ErrorPages.Add(page);
                else
                {
                    ctx.Warn($"'{d.Domains[0]}': a handle_errors block could not be mapped to an error page and is not imported; add an error page for it.");
                    ctx.Unmapped.Add($"({d.Domains[0]}) handle_errors: {Compact(r)}");
                }
            }
        }
    }

    private static ErrorPage? ErrorPageOf(JsonObject route, SiteHost d)
    {
        var status = "4xx,5xx";
        if (route["match"] is JsonArray match)
        {
            if (match.Count != 1 || match[0] is not JsonObject m || !Only(m, "expression") || (Str(m["expression"]) ?? Str(m["expression"]?["expr"])) is not { } expr) return null;
            var rest = StatusClass().Replace(StatusList().Replace(expr, ""), "");
            if (rest.Trim(' ', '|', '(', ')').Length > 0) return null;
            status = string.Join(",", StatusList().Matches(expr).SelectMany(x => x.Groups[1].Value.Split(',')).Select(x => x.Trim()).Concat(StatusClass().Matches(expr).Select(x => x.Groups[1].Value + "xx")));
        }
        var handlers = Flatten([new JsonObject { ["handle"] = route["handle"]?.DeepClone() }]).ToList() is var inner && inner.All(x => x["match"] is null)
            ? inner.SelectMany(x => x["handle"] as JsonArray ?? []).OfType<JsonObject>().ToList() : [];
        var p = new ErrorPage { Status = status };
        switch (handlers)
        {
            case [var h] when Str(h["handler"]) == "static_response" && h["abort"] is null:
                p.ResponseStatus = Int(h["status_code"]) ?? (int.TryParse(Str(h["status_code"]), out var code) ? code : null);
                var headers = h["headers"] as JsonObject ?? new JsonObject();
                if (Strings(headers["Location"]) is [var location]) (p.Kind, p.RedirectUrl, p.ResponseStatus) = (ErrorPageKind.Redirect, location, null);
                else if (!Only(headers, "Content-Type")) return null;
                else (p.Body, p.ContentType) = (Str(h["body"]) ?? "", Strings(headers["Content-Type"]) is [var ct] ? ct : "text/plain; charset=utf-8");
                break;
            case [var rw, var fs] when Str(rw["handler"]) == "rewrite" && Only(rw, "handler", "uri") && Str(fs["handler"]) == "file_server" && Only(fs, "handler", "root", "hide", "status_code"):
                var file = Str(rw["uri"]) ?? "";
                if ((Str(fs["root"]) ?? d.RootPath) is not { } root || !file.StartsWith('/')) return null;
                p.Kind = ErrorPageKind.File;
                p.FilePath = root.TrimEnd('/', '\\') + (root.Contains('\\') ? file.Replace('/', '\\') : file);
                break;
            default: return null;
        }
        return WebsiteValidation.ErrorPageError(p) is null ? p : null;
    }
}
