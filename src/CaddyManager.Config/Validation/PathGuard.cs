using System.Text.RegularExpressions;
using CaddyManager.Core;

namespace CaddyManager.Config.Validation;

/// <summary>A rejected path: 400 (not allowed for anyone) or 403 (administrators only).</summary>
public sealed record PathProblem(int Status, string Message);

/// <summary>
/// Guards file system paths an operator/administrator can make Caddy (running as LocalSystem) read: static site roots
/// and certificate files referenced by path. Paths are compared lexically in canonical form (Windows and Unix syntax
/// are understood on every OS, but Windows itself accepts no path without a drive) and again after resolving symbolic links / junctions on the local machine.
/// </summary>
public static partial class PathGuard
{
    public static readonly string[] CertificateFileExtensions = [".pem", ".crt", ".cer", ".key"];
    public static readonly string[] PfxFileExtensions = [".pfx", ".p12"];

    [GeneratedRegex(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex DriveRegex();

    [GeneratedRegex(@"~\d", RegexOptions.CultureInvariant)]
    private static partial Regex ShortNameRegex();

    private enum Style { Windows, Unc, Unix }

    private sealed record Canon(Style Style, string Value, int Depth, string? UncShare);

    // ------------------------------------------------------------------ static roots

    /// <summary>
    /// Static site root: never the data folder, Caddy storage, the certificate store, the program folder, %WINDIR%,
    /// %ProgramFiles% (or a folder inside or above any of them) nor a drive root — 400 for everyone. UNC paths are
    /// reserved for administrators (403 for operators); administrative shares (C$) are refused for everyone.
    /// </summary>
    public static PathProblem? CheckStaticRoot(string? root, AppPaths paths, string certificateStore, bool isAdmin, string? sharedStorage = null)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (!TryCanonical(root, out var canon, out var error)) return new PathProblem(400, $"Root folder: {error}");
        if (HasPlaceholder(root))
            return new PathProblem(400, $"The root folder '{root.Trim()}' contains '{{'. Caddy would replace it with other text for each request, so the folder cannot be checked; enter the folder itself.");
        if (canon.Depth == 0)
            return new PathProblem(400, $"The root folder '{root.Trim()}' is a drive root. Serving a whole drive would expose every file on it; choose a dedicated folder such as D:\\www\\example.");
        if (canon.Style == Style.Unc && canon.UncShare is { } share && share.EndsWith('$'))
            return new PathProblem(400, $"The root folder '{root.Trim()}' is on the administrative share '{share}'. Use a dedicated share for web content.");

        // Also for UNC roots: the shared storage folder and the certificate store are often on a share.
        var place = Locate(root, contactShares: isAdmin);
        foreach (var (dir, label) in ProtectedFolders(paths, certificateStore, sharedStorage))
        {
            var relation = Relation(place.Forms, Locate(dir, contactShares: isAdmin).Forms);
            if (relation is null) continue;
            return new PathProblem(400,
                $"The root folder '{root.Trim()}' is {relation} {label} ({dir}). Serving it would expose files the web server must never publish; choose a dedicated folder such as D:\\www\\example.");
        }
        // Also when a link on a local drive leads to the share.
        if (!isAdmin && place.OnShare)
            return new PathProblem(403, "Only administrators can serve a static site from a network share (UNC path).");
        if (place.Unclear)
            return new PathProblem(400, $"The root folder '{root.Trim()}' is or passes through a link whose target cannot be checked. Enter the folder the link leads to.");
        return null;
    }

    /// <summary>
    /// Which folders a file picker may open on the way to a static site root: every one <see cref="CheckStaticRoot"/>
    /// accepts, plus those it only refuses for being a drive root or containing a protected folder. Protected folders stay
    /// closed. The protected folders are looked up once and no share is contacted, so the result is cheap to ask for each
    /// folder of a listing; a folder that is opened or chosen still goes through <see cref="CheckStaticRoot"/>.
    /// </summary>
    public static Func<string, bool> StaticRootBrowsing(AppPaths paths, string certificateStore, bool isAdmin, string? sharedStorage = null)
    {
        var protectedForms = ProtectedFolders(paths, certificateStore, sharedStorage).Select(p => p.Dir)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(d => Locate(d, contactShares: false).Forms).ToList();
        return folder =>
        {
            if (!TryCanonical(folder, out _, out _) || HasPlaceholder(folder)) return false;
            var place = Locate(folder, contactShares: false);
            if (place.OnShare ? !isAdmin : place.Unclear) return false;
            if (place.Forms.Any(f => f.UncShare?.EndsWith('$') == true)) return false;
            return protectedForms.All(p => Relation(place.Forms, p) is null or "a parent of");
        };
    }

    /// <summary>Why a path cannot be used at all (relative, '..', device path, short name, ...); null when its form is fine.</summary>
    public static string? FormProblem(string path) => TryCanonical(path, out _, out var error) ? null : error;

    /// <summary>Windows takes any two leading slashes for a UNC path, also "/\".</summary>
    public static bool IsUnc(string path) => path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/';

    /// <summary>Caddy expands {placeholders} in a root when a request arrives, also those a visitor controls.</summary>
    private static bool HasPlaceholder(string path) => path.Contains('{');

    /// <summary>A drive letter that stands for a share. Answered from the drive table, without contacting the share.</summary>
    public static bool IsNetworkDrive(string path)
    {
        if (!OperatingSystem.IsWindows() || !DriveRegex().IsMatch(path)) return false;
        return new DriveInfo(path[..1]).DriveType == DriveType.Network;
    }

    private static IEnumerable<(string Dir, string Label)> ProtectedFolders(AppPaths paths, string certificateStore, string? sharedStorage = null)
    {
        yield return (paths.DataDir, "the Caddy Proxy Manager data folder");
        yield return (paths.CaddyStorageDir, "Caddy's storage folder (certificates and keys)");
        if (!string.IsNullOrWhiteSpace(certificateStore)) yield return (certificateStore, "the certificate store");
        if (!string.IsNullOrWhiteSpace(sharedStorage)) yield return (sharedStorage, "the shared Caddy storage folder (certificates and keys)");
        if (!string.IsNullOrWhiteSpace(paths.InstallDir)) yield return (paths.InstallDir, "the Caddy Proxy Manager program folder");

        var windows = new List<string?>
        {
            Environment.GetEnvironmentVariable("WINDIR"),
            Environment.GetEnvironmentVariable("SystemRoot"),
            SafeFolder(Environment.SpecialFolder.Windows),
            @"C:\Windows",
        };
        foreach (var w in windows.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return (w!, "the Windows folder");

        var programFiles = new List<string?>
        {
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramW6432"),
            SafeFolder(Environment.SpecialFolder.ProgramFiles),
            SafeFolder(Environment.SpecialFolder.ProgramFilesX86),
            @"C:\Program Files",
            @"C:\Program Files (x86)",
        };
        foreach (var p in programFiles.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return (p!, "the Program Files folder");
    }

    private static string? SafeFolder(Environment.SpecialFolder f)
    {
        try
        {
            var v = Environment.GetFolderPath(f);
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>"the same as" / "inside" / "a parent of" when the two folders overlap (lexically or after resolving links).</summary>
    private static string? Relation(string candidate, string protectedDir) =>
        Relation(Locate(candidate, contactShares: true).Forms, Locate(protectedDir, contactShares: true).Forms);

    private static string? Relation(List<Canon> candidates, List<Canon> protects)
    {
        foreach (var c in candidates)
        {
            foreach (var p in protects)
            {
                if (c.Style != p.Style) continue;
                if (c.Value == p.Value) return "the same as";
                if (IsWithin(c, p)) return "inside";
                if (IsWithin(p, c)) return "a parent of";
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ certificate files

    /// <summary>
    /// A certificate/key/PFX file referenced by path: absolute, one of the allowed extensions, and never inside the
    /// data folder except the configured certificate store. Returns an error message or null.
    /// </summary>
    public static string? CheckCertificateFile(string? path, string what, IReadOnlyCollection<string> allowedExtensions, AppPaths paths, string certificateStore)
    {
        if (string.IsNullOrWhiteSpace(path)) return $"The {what} path is required.";
        if (!TryCanonical(path, out var canon, out var error)) return $"The {what} path is not accepted: {error}";
        if (canon.Depth == 0) return $"The {what} path must point at a file.";
        var name = path.Trim().Replace('\\', '/');
        var ext = Path.GetExtension(name[(name.LastIndexOf('/') + 1)..]).ToLowerInvariant();
        if (!allowedExtensions.Contains(ext))
            return $"The {what} file must have one of these extensions: {string.Join(" ", allowedExtensions)}.";
        if (canon.Style == Style.Unc) return null;

        var inData = Relation(path, paths.DataDir) is "inside" or "the same as";
        var inStore = !string.IsNullOrWhiteSpace(certificateStore) && Relation(path, certificateStore) is "inside";
        if (inData && !inStore)
            return $"The {what} file is inside the Caddy Proxy Manager data folder ({paths.DataDir}). Only files in the certificate store may be referenced there.";
        return null;
    }

    // ------------------------------------------------------------------ canonical forms

    /// <summary>Where a path leads.</summary>
    /// <param name="Forms">Its canonical forms: as typed, and after following links.</param>
    /// <param name="OnShare">It is a UNC path, or a link leads to one.</param>
    /// <param name="Unclear">A link was followed, but where it ends is not known. Forms then says too little to allow anything.</param>
    private sealed record Place(List<Canon> Forms, bool OnShare, bool Unclear);

    /// <param name="contactShares">
    /// False: a link to a share is recognised by its text alone. Following it would make this server sign in to another
    /// computer, which only an administrator may cause.
    /// </param>
    private static Place Locate(string path, bool contactShares)
    {
        path = path.Trim();
        // Only a protected folder from the settings can still have this form: a path to check was refused before.
        if (IsDriveless(path)) path = Path.GetFullPath(path);
        var forms = new List<Canon>();
        bool Add(string? p)
        {
            if (p is null || !TryCanonical(p, out var canon, out _)) return false;
            if (!forms.Contains(canon)) forms.Add(canon);
            return true;
        }
        // UNC paths are compared lexically only: probing a share for links can block for the SMB timeout when it is
        // unreachable, and this also runs during config generation.
        if (Add(path) && forms[0].Style == Style.Unc) return new Place(forms, true, false);

        var networkDrive = IsNetworkDrive(path);
        if (networkDrive && !contactShares) return new Place(forms, true, false);

        var walk = WalkLinks(path);
        if (!walk.Followed) return new Place(forms, networkDrive, false);
        var known = Add(walk.Path) && !walk.Mounted;
        // The system's own answer as well: it has the long name of C:\PROGRA~1 and the drive letter of a mounted disk.
        if (!walk.OnShare || contactShares) known |= Add(FinalPath(path));
        return new Place(forms, walk.OnShare || networkDrive, !known);
    }

    /// <summary>"/folder" on Windows: a folder on whatever drive the reading process is on.</summary>
    private static bool IsDriveless(string path) => OperatingSystem.IsWindows() && path.StartsWith('/') && !IsUnc(path);

    private static bool IsWithin(Canon child, Canon parent)
    {
        if (child.Style != parent.Style || child.Depth <= parent.Depth) return false;
        var sep = parent.Style == Style.Unix ? '/' : '\\';
        var prefix = parent.Value.EndsWith(sep) ? parent.Value : parent.Value + sep;
        return child.Value.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>Lexical canonical form (lower case, one separator style, no '.' segments). Rejects '..', device paths, streams and 8.3 names.</summary>
    private static bool TryCanonical(string raw, out Canon canon, out string? error)
    {
        canon = new Canon(Style.Unix, "", 0, null);
        error = null;
        var p = raw.Trim();
        if (p.Length == 0) { error = "the path is empty."; return false; }
        if (p.Any(char.IsControl)) { error = "the path contains control characters."; return false; }
        var prefixed = p.Replace('/', '\\');
        if (prefixed.StartsWith(@"\\?\", StringComparison.Ordinal) || prefixed.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            prefixed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            error = @"device paths (\\?\ or \\.\) are not supported; use a normal drive letter or UNC path.";
            return false;
        }

        Style style;
        string prefix;
        string rest;
        string? share = null;
        if (IsUnc(p))
        {
            style = Style.Unc;
            var parts = p[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) { error = @"a UNC path needs a server and a share (\\server\share\folder)."; return false; }
            share = parts[1];
            prefix = @"\\" + parts[0].ToLowerInvariant() + @"\" + parts[1].ToLowerInvariant();
            rest = string.Join('\\', parts.Skip(2));
        }
        else if (DriveRegex().IsMatch(p))
        {
            style = Style.Windows;
            prefix = char.ToLowerInvariant(p[0]) + @":\";
            rest = p[3..];
        }
        else if (p.StartsWith('/') && !IsDriveless(p))
        {
            style = Style.Unix;
            prefix = "/";
            rest = p[1..];
        }
        else
        {
            error = "the path must be absolute (e.g. D:\\www\\site or \\\\server\\share\\site).";
            return false;
        }

        var segments = new List<string>();
        foreach (var rawSeg in rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = rawSeg;
            if (seg == ".") continue;
            if (seg == "..") { error = "'..' segments are not allowed."; return false; }
            if (style != Style.Unix)
            {
                if (seg.Contains(':')) { error = "':' is only allowed after the drive letter (alternate data streams are not supported)."; return false; }
                if (ShortNameRegex().IsMatch(seg)) { error = "8.3 short names (e.g. PROGRA~1) are not accepted; use the full folder name."; return false; }
                // Windows ignores trailing dots and spaces ("Windows." is "Windows").
                seg = seg.TrimEnd('.', ' ');
                if (seg.Length == 0) { error = "segments consisting only of dots or spaces are not allowed."; return false; }
            }
            segments.Add(seg.ToLowerInvariant());
        }

        var sep = style == Style.Unix ? "/" : "\\";
        var value = style switch
        {
            Style.Unc => segments.Count == 0 ? prefix : prefix + sep + string.Join(sep, segments),
            _ => prefix + string.Join(sep, segments),
        };
        var depth = style == Style.Unc ? segments.Count + 1 : segments.Count;
        canon = new Canon(style, value, depth, share);
        return true;
    }

    /// <param name="Path">Where the walk ended; null when it could not go on.</param>
    /// <param name="Followed">A link or a mounted disk was met.</param>
    /// <param name="Mounted">A disk mounted in a folder was met: the same folder may also have a drive letter.</param>
    private sealed record Walk(string? Path, bool Followed, bool OnShare, bool Mounted);

    /// <summary>
    /// Follows symbolic links / junctions along a local path by the text stored in them, also those a link's own target
    /// passes through. A link to a share ends the walk, so the share is not contacted.
    /// </summary>
    private static Walk WalkLinks(string native)
    {
        var links = 0;
        var mounted = false;
        try
        {
            if (!Path.IsPathFullyQualified(native)) return new Walk(null, false, false, false);
            var (current, rest) = Split(Path.GetFullPath(native));
            while (rest.TryPop(out var name))
            {
                var next = Path.Combine(current, name);
                var info = Existing(next);
                if (info.LinkTarget is not { } target)
                {
                    if (!info.Exists) return new Walk(Path.Combine([next, .. rest]), links > 0 || mounted, false, mounted);
                    current = next;
                    continue;
                }
                if (target.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) || target.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                {
                    mounted = true;
                    current = next;
                    continue;
                }
                if (++links > 63) return new Walk(null, true, false, mounted); // more than Windows follows: a loop
                if (target.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) target = @"\\" + target[8..];
                if (IsUnc(target)) return new Walk(Path.Combine([target, .. rest]), true, true, mounted);
                (current, var inTarget) = Split(Path.GetFullPath(target, current));
                foreach (var part in inTarget.Reverse()) rest.Push(part);
            }
            return new Walk(current, links > 0 || mounted, false, mounted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Walk(null, links > 0 || mounted, false, mounted);
        }

        static (string Root, Stack<string> Parts) Split(string full)
        {
            var root = Path.GetPathRoot(full)!;
            return (root, new(full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse()));
        }
    }

    private static FileSystemInfo Existing(string path) => new DirectoryInfo(path) is { Exists: true } dir ? dir : new FileInfo(path);

    /// <summary>
    /// The path the operating system itself ends at, with long names; contacts a share when a link leads to one. Null when
    /// the path is not native to this OS or cannot be inspected.
    /// </summary>
    private static string? FinalPath(string native)
    {
        try
        {
            if (!Path.IsPathFullyQualified(native)) return null;
            var full = Path.GetFullPath(native);
            var current = Path.GetPathRoot(full)!;
            var parts = full[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                var next = Path.Combine(current, parts[i]);
                var info = Existing(next);
                if (!info.Exists) return Path.Combine([next, .. parts.Skip(i + 1)]);
                current = info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? target.FullName : next;
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
