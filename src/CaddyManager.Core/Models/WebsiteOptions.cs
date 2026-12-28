namespace CaddyManager.Core.Models;

// Optional settings of what a host serves. Every unset value (null, empty, false) leaves the field out of the generated
// configuration, so Caddy's own default applies.

/// <summary>The database stores an empty text as null, also inside a map; both mean "" here.</summary>
internal static class StoredText
{
    public static Dictionary<string, string> NoNulls(Dictionary<string, string>? map)
    {
        map ??= new();
        foreach (var key in map.Where(x => x.Value is null).Select(x => x.Key).ToList()) map[key] = "";
        return map;
    }
}

/// <summary>
/// PHP for a static site: scripts are passed to a FastCGI server (php-cgi, PHP-FPM) the administrator installed and runs.
/// As long as this object exists, script files are never sent as text: they are answered with 404 while PHP is off or not
/// usable (<see cref="Enabled"/> false, no valid address).
/// </summary>
public sealed class PhpOptions
{
    public bool Enabled { get; set; }
    /// <summary>"host:port" of the FastCGI servers. A php-cgi without PHP_FCGI_CHILDREN answers one request at a time, so several may be listed; the least busy one is used.</summary>
    public List<string> Addresses { get; set; } = new();
    /// <summary>The site's folder as PHP sees it, when PHP runs on another computer or in a container; null = SiteHost.RootPath.</summary>
    public string? RootPath { get; set; }
    /// <summary>Script of a folder; null = index.php.</summary>
    public string? Index { get; set; }
    /// <summary>Pass paths that do not exist to the index script (WordPress, Laravel, ...).</summary>
    public bool FrontController { get; set; } = true;
    /// <summary>Script extensions; empty = .php. The part of the path after the script becomes PATH_INFO.</summary>
    public List<string> Extensions { get; set; } = new();
    /// <summary>Additional FastCGI variables. Values may contain request placeholders. Administrators only.</summary>
    public Dictionary<string, string> Env { get; set => field = StoredText.NoNulls(value); } = new();
    public int? DialTimeoutSeconds { get; set; }
    public int? ReadTimeoutSeconds { get; set; }
    public int? WriteTimeoutSeconds { get; set; }
    /// <summary>
    /// FastCGI needs the length of a request body. A body sent without one is read into memory up to this size to measure it,
    /// and a longer one is refused with 411. null = Caddy's 4 KiB.
    /// </summary>
    public int? RequestBuffersKb { get; set; }
    /// <summary>Write what PHP sends to stderr to Caddy's log (capture_stderr).</summary>
    public bool LogErrors { get; set; }
    /// <summary>Give PHP the real folder when the root folder is a link (resolve_root_symlink).</summary>
    public bool ResolveRootSymlink { get; set; }
}

/// <summary>Details of the file server of a static site.</summary>
public sealed class WebsiteFileOptions
{
    /// <summary>"zstd", "br", "gzip": serve file.js.zst / .br / .gz next to file.js, in this order of preference.</summary>
    public List<string> Precompressed { get; set; } = new();
    /// <summary>Files shown for a folder; empty = index.html, index.txt.</summary>
    public List<string> IndexNames { get; set; } = new();
    /// <summary>Files and folders that are answered with 404 and not listed: a name or pattern (*.bak), or a path from the root folder (/private).</summary>
    public List<string> Hidden { get; set; } = new();
    /// <summary>Redirect /folder to /folder/ and /file/ to /file; null = Caddy default (on).</summary>
    public bool? CanonicalUris { get; set; }
    /// <summary>Extensions of files that contain the ETag of the file they belong to, e.g. ".etag" for app.js.etag.</summary>
    public List<string> EtagExtensions { get; set; } = new();
    /// <summary>Status of every file served, e.g. 503 for a maintenance site; null = 200.</summary>
    public int? StatusCode { get; set; }
    /// <summary>"name" | "namedirfirst" | "size" | "time"; null = Caddy default (name, folders first).</summary>
    public string? BrowseSort { get; set; }
    public bool BrowseDescending { get; set; }
    /// <summary>Most entries of a listing; null = Caddy default (10,000).</summary>
    public int? BrowseLimit { get; set; }
    /// <summary>Show where symbolic links point to.</summary>
    public bool BrowseRevealSymlinks { get; set; }
    /// <summary>Go HTML template used instead of Caddy's listing page (absolute path).</summary>
    public string? BrowseTemplatePath { get; set; }
}

/// <summary>Caddy's templates handler for a static site: text files are executed as Go templates before they are sent.</summary>
public sealed class TemplateOptions
{
    public bool Enabled { get; set; }
    /// <summary>Empty = text/html, text/plain, text/markdown.</summary>
    public List<string> MimeTypes { get; set; } = new();
    /// <summary>Both or none; null = "{{" and "}}".</summary>
    public string? OpenDelimiter { get; set; }
    public string? CloseDelimiter { get; set; }
}

