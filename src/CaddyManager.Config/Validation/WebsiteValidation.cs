using System.Globalization;
using System.Text.RegularExpressions;
using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Validation;

/// <summary>Cleans and checks the optional settings of WebsiteOptions.cs. The generator uses the same checks, so a value stored before a rule existed is left out instead of making Caddy refuse the configuration.</summary>
public static partial class WebsiteValidation
{
    public const int MaxBodyKb = 1024 * 1024 * 1024; // 1 TiB
    public const int MaxRules = 100, MaxErrorPages = 30, MaxErrorPageText = 200_000;
    public static readonly string[] Precompressed = ["zstd", "br", "gzip"], CompressionEncodings = ["zstd", "gzip"], ZstdLevels = ["fastest", "default", "better", "best"],
        BrowseSorts = ["name", "namedirfirst", "size", "time"], HttpMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    [GeneratedRegex(@"^\.[a-z0-9]{1,10}$", RegexOptions.CultureInvariant)]
    private static partial Regex Extension();
    [GeneratedRegex(@"^\.[A-Za-z0-9._\-]{1,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex SidecarExtension();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvName();
    [GeneratedRegex(@"^[A-Za-z0-9!#$&^_.+*\-]+/[A-Za-z0-9!#$&^_.+*\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MimeType();
    [GeneratedRegex(@"\{[^{}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    // ------------------------------------------------------------------ normalisation

    private static string? T(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static List<string> L(IEnumerable<string>? v) => (v ?? []).Select(T).Where(x => x is not null).Select(x => x!).Distinct(StringComparer.Ordinal).ToList();
    private static Dictionary<string, string> Map(Dictionary<string, string>? v)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, x) in v ?? []) if (T(k) is { } key) o[key] = x?.Trim() ?? "";
        return o;
    }

    public static void Normalize(SiteHost h)
    {
        h.UrlRules ??= new();
        foreach (var r in h.UrlRules) Normalize(r);
        h.ErrorPages = Normalize(h.ErrorPages);
        if (h.ErrorPages.Count == 0 && h.Kind is HostKind.Redirect) h.ErrorPagesForResponses = false;
        if (h.CompressionOptions is { } c)
        {
            (c.Encodings, c.ContentTypes, c.ZstdLevel) = (L(c.Encodings).Select(x => x.ToLowerInvariant()).ToList(), L(c.ContentTypes).Select(x => x.ToLowerInvariant()).ToList(), T(c.ZstdLevel)?.ToLowerInvariant());
            if (c is { Encodings.Count: 0, GzipLevel: null, ZstdLevel: null, ZstdChecksum: null, MinLengthBytes: null, ContentTypes.Count: 0 }) h.CompressionOptions = null;
        }
        if (h.Kind != HostKind.Static)
        {
            (h.Php, h.Files, h.Templates) = (null, null, null);
            return;
        }
        if (h.Php is { } p)
        {
            (p.Addresses, p.RootPath, p.Index, p.Env) = (L(p.Addresses), T(p.RootPath), T(p.Index), Map(p.Env));
            p.Extensions = L(p.Extensions).Select(x => (x.StartsWith('.') ? x : "." + x).ToLowerInvariant()).Distinct().ToList();
        }
        if (h.Files is { } f)
        {
            (f.Precompressed, f.IndexNames, f.Hidden) = (L(f.Precompressed).Select(x => x.ToLowerInvariant()).Distinct().ToList(), L(f.IndexNames), L(f.Hidden).Select(x => x.Replace('\\', '/')).Distinct().ToList());
            f.EtagExtensions = L(f.EtagExtensions).Select(x => x.StartsWith('.') ? x : "." + x).ToList();
            (f.BrowseSort, f.BrowseTemplatePath) = (T(f.BrowseSort)?.ToLowerInvariant(), T(f.BrowseTemplatePath));
            if (f is { Precompressed.Count: 0, IndexNames.Count: 0, Hidden.Count: 0, CanonicalUris: null, EtagExtensions.Count: 0, StatusCode: null, BrowseSort: null, BrowseDescending: false, BrowseLimit: null, BrowseRevealSymlinks: false, BrowseTemplatePath: null })
                h.Files = null;
        }
        if (h.Templates is { } t)
        {
            (t.MimeTypes, t.OpenDelimiter, t.CloseDelimiter) = (L(t.MimeTypes).Select(x => x.ToLowerInvariant()).ToList(), T(t.OpenDelimiter), T(t.CloseDelimiter));
            if (t is { Enabled: false, MimeTypes.Count: 0, OpenDelimiter: null, CloseDelimiter: null }) h.Templates = null;
        }
    }

    public static void Normalize(CaddySettings s) => s.ErrorPages = Normalize(s.ErrorPages);

    private static List<ErrorPage> Normalize(List<ErrorPage>? pages)
    {
        foreach (var p in pages ?? [])
        {
            p.Status = string.Join(",", (p.Status ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToLowerInvariant()).Distinct());
            (p.FilePath, p.RedirectUrl) = (T(p.FilePath), T(p.RedirectUrl));
            p.ContentType = T(p.ContentType) ?? "text/html; charset=utf-8";
            if (p.Kind != ErrorPageKind.Text) p.Body = null;
            if (p.Kind != ErrorPageKind.File) p.FilePath = null;
            if (p.Kind != ErrorPageKind.Redirect) p.RedirectUrl = null;
            else p.ResponseStatus = null;
        }
        return pages ?? [];
    }

    private static void Normalize(UrlRule r)
    {
        (r.Paths, r.PathRegex, r.Methods) = (L(r.Paths), T(r.PathRegex), L(r.Methods).Select(x => x.ToUpperInvariant()).Distinct().ToList());
        (r.Headers, r.Query, r.SetQuery, r.DeleteQuery) = (Map(r.Headers), Map(r.Query), Map(r.SetQuery), L(r.DeleteQuery));
        r.Target = T(r.Target);
        (r.StripPrefix, r.StripSuffix) = (T(r.StripPrefix), T(r.StripSuffix));
        r.Replacements = (r.Replacements ?? []).Where(x => x is not null).ToList();
        foreach (var x in r.Replacements) (x.Find, x.Replace, x.Limit) = (x.Find.Trim(), x.Replace.Trim(), x.Regex ? null : x.Limit);
        r.QueryChanges = (r.QueryChanges ?? []).Where(x => x is not null).ToList();
        foreach (var x in r.QueryChanges)
        {
            (x.Name, x.Value) = (x.Name.Trim(), x.Value.Trim());
            (x.Find, x.Regex) = x.Kind == QueryChangeKind.Replace ? (T(x.Find), x.Regex) : (null, false);
        }
        if (r.Action != UrlRuleAction.Rewrite)
            (r.StripPrefix, r.StripSuffix, r.Replacements, r.QueryChanges, r.SetQuery, r.DeleteQuery) = (null, null, new(), new(), new(), new());
        else r.StatusCode = null;
        if (r.Action == UrlRuleAction.Respond) r.Target = null;
        else r.Body = null;
        if (string.IsNullOrEmpty(r.Body)) r.Body = null;
    }

    // ------------------------------------------------------------------ single values (also used by the generator)

    /// <summary>Status codes of an error page: codes 400-599 and the classes 4 and 5. Null when the text is not valid.</summary>
    public static List<int>? ErrorStatuses(string? status)
    {
        var list = new List<int>();
        foreach (var part in (status ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.ToLowerInvariant();
            if (p is "4xx" or "5xx") list.Add(p[0] - '0');
            else if (int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 400 and <= 599) list.Add(code);
            else return null;
        }
        return list.Count == 0 ? null : list.Distinct().ToList();
    }

    public static bool IsScriptFile(string path) => CaddyConfigGenerator.ScriptPath().IsMatch("/" + path.Replace('\\', '/').TrimStart('/'));

    /// <summary>Problem with a file Caddy sends as it is (error page, listing template), apart from its folder.</summary>
    private static string? FileError(string? path)
    {
        if (path is null) return "Enter the path of the file.";
        if (!ModelValidation.IsAbsolutePath(path)) return "Enter an absolute path, such as D:\\Sites\\errors\\404.html.";
        var name = FileName(path);
        if (name.Length == 0 || name.IndexOfAny(['*', '?', '{', '}', '%', '#', '[']) >= 0 || path.Contains('{')) return "Enter the path of one file, without placeholders and without the characters * ? { } % # [.";
        return IsScriptFile(name) ? "A script would be sent as text. Choose an HTML or text file." : null;
    }

    public static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
    public static string FolderOf(string path)
    {
        var i = path.LastIndexOfAny(['\\', '/']);
        return i <= 0 ? "/" : i == 2 && path[1] == ':' ? path[..3] : path[..i];
    }

    /// <summary>The first problem of an error page as (field, message), or null.</summary>
    public static (string Field, string Message)? ErrorPageError(ErrorPage p)
    {
        if (ErrorStatuses(p.Status) is null) return ("status", "Enter codes from 400 to 599, 4xx or 5xx, separated by commas.");
        if (p.ResponseStatus is < 200 or > 599) return ("responseStatus", "Enter 200 to 599, or leave empty to keep the error’s own status.");
        return p.Kind switch
        {
            ErrorPageKind.Text when (p.Body ?? "").Length > MaxErrorPageText => ("body", $"At most {MaxErrorPageText} characters. Use a file for longer pages."),
            ErrorPageKind.Text when ServerPlaceholders.In(p.Body ?? "") => ("body", "The placeholders {file.…} and {env.…} are not allowed here."),
            ErrorPageKind.Text when p.ContentType.Any(char.IsControl) => ("contentType", "The content type may not contain line breaks."),
            ErrorPageKind.File when FileError(p.FilePath) is { } m => ("filePath", m),
            ErrorPageKind.Redirect when TargetError(p.RedirectUrl) is { } m => ("redirectUrl", m),
            _ when !Enum.IsDefined(p.Kind) => ("kind", "Choose text, file or redirect."),
            _ => null,
        };
    }

    private static string? TargetError(string? url) =>
        url is null ? "Enter a URL (http:// or https://) or a path starting with /."
        : url.Any(c => char.IsControl(c) || c == ' ') ? "The URL may not contain spaces or line breaks."
        : ServerPlaceholders.In(url) ? "The placeholders {file.…} and {env.…} are not allowed here."
        : (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) || NetUtil.IsHttpUrl(Placeholder().Replace(url, "x")) ? null
        : "Enter a URL (http:// or https://) or a path starting with /.";

    public static (string Field, string Message)? UrlRuleError(UrlRule r)
    {
        foreach (var p in r.Paths)
        {
            if (p.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return ("paths", $"'{p}': a path may not contain spaces. Use * in its place.");
            if (!p.StartsWith('/') && !p.StartsWith('*')) return ("paths", $"'{p}': start a path with / (or * to match the end of paths, such as *.asp).");
        }
        if (r.PathRegex is { } re && RegexError(re) is { } rm) return ("pathRegex", rm);
        foreach (var m in r.Methods) if (!HttpMethods.Contains(m)) return ("methods", $"'{m}' is not one of {string.Join(", ", HttpMethods)}.");
        foreach (var (n, v) in r.Headers) if (!NetUtil.IsValidHeaderName(n) || v.Length == 0 || v.Any(char.IsControl)) return ("headers", $"'{n}': enter a header name and a value (* = any value).");
        foreach (var (n, v) in r.Query) if (n.Any(char.IsControl) || v.Length == 0 || v.Any(char.IsControl)) return ("query", $"'{n}': enter a parameter and a value (* = any value).");
        switch (r.Action)
        {
            case UrlRuleAction.Redirect:
                if (r.StatusCode is not (null or 301 or 302 or 303 or 307 or 308)) return ("statusCode", "Choose 301, 302, 303, 307 or 308.");
                return TargetError(r.Target) is { } t ? ("target", t) : null;
            case UrlRuleAction.Respond:
                if (r.StatusCode is < 200 or > 599) return ("statusCode", "Enter 200 to 599.");
                if (r.Body is { } b && (b.Length > MaxErrorPageText || ServerPlaceholders.In(b))) return ("body", "The text is too long, or contains {file.…} or {env.…}.");
                return null;
            case UrlRuleAction.Rewrite:
                if (r.Target is { } to)
                {
                    if (!to.StartsWith('/') && !to.StartsWith('?')) return ("target", "Start the new address with / or, to change only the query, with ?.");
                    if (to.Any(c => char.IsControl(c) || c is ' ' or '#')) return ("target", "The new address may not contain spaces, # or line breaks.");
                }
                foreach (var (field, text) in new[] { ("target", r.Target), ("stripPrefix", r.StripPrefix), ("stripSuffix", r.StripSuffix) })
                    if (text is not null && !Usable(text)) return (field, NotUsable);
                if (r.StripPrefix is { } sp && !sp.StartsWith('/')) return ("stripPrefix", "Start the prefix with /.");
                if (r.Replacements.Count > MaxChanges) return ("replacements", $"At most {MaxChanges} replacements.");
                for (var i = 0; i < r.Replacements.Count; i++)
                    if (ReplacementError(r.Replacements[i]) is { } x) return ($"replacements[{i}].{x.Field}", x.Message);
                if (r.QueryChanges.Count > MaxChanges) return ("queryChanges", $"At most {MaxChanges} changes.");
                for (var i = 0; i < r.QueryChanges.Count; i++)
                    if (QueryChangeError(r.QueryChanges[i]) is { } x) return ($"queryChanges[{i}].{x.Field}", x.Message);
                foreach (var (n, v) in r.SetQuery) if (!Usable(n) || !Usable(v)) return ("setQuery", $"'{n}': the name or value is not allowed.");
                foreach (var n in r.DeleteQuery) if (!Usable(n)) return ("deleteQuery", NotUsable);
                return (r.Target ?? r.StripPrefix ?? r.StripSuffix) is null && r.Replacements.Count + r.QueryChanges.Count + r.SetQuery.Count + r.DeleteQuery.Count == 0
                    ? ("target", "Enter the new address, or at least one of the changes below it.") : null;
            default: return ("action", "Choose rewrite, redirect or answer.");
        }
    }

    private const int MaxChanges = 50;
    private const string NotUsable = "Line breaks and the placeholders {file.…} and {env.…} are not allowed here.";
    private static bool Usable(string text) => !text.Any(char.IsControl) && !ServerPlaceholders.In(text);

    private static (string Field, string Message)? ReplacementError(UrlReplacement x) =>
        x.Find.Length == 0 ? ("find", "Enter what to replace.")
        : x.Regex && RegexError(x.Find) is { } m ? ("find", m)
        : !x.Regex && !Usable(x.Find) ? ("find", NotUsable)
        : !Usable(x.Replace) ? ("replace", NotUsable)
        : x.Limit is < 1 or > 10_000 ? ("limit", "Enter 1 to 10000, or leave empty for all.") : null;

    private static (string Field, string Message)? QueryChangeError(QueryChange x)
    {
        if (x.Kind is not (QueryChangeKind.Add or QueryChangeKind.Rename or QueryChangeKind.Replace)) return ("kind", "Choose add, rename or replace.");
        if (x.Name.Length == 0) return ("name", "Enter the name of the parameter.");
        if (!Usable(x.Name)) return ("name", NotUsable);
        if (!Usable(x.Value)) return ("value", NotUsable);
        if (x.Kind == QueryChangeKind.Rename) return x.Value.Length == 0 ? ("value", "Enter the new name.") : null;
        if (x.Kind == QueryChangeKind.Add) return null;
        if (string.IsNullOrEmpty(x.Find)) return ("find", "Enter what to replace.");
        return x.Regex ? RegexError(x.Find) is { } m ? ("find", m) : null : Usable(x.Find) ? null : ("find", NotUsable);
    }

    /// <summary>Obvious mistakes only: Caddy compiles the expression (RE2) when the change is applied and reports the rest.</summary>
    private static string? RegexError(string pattern)
    {
        if (pattern.Length > 1000) return "At most 1000 characters.";
        if (pattern.Contains("(?=", StringComparison.Ordinal) || pattern.Contains("(?!", StringComparison.Ordinal) || pattern.Contains("(?<=", StringComparison.Ordinal) || pattern.Contains("(?<!", StringComparison.Ordinal))
            return "Caddy's regular expressions (RE2) have no look-ahead or look-behind.";
        try { _ = new Regex(pattern.Replace("(?P<", "(?<", StringComparison.Ordinal), RegexOptions.None, TimeSpan.FromSeconds(1)); return null; }
        catch (ArgumentException ex) { return "Invalid regular expression: " + ex.Message; }
    }

    /// <summary>A name or pattern (no path separator), or a path from the root folder.</summary>
    public static string? HiddenError(string entry) =>
        entry.Length > 200 || entry.Any(char.IsControl) || entry.IndexOfAny([':', '{', '}', '[', ']']) >= 0 || entry.Trim('/', '*', '.', ' ').Length == 0 ? $"'{entry}' is not a usable name. Enter a file or folder name, a pattern such as *.bak, or a path such as /private."
        : entry.Split('/').Any(x => x == "..") ? $"'{entry}': '..' is not allowed."
        : entry.Contains('/') && !entry.StartsWith('/') ? $"'{entry}': start a path with /." : null;

    private static bool PlainFileName(string x) => x.Length <= 200 && x.IndexOfAny(['/', '\\', ':', '*', '?', '{', '}', '[', ']', '%', '#']) < 0 && !x.Any(char.IsControl) && x is not ("." or "..");

    public static (string Field, string Message)? PhpError(PhpOptions p)
    {
        if (p.Enabled && p.Addresses.Count == 0) return ("addresses", "Enter the address PHP listens on, such as 127.0.0.1:9000.");
        if (p.Addresses.Count > 64) return ("addresses", "At most 64 addresses.");
        foreach (var a in p.Addresses)
            if (!FastCgiProbe.TryParseAddress(a, out var host, out _) || !NetUtil.IsValidHost(host)) return ("addresses", $"'{a}' is not an address and port, such as 127.0.0.1:9000.");
        if (p.RootPath is { } r && (!ModelValidation.IsAbsolutePath(r) || r.Contains('{') || r.Any(char.IsControl))) return ("rootPath", "Enter an absolute path as PHP sees it.");
        if (p.Index is { } i && !PlainFileName(i)) return ("index", "Enter one file name, such as index.php.");
        foreach (var e in p.Extensions) if (!Extension().IsMatch(e)) return ("extensions", $"'{e}' is not an extension such as .php.");
        if (p.Index is { } idx && !(p.Extensions.Count == 0 ? [".php"] : p.Extensions).Any(e => idx.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return ("index", "The index script must have one of the script extensions.");
        foreach (var (n, v) in p.Env)
        {
            if (!EnvName().IsMatch(n)) return ("env", $"'{n}' is not a variable name.");
            if (v.Length > 4000 || v.Contains('\0') || ServerPlaceholders.In(v)) return ("env", $"'{n}': the value is too long, or contains {{file.…}} or {{env.…}}.");
        }
        if (p.RequestBuffersKb is < 1 or > 1_048_576) return ("requestBuffersKb", "Enter 1 to 1048576 KiB, or leave empty for 4.");
        foreach (var (v, field) in new[] { (p.DialTimeoutSeconds, "dialTimeoutSeconds"), (p.ReadTimeoutSeconds, "readTimeoutSeconds"), (p.WriteTimeoutSeconds, "writeTimeoutSeconds") })
            if (v is < 1 or > OptionsValidation.MaxTimeoutSeconds) return (field, $"Enter 1 to {OptionsValidation.MaxTimeoutSeconds} seconds, or leave empty for the default.");
        return null;
    }

    public static (string Field, string Message)? FilesError(WebsiteFileOptions f)
    {
        foreach (var x in f.Precompressed) if (!Precompressed.Contains(x)) return ("precompressed", $"'{x}' is not one of {string.Join(", ", Precompressed)}.");
        foreach (var x in f.IndexNames) if (!PlainFileName(x) || IsScriptFile(x)) return ("indexNames", $"'{x}' is not a file name that can be served. PHP has its own index setting.");
        foreach (var x in f.Hidden) if (HiddenError(x) is { } m) return ("hidden", m);
        foreach (var x in f.EtagExtensions) if (!SidecarExtension().IsMatch(x)) return ("etagExtensions", $"'{x}' is not an extension such as .etag.");
        if (f.StatusCode is < 200 or > 599) return ("statusCode", "Enter 200 to 599, or leave empty for 200.");
        if (f.BrowseSort is not null && !BrowseSorts.Contains(f.BrowseSort)) return ("browseSort", $"Choose one of {string.Join(", ", BrowseSorts)}.");
        if (f.BrowseLimit is < 1 or > 1_000_000) return ("browseLimit", "Enter 1 to 1000000, or leave empty for 10000.");
        return f.BrowseTemplatePath is not null && FileError(f.BrowseTemplatePath) is { } t ? ("browseTemplatePath", t) : null;
    }

    public static (string Field, string Message)? TemplatesError(TemplateOptions t)
    {
        foreach (var x in t.MimeTypes) if (!MimeType().IsMatch(x) || x.Contains('*')) return ("mimeTypes", $"'{x}' is not a content type such as text/html.");
        if ((t.OpenDelimiter is null) != (t.CloseDelimiter is null)) return (t.OpenDelimiter is null ? "openDelimiter" : "closeDelimiter", "Enter both delimiters or none.");
        return t.OpenDelimiter is { } o && (o == t.CloseDelimiter || o.Length > 20 || t.CloseDelimiter!.Length > 20) ? ("closeDelimiter", "The two delimiters must be different and at most 20 characters long.") : null;
    }

    public static (string Field, string Message)? CompressionError(CompressionOptions c)
    {
        foreach (var x in c.Encodings) if (!CompressionEncodings.Contains(x)) return ("encodings", $"'{x}' is not one of {string.Join(", ", CompressionEncodings)}.");
        if (c.GzipLevel is < 1 or > 9) return ("gzipLevel", "Enter 1 (fastest) to 9 (smallest), or leave empty for the default.");
        if (c.ZstdLevel is not null && !ZstdLevels.Contains(c.ZstdLevel)) return ("zstdLevel", $"Choose one of {string.Join(", ", ZstdLevels)}.");
        if (c.MinLengthBytes is < 1 or > 1024 * 1024 * 1024) return ("minLengthBytes", "Enter 1 or more bytes, or leave empty for 512.");
        foreach (var x in c.ContentTypes) if (!MimeType().IsMatch(x)) return ("contentTypes", $"'{x}' is not a content type such as text/html or application/*.");
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9 :/.,_+()\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainTimeText();

    /// <summary>
    /// With templates on the plain-text listing is executed too. Looking for the delimiter in the format is not enough,
    /// because parts of a format can print nothing (".999") and join what is around them.
    /// </summary>
    internal static string? TemplateTimeFormatError(SiteHost h) =>
        h.Templates is { Enabled: true } on && !string.IsNullOrWhiteSpace(h.BrowsePlainTimeFormat)
        && (!PlainTimeText().IsMatch(h.BrowsePlainTimeFormat) || PlainTimeText().IsMatch(on.OpenDelimiter ?? "{{"))
            ? "With templates on, the time format may only contain letters, digits, spaces and : / . , _ + - ( ), and the opening delimiter needs another character."
            : null;

    // ------------------------------------------------------------------ host and settings

    internal static void ValidateHost(SiteHost h, Action<string, string> add)
    {
        void One(string prefix, (string Field, string Message)? e) { if (e is { } x) add(prefix + "." + x.Field, x.Message); }
        if (h.MaxRequestBodyKb is < 0 or > MaxBodyKb) add("maxRequestBodyKb", $"Enter 1 to {MaxBodyKb} KiB, 0 for no limit on this host, or leave empty to use the value from Settings > Caddy.");
        if (h.CompressionOptions is { } c) One("compressionOptions", CompressionError(c));
        if (h.UrlRules.Count > MaxRules) add("urlRules", $"At most {MaxRules} rules per host.");
        for (var i = 0; i < h.UrlRules.Count; i++) One($"urlRules[{i}]", UrlRuleError(h.UrlRules[i]));
        Pages(h.ErrorPages, "errorPages", add);
        if (h.Php is { } p)
        {
            One("php", PhpError(p));
            if (p.Enabled && h.SpaFallback) add("spaFallback", "PHP already passes unknown paths to its index script. Turn one of the two off.");
            if (p.Enabled && h.Templates is { Enabled: true }) add("templates.enabled", "Templates cannot be used with PHP: text that visitors enter could be executed as a template.");
        }
        if (h.Files is { } f) One("files", FilesError(f));
        if (h.Templates is { } t) One("templates", TemplatesError(t));
        if (TemplateTimeFormatError(h) is { } format) add("browsePlainTimeFormat", format);
    }

    internal static void Validate(CaddySettings s, Validator v)
    {
        if (s.MaxRequestBodyKb is < 1 or > MaxBodyKb) v.Add("maxRequestBodyKb", $"Enter 1 to {MaxBodyKb} KiB, or leave empty for no limit.");
        Pages(s.ErrorPages, "errorPages", v.Add);
    }

    private static void Pages(List<ErrorPage> pages, string field, Action<string, string> add)
    {
        if (pages.Count > MaxErrorPages) add(field, $"At most {MaxErrorPages} error pages.");
        for (var i = 0; i < pages.Count; i++)
            if (ErrorPageError(pages[i]) is { } e) add($"{field}[{i}].{e.Field}", e.Message);
    }

    /// <summary>Files outside the root folder that these settings make Caddy publish, with the field they come from.</summary>
    public static IEnumerable<(string Field, string Path)> PublishedFiles(IReadOnlyList<ErrorPage> pages, WebsiteFileOptions? files = null)
    {
        for (var i = 0; i < pages.Count; i++)
            if (pages[i] is { Kind: ErrorPageKind.File, FilePath: { } path }) yield return ($"errorPages[{i}].filePath", path);
        if (files?.BrowseTemplatePath is { } template) yield return ("files.browseTemplatePath", template);
    }
}
