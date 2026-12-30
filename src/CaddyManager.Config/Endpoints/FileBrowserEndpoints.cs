using CaddyManager.Config.Validation;
using CaddyManager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CaddyManager.Config.Endpoints;

/// <summary>What a path field asks for when its Browse button is used.</summary>
/// <param name="Path">Folder to list, or a file whose folder is listed; empty = the drives.</param>
/// <param name="Website">The path will be served to visitors: only what a static site may use is offered.</param>
/// <param name="Extensions">Files to list (".pem"); empty list = every file; null = folders only.</param>
/// <param name="Nearest">When Path does not exist, list its nearest existing parent (opening the picker on a stale value).</param>
public sealed record BrowseInput(string? Path, bool Website, string?[]? Extensions, bool Nearest);

public sealed record BrowseEntry(string Name, string Path, bool Folder);

/// <param name="Path">The folder that was listed; "" = the drives.</param>
/// <param name="Parent">Folder one level up, "" = the drives; null at the top.</param>
/// <param name="Problem">Why this folder (or a file in it) cannot be chosen; null when it can.</param>
/// <param name="Truncated">More entries exist than are listed.</param>
public sealed record BrowseResult(string Path, string? Parent, string? Problem, List<BrowseEntry> Entries, bool Truncated);

/// <summary>
/// Names of folders and files on this server, for the path fields of the console. Never file contents. Operators get
/// exactly what they may enter as a website folder: local drives without the protected folders.
/// </summary>
internal static class FileBrowserEndpoints
{
    internal const int MaxEntries = 2000;
    /// <summary>A share that does not answer blocks for the SMB timeout; the request does not.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static void Map(IEndpointRouteBuilder app)
    {
        // POST, although it changes nothing: opening a UNC path makes this server sign in to another computer, so the
        // request needs the CSRF header. That is also why only administrators may open one.
        app.MapPost("/api/files/browse", async (BrowseInput input, AppPaths paths, HttpContext http, CancellationToken ct) =>
        {
            var isAdmin = await EndpointSecurity.IsAdminAsync(http);
            if (!isAdmin && !input.Website) return EndpointSecurity.Forbidden("Only administrators can browse every folder on this server.");

            var path = input.Path?.Trim() ?? "";
            if (path.Length == 2 && path[1] == ':' && char.IsAsciiLetter(path[0])) path += '\\';
            if (path.Length > 0)
            {
                if (PathGuard.FormProblem(path) is { } form) return ApiResults.BadRequest(char.ToUpperInvariant(form[0]) + form[1..]);
                if (!isAdmin && (PathGuard.IsUnc(path) || PathGuard.IsNetworkDrive(path))) return EndpointSecurity.Forbidden("Only administrators can browse a network share (UNC path).");
            }
            var rules = input.Website ? new WebsiteRules(paths, EndpointSecurity.CertificateStore(http), isAdmin, EndpointSecurity.SharedStorage(http)) : null;
            try
            {
                return await Task.Run(() => List(path, input, rules, isAdmin), ct).WaitAsync(Timeout, ct);
            }
            catch (TimeoutException)
            {
                return ApiResults.Failed("Folder not available", $"{path} did not answer within {Timeout.TotalSeconds:0} seconds. Check that the computer is reachable.");
            }
            catch (UnauthorizedAccessException)
            {
                return ApiResults.Failed("Folder not available", $"Windows denied access to {path}. The service runs as LocalSystem; a share must allow this computer's account.");
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                return ApiResults.Failed("Folder not available", ex.Message);
            }
        }).RequireAuthorization(Policies.Operator);
    }

    private sealed record WebsiteRules(AppPaths Paths, string Store, bool IsAdmin, string? Shared)
    {
        public string? Problem(string folder) => PathGuard.CheckStaticRoot(folder, Paths, Store, IsAdmin, Shared)?.Message;
        /// <summary>May be opened, although perhaps not chosen.</summary>
        public Func<string, bool> Open { get; } = PathGuard.StaticRootBrowsing(Paths, Store, IsAdmin, Shared);
    }

    private static IResult List(string path, BrowseInput input, WebsiteRules? rules, bool isAdmin)
    {
        if (path.Length == 0) return Results.Ok(Drives(isAdmin));

        path = System.IO.Path.GetFullPath(path);
        // Before anything is looked up: the answer must not tell what exists inside a protected folder.
        if (rules?.Problem(path) is { } refused && !rules.Open(path)) return ApiResults.BadRequest(refused);
        if (File.Exists(path)) path = System.IO.Path.GetDirectoryName(path) ?? path;
        if (input.Nearest)
            while (!Directory.Exists(path))
            {
                if (System.IO.Path.GetDirectoryName(path) is not { Length: > 0 } up) return Results.Ok(Drives(isAdmin));
                path = up;
            }
        var problem = rules?.Problem(path);
        if (problem is not null && !rules!.Open(path)) return ApiResults.BadRequest(problem);
        if (!Directory.Exists(path)) return ApiResults.Failed("Folder not available", $"{path} was not found on this server." + (input.Extensions is null ? " If you will create it later, select Cancel and type the path in the field." : ""));

        var files = input.Extensions?.OfType<string>().Select(e => e.ToLowerInvariant()).ToHashSet();
        var entries = new List<BrowseEntry>();
        var truncated = false;
        foreach (var e in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }))
        {
            // What Explorer hides as "protected operating system files" ($Recycle.Bin, old junctions); ProgramData is only hidden.
            if (e.Attributes.HasFlag(FileAttributes.Hidden | FileAttributes.System)) continue;
            var folder = e.Attributes.HasFlag(FileAttributes.Directory);
            if (!folder && (files is null || problem is not null || (files.Count > 0 && !files.Contains(e.Extension.ToLowerInvariant())))) continue;
            // Inside a folder that may be served only a link can lead to a protected one.
            if (folder && rules is not null && (problem is not null || e.Attributes.HasFlag(FileAttributes.ReparsePoint)) && !rules.Open(e.FullName)) continue;
            if (entries.Count == MaxEntries) { truncated = true; break; }
            entries.Add(new BrowseEntry(e.Name, e.FullName, folder));
        }
        return Results.Ok(new BrowseResult(path, System.IO.Path.GetDirectoryName(path) ?? "", problem,
            entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList(), truncated));
    }

    private static BrowseResult Drives(bool isAdmin)
    {
        var drives = new List<BrowseEntry>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!isAdmin && d.DriveType == DriveType.Network) continue;
                if (!d.IsReady) continue;
                drives.Add(new BrowseEntry(string.IsNullOrWhiteSpace(d.VolumeLabel) || d.VolumeLabel == d.Name ? d.Name : $"{d.Name} ({d.VolumeLabel})", d.Name, true));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // removed or locked meanwhile
        }
        return new BrowseResult("", null, "Choose a drive first.", drives, false);
    }
}