/// <summary>Details of SiteHost.Compression.</summary>
public sealed class CompressionOptions
{
    /// <summary>"zstd" and/or "gzip", in order of preference; empty = zstd, gzip.</summary>
    public List<string> Encodings { get; set; } = new();
    /// <summary>1 (fastest) to 9 (smallest); null = 5.</summary>
    public int? GzipLevel { get; set; }
    /// <summary>"fastest" | "default" | "better" | "best"; null = default.</summary>
    public string? ZstdLevel { get; set; }
    /// <summary>Add a checksum to zstd responses; null = Caddy default. Caddy v2.11.4+.</summary>
    public bool? ZstdChecksum { get; set; }
    /// <summary>Smaller responses are not compressed; null = 512 bytes.</summary>
    public int? MinLengthBytes { get; set; }
    /// <summary>Content types to compress ("text/*"); empty = Caddy's list of text formats.</summary>
    public List<string> ContentTypes { get; set; } = new();
}

public enum ErrorPageKind
{
    /// <summary>ErrorPage.Body.</summary>
    Text,
    /// <summary>ErrorPage.FilePath.</summary>
    File,
    /// <summary>302 to ErrorPage.RedirectUrl.</summary>
    Redirect,
}

/// <summary>What visitors see instead of an error. The first page whose status matches is used; a host's pages come before the global ones.</summary>
public sealed class ErrorPage
{
    /// <summary>"404", "502,503", "4xx", "5xx" or a combination, separated by commas.</summary>
    public string Status { get; set; } = "";
    public ErrorPageKind Kind { get; set; } = ErrorPageKind.Text;
    /// <summary>May contain placeholders such as {http.error.status_code}.</summary>
    public string? Body { get; set; }
    public string ContentType { get; set; } = "text/html; charset=utf-8";
    /// <summary>Absolute path of the file to send.</summary>
    public string? FilePath { get; set; }
    /// <summary>http(s) URL, or a path of the same host.</summary>
    public string? RedirectUrl { get; set; }
    /// <summary>Status to answer with instead of the original one (Text and File).</summary>
    public int? ResponseStatus { get; set; }
}

public enum UrlRuleAction
{
    /// <summary>Change the request inside the server; the visitor's address stays the same.</summary>
    Rewrite,
    /// <summary>Send the visitor to UrlRule.Target.</summary>
    Redirect,
    /// <summary>Answer with UrlRule.StatusCode and UrlRule.Body.</summary>
    Respond,
}

/// <summary>A rewrite, redirect or fixed answer for some requests of a host. The first rule whose conditions all match is used.</summary>
public sealed class UrlRule
{
    /// <summary>Caddy path matchers ("/old", "/blog/*", "*.asp"), one of which must match; empty = every path.</summary>
    public List<string> Paths { get; set; } = new();
    /// <summary>Regular expression for the path; groups are available as {http.regexp.rule.1}.</summary>
    public string? PathRegex { get; set; }
    public List<string> Methods { get; set; } = new();
    /// <summary>Header → value ("*" = present, "prefix*", "*suffix", "*part*").</summary>
    public Dictionary<string, string> Headers { get; set => field = StoredText.NoNulls(value); } = new();
    /// <summary>Query parameter → value ("*" = present).</summary>
    public Dictionary<string, string> Query { get; set => field = StoredText.NoNulls(value); } = new();

    public UrlRuleAction Action { get; set; } = UrlRuleAction.Rewrite;
    /// <summary>Rewrite: new path and/or "?query". Redirect: http(s) URL or path. {http.request.uri} etc. are allowed.</summary>
    public string? Target { get; set; }
    /// <summary>Redirect: 301, 302 (null), 303, 307 or 308. Respond: 200-599 (null = 403).</summary>
    public int? StatusCode { get; set; }
    /// <summary>Respond: plain text; null = no body.</summary>
    public string? Body { get; set; }

    // Rewrite: changes to the path and query. Caddy applies them after Target in this order: prefix, suffix, texts,
    // regular expressions, then the query: rename, set, add, replace, delete.
    public string? StripPrefix { get; set; }
    public string? StripSuffix { get; set; }
    public List<UrlReplacement> Replacements { get; set; } = new();
    /// <summary>Rename, add or replace; Caddy runs all of one kind before the next, each kind in the order of the list.</summary>
    public List<QueryChange> QueryChanges { get; set; } = new();
    public Dictionary<string, string> SetQuery { get; set => field = StoredText.NoNulls(value); } = new();
    public List<string> DeleteQuery { get; set; } = new();
}

/// <summary>A text replaced in path and query, or a regular expression replaced in the path (the new text may use $1).</summary>
public sealed class UrlReplacement
{
    public bool Regex { get; set; }
    public string Find { get; set => field = value ?? ""; } = "";
    /// <summary>Empty removes what was found.</summary>
    public string Replace { get; set => field = value ?? ""; } = "";
    /// <summary>Text only: how many occurrences to replace; null = all.</summary>
    public int? Limit { get; set; }
}

public enum QueryChangeKind { Add, Rename, Replace }

public sealed class QueryChange
{
    public QueryChangeKind Kind { get; set; }
    /// <summary>Parameter; for <see cref="QueryChangeKind.Replace"/> "*" means every parameter.</summary>
    public string Name { get; set => field = value ?? ""; } = "";
    /// <summary>Add: another value of the parameter. Rename: the new name. Replace: the new text ($1 with <see cref="Regex"/>).</summary>
    public string Value { get; set => field = value ?? ""; } = "";
    /// <summary>Replace: what to replace in the parameter's values.</summary>
    public string? Find { get; set; }
    public bool Regex { get; set; }
}
