using System.Net;
using System.Text.Json.Nodes;
using CaddyManager.Config.Endpoints;

namespace CaddyManager.Config.Tests;

/// <summary>POST /api/files/browse: what the Browse buttons may show, and to whom.</summary>
public sealed class FileBrowserTests
{
    private static async Task<(HttpStatusCode Status, JsonObject Body)> Browse(ApiHost api, string role, string? path, bool website = false, string[]? extensions = null, bool nearest = false)
    {
        var r = await api.SendAsync(HttpMethod.Post, "/api/files/browse", new { path, website, extensions, nearest }, role);
        var text = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    private static string[] Names(JsonObject b) => b["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToArray();
    private static string Detail(JsonObject b) => b["detail"]!.GetValue<string>();

    private static string Site(ApiHost api)
    {
        var root = api.Env.WebRoot("browse");
        Directory.CreateDirectory(Path.Combine(root, "zeta"));
        Directory.CreateDirectory(Path.Combine(root, "Alpha"));
        foreach (var f in new[] { "b.PEM", "a.key", "index.html" }) File.WriteAllText(Path.Combine(root, f), "secret content");
        return root;
    }

    [Fact]
    public async Task Lists_folders_first_and_only_the_files_asked_for()
    {
        await using var api = ApiHost.Start();
        var root = Site(api);

        var (status, folders) = await Browse(api, "admin", root);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Alpha", "zeta"], Names(folders));
        Assert.Equal(root, folders["path"]!.GetValue<string>());
        Assert.Equal(Path.GetDirectoryName(root), folders["parent"]!.GetValue<string>());
        Assert.Null(folders["problem"]);
        Assert.Equal(Path.Combine(root, "Alpha"), folders["entries"]![0]!["path"]!.GetValue<string>());

        Assert.Equal(["Alpha", "zeta", "a.key", "b.PEM"], Names((await Browse(api, "admin", root, extensions: [".pem", ".key"])).Body));
        var all = (await Browse(api, "admin", root, extensions: [])).Body;
        Assert.Equal(["Alpha", "zeta", "a.key", "b.PEM", "index.html"], Names(all));
        Assert.DoesNotContain("secret content", all.ToJsonString());
        var odd = await api.SendAsync(HttpMethod.Post, "/api/files/browse", new { path = root, extensions = new string?[] { null, ".key" } });
        Assert.Equal(HttpStatusCode.OK, odd.StatusCode);
    }

    [Fact]
    public async Task Opens_on_the_folder_of_a_file_and_on_the_nearest_folder_that_exists()
    {
        await using var api = ApiHost.Start();
        var root = Site(api);
        Assert.Equal(root, (await Browse(api, "admin", Path.Combine(root, "a.key"), extensions: [])).Body["path"]!.GetValue<string>());
        var gone = Path.Combine(root, "gone", "deeper");
        Assert.Equal(root, (await Browse(api, "admin", gone, nearest: true)).Body["path"]!.GetValue<string>());
        var (status, body) = await Browse(api, "admin", gone);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("was not found", Detail(body));
    }

    [Fact]
    public async Task No_path_lists_the_drives()
    {
        await using var api = ApiHost.Start();
        var (status, body) = await Browse(api, "operator", null, website: true);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(body["entries"]!.AsArray(), e => e!["path"]!.GetValue<string>() == Path.GetPathRoot(api.Env.Dir));
        Assert.NotNull(body["problem"]); // a drive list is not a choice
        Assert.Null(body["parent"]);
    }

    [Fact]
    public async Task Viewers_get_nothing_and_operators_only_website_folders()
    {
        await using var api = ApiHost.Start();
        var root = Site(api);
        Assert.Equal(HttpStatusCode.Forbidden, (await Browse(api, "viewer", root, website: true)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Browse(api, "operator", root)).Status);
        Assert.Equal(["Alpha", "zeta", "index.html"], Names((await Browse(api, "operator", root, website: true, extensions: [".html"])).Body));

        var (status, body) = await Browse(api, "operator", @"\\fileserver\web", website: true);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("network share", Detail(body));
        Assert.Equal(HttpStatusCode.Forbidden, (await Browse(api, "operator", "//fileserver/web", website: true)).Status);
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("admin")]
    public async Task Protected_folders_are_neither_shown_nor_opened_for_a_website(string role)
    {
        await using var api = ApiHost.Start();
        var data = api.Env.Paths.DataDir;
        var secret = Path.Combine(data, "present.html");
        File.WriteAllText(secret, "x");

        // The folder above can be passed through, but not chosen, and does not show the data folder or its own files.
        var above = (await Browse(api, role, Path.GetDirectoryName(data), website: true, extensions: [])).Body;
        Assert.Contains("a parent of", above["problem"]!.GetValue<string>());
        Assert.DoesNotContain(Path.GetFileName(data), Names(above));
        Assert.All(above["entries"]!.AsArray(), e => Assert.True(e!["folder"]!.GetValue<bool>()));

        // Inside: refused in the same words whether or not the file exists.
        var (status, existing) = await Browse(api, role, secret, website: true, extensions: []);
        var (_, missing) = await Browse(api, role, Path.Combine(data, "missing.html"), website: true, extensions: [], nearest: true);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(Detail(existing).Replace("present", "X"), Detail(missing).Replace("missing", "X"));
    }

    [Fact]
    public async Task Administrators_can_open_the_data_folder_for_other_fields()
    {
        await using var api = ApiHost.Start();
        var (status, body) = await Browse(api, "admin", api.Env.Paths.DataDir);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(body["problem"]);
        Assert.NotEmpty(Names(body));
    }

    [Fact]
    public async Task A_link_into_a_protected_folder_is_not_offered()
    {
        if (OperatingSystem.IsWindows()) return; // creating symlinks needs a privilege on Windows
        await using var api = ApiHost.Start();
        var root = Site(api);
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), api.Env.Paths.DataDir);
        Directory.CreateSymbolicLink(Path.Combine(root, "fine"), Path.Combine(root, "zeta"));
        Assert.Equal(["Alpha", "fine", "zeta"], Names((await Browse(api, "operator", root, website: true)).Body));
        Assert.Equal(HttpStatusCode.BadRequest, (await Browse(api, "operator", Path.Combine(root, "link"), website: true)).Status);
    }

    /// <summary>
    /// A link whose target passes through another link ends in the data folder, and a link leads to a share. Neither may be
    /// shown to or opened by an operator, nor be saved as a root; the share must not even be contacted to find out.
    /// </summary>
    [Fact]
    public async Task Links_through_links_and_links_to_shares_stay_closed_for_operators()
    {
        if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess) return; // symlinks need a privilege; CI has it
        await using var api = ApiHost.Start();
        var root = Site(api);
        Directory.CreateSymbolicLink(Path.Combine(root, "Alpha", "mid"), api.Env.Paths.DataDir);
        Directory.CreateSymbolicLink(Path.Combine(root, "chain"), Path.Combine(root, "Alpha", "mid", "logs"));
        Directory.CreateSymbolicLink(Path.Combine(root, "share"), @"\\cpm-no-such-server.invalid\web");
        Directory.CreateSymbolicLink(Path.Combine(root, "loop"), Path.Combine(root, "loop"));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var names = Names((await Browse(api, "operator", root, website: true)).Body);
        Assert.DoesNotContain("chain", names);
        Assert.DoesNotContain("share", names);
        foreach (var link in new[] { "chain", "share", Path.Combine("share", "deeper") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Browse(api, "operator", Path.Combine(root, link), website: true)).Status);
            var save = await api.SendAsync(HttpMethod.Post, "/api/hosts", new { kind = "static", domains = new[] { "x.example.com" }, tls = "none", rootPath = Path.Combine(root, link) }, "operator");
            Assert.True(save.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden, $"{link}: {save.StatusCode}");
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}: was the share contacted?");
    }

    private static async Task<(int Browse, int Save, string Why)> Try(ApiHost api, string role, string path)
    {
        var (status, body) = await Browse(api, role, path, website: true);
        var save = await api.SendAsync(HttpMethod.Post, "/api/hosts",
            new { kind = "static", domains = new[] { Guid.NewGuid().ToString("N") + ".example.com" }, tls = "none", rootPath = path }, role);
        return ((int)status, (int)save.StatusCode, body["detail"]?.GetValue<string>() ?? "");
    }

    /// <summary>A link that cannot be followed to a comparable end must close the folder, not fall back to the typed path.</summary>
    [Theory]
    [InlineData(@"\\cpm-no-such-server.invalid\web\SITES~1")]
    [InlineData(@"\\cpm-no-such-server.invalid\web\..\web")]
    [InlineData(@"\\.\UNC\cpm-no-such-server.invalid\web")]
    public async Task Links_with_an_odd_target_are_refused_for_operators(string target)
    {
        if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess) return; // symlinks need a privilege; CI has it
        await using var api = ApiHost.Start();
        var link = Path.Combine(api.Env.WebRoot("odd"), "link");
        Directory.CreateSymbolicLink(link, target);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (browse, save, _) = await Try(api, "operator", link);
        Assert.Equal(400, browse);
        Assert.True(save is 400 or 403, $"save: {save}");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}: was the share contacted?");
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("admin")]
    public async Task Long_chains_and_loops_of_links_are_refused(string role)
    {
        if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess) return; // symlinks need a privilege; CI has it
        await using var api = ApiHost.Start();
        var root = api.Env.WebRoot("chain");
        var previous = api.Env.Paths.DataDir;
        for (var i = 0; i < 80; i++)
        {
            var link = Path.Combine(root, "c" + i);
            Directory.CreateSymbolicLink(link, previous);
            previous = link;
            if (i is 0 or 38 or 44 or 79) Assert.Equal((400, 400), ((await Try(api, role, link)).Browse, (await Try(api, role, link)).Save));
        }
        var loop = Path.Combine(root, "loop");
        Directory.CreateSymbolicLink(loop, loop);
        var (browse, save, why) = await Try(api, role, loop);
        Assert.Equal((400, 400), (browse, save));
        Assert.Contains("cannot be checked", why);
    }

    /// <summary>A share that answers: this computer's own C$. Operators stay out, administrators may use the link.</summary>
    [Fact]
    public async Task Windows_link_to_a_live_share_is_for_administrators()
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess || Environment.GetEnvironmentVariable("CI") is null) return; // needs C$ of this computer: CI only
        await using var api = ApiHost.Start();
        var root = api.Env.WebRoot("live");
        var folder = Path.Combine(root, "content");
        Directory.CreateDirectory(Path.Combine(folder, "css"));
        var share = $@"\\localhost\{folder[0]}$\{folder[3..]}";
        Assert.True(Directory.Exists(share), $"{share} does not answer");
        var link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, share);

        var (browse, save, why) = await Try(api, "operator", link);
        Assert.True(browse == 400 && save is 400 or 403, $"operator: {browse} {save}");
        (browse, save, why) = await Try(api, "admin", link);
        Assert.True((browse, save) == (200, 200), $"admin: {browse} {save} {why}");
        Assert.Equal(["css"], Names((await Browse(api, "admin", link, website: true)).Body));
    }

    /// <summary>Only Windows knows where these end: the text in the link is a short name, or names a disk instead of a folder.</summary>
    [Fact]
    public async Task Windows_short_names_and_mounted_disks_do_not_hide_a_protected_folder()
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess || Environment.GetEnvironmentVariable("CI") is null) return; // mounts a disk: CI only
        await using var api = ApiHost.Start();
        var root = api.Env.WebRoot("win");
        static void Run(string file, string args)
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, $"{file} {args}: {output}");
        }

        // A junction to a short name of Program Files, and one to an ordinary folder, which stays allowed.
        Assert.True(Directory.Exists(@"C:\PROGRA~1"), "this runner has no short names");
        Run("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "short")}\" \"C:\\PROGRA~1\\Common Files\"");
        Directory.CreateDirectory(Path.Combine(root, "plain"));
        Run("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "fine")}\" \"{Path.Combine(root, "plain")}\"");
        var (browse, save, why) = await Try(api, "operator", Path.Combine(root, "short"));
        Assert.Equal((400, 400), (browse, save));
        Assert.Contains("Program Files", why);
        Assert.Equal((200, 200), ((await Try(api, "operator", Path.Combine(root, "fine"))).Browse, (await Try(api, "operator", Path.Combine(root, "fine"))).Save));

        // The disk of the data folder, mounted a second time in an ordinary folder.
        var data = api.Env.Paths.DataDir;
        var mount = Path.Combine(root, "mount");
        Directory.CreateDirectory(mount);
        using var volume = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mountvol.exe", $"{Path.GetPathRoot(data)} /L") { UseShellExecute = false, RedirectStandardOutput = true })!;
        var name = (await volume.StandardOutput.ReadToEndAsync()).Trim();
        Run("mountvol.exe", $"\"{mount}\" {name}");
        try
        {
            var inside = Path.Combine(mount, Path.GetRelativePath(Path.GetPathRoot(data)!, data));
            Assert.True(Directory.Exists(inside));
            (browse, save, why) = await Try(api, "operator", inside);
            Assert.Equal((400, 400), (browse, save));
            Assert.Contains("data folder", why);
            Assert.DoesNotContain(Path.GetFileName(data), Names((await Browse(api, "operator", Path.GetDirectoryName(inside), website: true)).Body));
        }
        finally
        {
            Run("mountvol.exe", $"\"{mount}\" /D");
        }
    }

    [Fact]
    public async Task Many_folders_beside_a_protected_one_are_listed_quickly()
    {
        await using var api = ApiHost.Start();
        var root = api.Env.WebRoot("many");
        var settings = api.Store.GetSettings<CaddyManager.Core.Models.CaddySettings>();
        settings.CertificateStorePath = Path.Combine(root, "certs");
        api.Store.SaveSettings(settings);
        Directory.CreateDirectory(settings.CertificateStorePath);
        for (var i = 0; i < 1500; i++) Directory.CreateDirectory(Path.Combine(root, "customer" + i));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var names = Names((await Browse(api, "operator", root, website: true)).Body);
        Assert.Equal(1500, names.Length); // without the store
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
    }

    [Theory]
    [InlineData(@"/\fileserver\web")]
    [InlineData(@"\/fileserver\web")]
    public async Task Mixed_slashes_are_a_share_too(string path)
    {
        await using var api = ApiHost.Start();
        Assert.Equal(HttpStatusCode.Forbidden, (await Browse(api, "operator", path, website: true)).Status);
        var save = await api.SendAsync(HttpMethod.Post, "/api/hosts", new { kind = "static", domains = new[] { "x.example.com" }, tls = "none", rootPath = path }, "operator");
        Assert.True(save.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData(@"/\?\C:\Windows")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData(@"\\fileserver")]
    [InlineData(@"C:\www\..\Windows")]
    public async Task Malformed_paths_are_refused(string path)
    {
        await using var api = ApiHost.Start();
        Assert.Equal(HttpStatusCode.BadRequest, (await Browse(api, "admin", path)).Status);
    }

    [Fact]
    public async Task A_huge_folder_is_cut_off_and_says_so()
    {
        await using var api = ApiHost.Start();
        var root = api.Env.WebRoot("huge");
        for (var i = 0; i <= FileBrowserEndpoints.MaxEntries; i++) File.WriteAllText(Path.Combine(root, $"{i}.txt"), "");
        var body = (await Browse(api, "admin", root, extensions: [])).Body;
        Assert.True(body["truncated"]!.GetValue<bool>());
        Assert.Equal(FileBrowserEndpoints.MaxEntries, Names(body).Length);
    }

    [Fact]
    public async Task Windows_drives_and_system_folders()
    {
        if (!OperatingSystem.IsWindows()) return; // needs a real Windows drive
        await using var api = ApiHost.Start();
        var website = (await Browse(api, "operator", "C:", website: true)).Body;
        Assert.Equal(@"C:\", website["path"]!.GetValue<string>());
        Assert.Equal("", website["parent"]!.GetValue<string>());
        Assert.Contains("drive root", website["problem"]!.GetValue<string>());
        Assert.Contains("Users", Names(website));
        foreach (var hidden in new[] { "Windows", "Program Files", "Program Files (x86)", "$Recycle.Bin", "System Volume Information" })
            Assert.DoesNotContain(hidden, Names(website));
        Assert.Equal(HttpStatusCode.BadRequest, (await Browse(api, "operator", @"C:\Windows\System32", website: true)).Status);

        var admin = Names((await Browse(api, "admin", @"C:\")).Body);
        Assert.Contains("Windows", admin);
        Assert.Contains("ProgramData", admin); // hidden, but where most certificates are
        Assert.DoesNotContain("$Recycle.Bin", admin);
    }
}
