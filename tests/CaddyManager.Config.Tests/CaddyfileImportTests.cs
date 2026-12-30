using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CaddyManager.Config.Import;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Tests;

/// <summary>Caddyfile import: real Caddyfiles adapted by the real binary, mapped to drafts and committed.</summary>
public sealed class CaddyfileImportTests
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Api;

    private const string Everything = """
        {
        	email ops@example.com
        }

        app.example.com, www.app.example.com {
        	encode gzip zstd
        	header {
        		X-Frame-Options DENY
        		-Server
        		+X-Extra one
        	}
        	reverse_proxy 10.0.0.5:8080 10.0.0.6:8080 {
        		lb_policy least_conn
        		health_uri /healthz
        		health_interval 10s
        		health_timeout 2s
        		health_status 200
        		header_up Host {upstream_hostport}
        		header_up X-Real-IP {remote_host}
        	}
        	log
        }

        secure.example.com {
        	tls internal
        	reverse_proxy https://backend.internal:8443 {
        		transport http {
        			tls_insecure_skip_verify
        		}
        	}
        	handle_path /api/* {
        		reverse_proxy 10.0.0.9:9000
        	}
        	basic_auth /admin/* {
        		bob $2a$14$Zkx19XLiW6VYouLHR5NmfOFU0z2GTNmpkT/5qqR7hx4IjWJPDhjvG
        	}
        }

        http://old.example.com {
        	redir https://new.example.com{uri} permanent
        }

        static.example.com {
        	root * D:/srv/www
        	try_files {path} /index.html
        	file_server browse
        }

        maint.example.com {
        	respond "Down for maintenance" 503
        }

        custom.example.com {
        	tls /etc/ssl/custom.pem /etc/ssl/custom.key
        	reverse_proxy localhost:3000
        }

        php.example.com {
        	root * D:/srv/php
        	php_fastcgi 127.0.0.1:9000
        	file_server
        }

        :8080 {
        	respond "port only"
        }
        """;

    private const string Mixed = """
        (common) {
        	encode zstd
        }

        http://plain.example.com, plain.example.com {
        	import common
        	reverse_proxy https://intranet.corp.test {
        		lb_policy cookie
        	}
        }

        *.apps.example.com {
        	tls internal
        	handle /health {
        		respond "ok" 200
        	}
        	handle {
        		reverse_proxy 10.1.0.1:80 {
        			header_up -X-Forwarded-Host
        			header_up X-Env prod
        		}
        	}
        	redir /old /new 302
        }

        static-only.example.com {
        	respond 204
        }
        """;

    private static SiteHost Draft(CaddyfileImportResult r, string domain) => r.Drafts.Single(d => d.Domains.Contains(domain));

    private static async Task<(CaddyfileImportResult Result, JsonObject Raw)> ImportAsync(ApiHost api, string caddyfile, string role = "admin")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/config/caddyfile/import") { Content = JsonContent.Create(new { caddyfile }, options: Json) };
        req.Headers.Add("X-Test-Role", role);
        var resp = await api.Client.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, resp.StatusCode + " " + text);
        var raw = JsonNode.Parse(text)!.AsObject();
        var drafts = raw["drafts"]!.Deserialize<List<SiteHost>>(Json)!;
        var unmapped = raw["unmapped"]!.Deserialize<List<string>>(Json)!;
        var warnings = raw["warnings"]!.Deserialize<List<string>>(Json)!;
        return (new CaddyfileImportResult(drafts, unmapped, warnings), raw);
    }

    [CaddyFact]
    public async Task Import_maps_a_feature_rich_caddyfile()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var (r, _) = await ImportAsync(api, Everything);
        Assert.Equal(7, r.Drafts.Count);
        Assert.Empty(api.Store.Col<SiteHost>().FindAll()); // nothing saved

        var app = Draft(r, "app.example.com");
        Assert.Equal(HostKind.Proxy, app.Kind);
        Assert.Equal(["app.example.com", "www.app.example.com"], app.Domains);
        Assert.Equal(TlsMode.Acme, app.Tls);
        Assert.Equal(["10.0.0.5:8080", "10.0.0.6:8080"], app.Upstreams.Select(u => $"{u.Host}:{u.Port}").ToArray());
        Assert.Equal(LoadBalancingPolicy.LeastConn, app.LoadBalancing);
        Assert.True(app.HealthCheck.Enabled);
        Assert.Equal("/healthz", app.HealthCheck.Path);
        Assert.Equal(10, app.HealthCheck.IntervalSeconds);
        Assert.Equal(2, app.HealthCheck.TimeoutSeconds);
        Assert.Equal(200, app.HealthCheck.ExpectStatus);
        Assert.Equal("{upstream}", app.UpstreamHostHeader);
        Assert.Contains(app.RequestHeaders, h => h.Name == "X-Real-Ip" && h.Value == "{http.request.remote.host}");
        Assert.True(app.Compression);
        Assert.True(app.AccessLog);
        Assert.Contains(app.ResponseHeaders, h => h is { Action: HeaderAction.Set, Name: "X-Frame-Options", Value: "DENY" });
        Assert.Contains(app.ResponseHeaders, h => h is { Action: HeaderAction.Delete, Name: "Server" });
        Assert.Contains(app.ResponseHeaders, h => h is { Action: HeaderAction.Add, Name: "X-Extra", Value: "one" });
        Assert.Null(app.AdvancedRoutesJson);

        var secure = Draft(r, "secure.example.com");
        Assert.Equal(TlsMode.Internal, secure.Tls);
        Assert.Equal(UpstreamScheme.Https, secure.Upstreams.Single().Scheme);
        Assert.Equal("backend.internal", secure.Upstreams.Single().Host);
        Assert.True(secure.UpstreamTlsInsecure);
        var loc = secure.Locations.Single();
        Assert.Equal("/api", loc.Path);
        Assert.True(loc.StripPrefix);
        Assert.Equal("10.0.0.9", loc.Upstreams.Single().Host);
        Assert.Contains("\"authentication\"", secure.AdvancedRoutesJson); // basic_auth stays in force
        Assert.Contains("/admin/*", secure.AdvancedRoutesJson);
        Assert.Contains(r.Warnings, w => w.Contains("basic_auth") && w.Contains("access list"));

        var old = Draft(r, "old.example.com");
        Assert.Equal(HostKind.Redirect, old.Kind);
        Assert.Equal(TlsMode.None, old.Tls);
        Assert.Equal("https://new.example.com", old.RedirectTarget);
        Assert.True(old.PreservePath);
        Assert.Equal(301, old.RedirectCode);

        var stat = Draft(r, "static.example.com");
        Assert.Equal(HostKind.Static, stat.Kind);
        Assert.Equal("D:/srv/www", stat.RootPath);
        Assert.True(stat.Browse);
        Assert.True(stat.SpaFallback);
        Assert.Null(stat.AdvancedRoutesJson);

        var maint = Draft(r, "maint.example.com");
        Assert.Equal(HostKind.Response, maint.Kind);
        Assert.Equal(503, maint.ResponseStatus);
        Assert.Equal("Down for maintenance", maint.ResponseBody);

        var custom = Draft(r, "custom.example.com");
        Assert.Equal(TlsMode.Acme, custom.Tls);
        Assert.Contains("/etc/ssl/custom.pem", custom.Notes);
        Assert.Contains(r.Warnings, w => w.Contains("custom.example.com") && w.Contains("/etc/ssl/custom.key"));

        var php = Draft(r, "php.example.com");
        Assert.Equal(HostKind.Static, php.Kind);
        Assert.Equal("D:/srv/php", php.RootPath);
        Assert.Null(php.AdvancedRoutesJson);
        Assert.Equal("127.0.0.1:9000", Assert.Single(php.Php!.Addresses));

        Assert.Contains(r.Unmapped, u => u.Contains(":8080"));
        Assert.Contains(r.Warnings, w => w.Contains("without host names"));
        Assert.Contains(r.Warnings, w => w.Contains("ACME settings"));
    }

    [CaddyFact]
    public async Task Import_maps_the_website_directives()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var (r, _) = await ImportAsync(api, """
            php.example.com {
            	root * D:/srv/php
            	request_body {
            		max_size 10MB
            	}
            	encode {
            		gzip 6
            		zstd better
            		minimum_length 1000
            	}
            	redir /old /new 301
            	@year path_regexp y ^/([0-9]{4})/(.*)$
            	rewrite @year /index.php?y={re.y.1}
            	rewrite /a/* /b{uri}
            	uri /api/* strip_prefix /api
            	php_fastcgi 127.0.0.1:9000 127.0.0.1:9001 {
            		env FOO bar
            		dial_timeout 3s
            		capture_stderr
            		request_buffers 1MiB
            	}
            	file_server {
            		hide *.bak
            		index index.htm
            		precompressed zstd br gzip
            	}
            	handle_errors 404 410 {
            		rewrite * /404.html
            		file_server
            	}
            	handle_errors 5xx {
            		respond "Sorry {err.status_code}"
            	}
            }
            tpl.example.com {
            	root * D:/srv/t
            	templates {
            		between [[ ]]
            	}
            	file_server {
            		browse {
            			sort time desc
            			file_limit 50
            			reveal_symlinks
            		}
            	}
            	@post {
            		method POST
            		path /x
            		header X-A b
            		query k=v
            	}
            	respond @post "no" 403
            	handle_errors {
            		redir https://status.example.com
            	}
            }
            nofiles.example.com {
            	php_fastcgi 127.0.0.1:9000
            	reverse_proxy 10.0.0.1:80
            }
            """);
        var php = Draft(r, "php.example.com");
        var p = php.Php!;
        Assert.True(p is { Enabled: true, FrontController: true, LogErrors: true, RequestBuffersKb: 1024, DialTimeoutSeconds: 3, Index: null, Extensions.Count: 0 });
        Assert.Equal(["127.0.0.1:9000", "127.0.0.1:9001"], p.Addresses);
        Assert.Equal("bar", p.Env["FOO"]);
        Assert.Equal((9766, 6, "better", 1000), (php.MaxRequestBodyKb, php.CompressionOptions!.GzipLevel, php.CompressionOptions.ZstdLevel, php.CompressionOptions.MinLengthBytes));
        Assert.Equal(["zstd", "br", "gzip"], php.Files!.Precompressed);
        Assert.Equal(("index.htm", "*.bak"), (php.Files.IndexNames.Single(), php.Files.Hidden.Single()));
        // Both rewrites are one group in the Caddyfile, so they map; "uri" would run after them and stays an advanced route.
        Assert.Collection(php.UrlRules,
            x => Assert.Equal((UrlRuleAction.Redirect, "/new", 301), (x.Action, x.Target, x.StatusCode)),
            x => Assert.Equal(("^/([0-9]{4})/(.*)$", "/index.php?y={http.regexp.rule.1}"), (x.PathRegex, x.Target)),
            x => Assert.Equal(("/a/*", "/b{http.request.uri}"), (x.Paths.Single(), x.Target)));
        Assert.Contains("strip_path_prefix", php.AdvancedRoutesJson);
        Assert.Collection(php.ErrorPages,
            x => Assert.Equal(("404,410", ErrorPageKind.File, "D:/srv/php/404.html"), (x.Status, x.Kind, x.FilePath)),
            x => Assert.Equal(("5xx", ErrorPageKind.Text, "Sorry {http.error.status_code}"), (x.Status, x.Kind, x.Body)));

        var tpl = Draft(r, "tpl.example.com");
        Assert.Equal(("[[", "]]"), (tpl.Templates!.OpenDelimiter, tpl.Templates.CloseDelimiter));
        Assert.True(tpl.Files is { BrowseSort: "time", BrowseDescending: true, BrowseLimit: 50, BrowseRevealSymlinks: true });
        var rule = Assert.Single(tpl.UrlRules);
        Assert.Equal((403, "no", "b", "v"), (rule.StatusCode, rule.Body, rule.Headers["X-A"], rule.Query["k"]));
        Assert.Equal(("POST", "/x"), (rule.Methods.Single(), rule.Paths.Single()));
        Assert.Equal(("4xx,5xx", "https://status.example.com"), (tpl.ErrorPages.Single().Status, tpl.ErrorPages.Single().RedirectUrl));

        var other = Draft(r, "nofiles.example.com");
        Assert.Equal((HostKind.Proxy, null), (other.Kind, other.Php));
        Assert.Contains("fastcgi", other.AdvancedRoutesJson);

        // What was mapped can be saved, and Caddy accepts it.
        php.AdvancedRoutesJson = null;
        var commit = new HttpRequestMessage(HttpMethod.Post, "/api/config/caddyfile/import/commit") { Content = JsonContent.Create(new { hosts = new[] { php, tpl } }, options: Json) };
        commit.Headers.Add("X-Test-Role", "admin");
        var saved = await api.Client.SendAsync(commit);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var config = api.App.Services.GetRequiredService<CaddyManager.Core.ICaddyConfigService>();
        var valid = await config.ValidateAsync(config.BuildConfigJson());
        Assert.True(valid.Valid, valid.Error);
    }

    /// <summary>
    /// Website and proxy options of one file: each lands in its own host, several "uri" lines become one rule only when their
    /// order allows it, and the key of the sticky cookie is stored encrypted and never returned.
    /// </summary>
    [CaddyFact]
    public async Task Import_maps_website_and_proxy_options_of_one_file()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var (r, _) = await ImportAsync(api, """
            app.example.com {
            	request_body {
            		max_size 2MiB
            	}
            	uri @docs replace /docs/ /v1/docs/ 1
            	@docs path /docs/*
            	uri @docs path_regexp /{2,} /
            	uri @docs query {
            		old>new
            		+tag a
            		+tag b
            		lang en
            		* ([0-9]+) n$1
            		-token
            	}
            	reverse_proxy 10.0.0.1:80 10.0.0.2:80 {
            		lb_policy cookie sticky geheimnis
            		lb_retries 2
            		request_buffers 64KiB
            		fail_duration 10s
            	}
            	handle_errors 502 503 {
            		respond "back soon"
            	}
            }
            tpl.example.com {
            	root * D:/srv/t
            	uri query -a
            	uri replace /x /y
            	templates
            	file_server
            }
            lines.example.com {
            	uri strip_prefix /a
            	uri replace /b /c
            	uri query -d
            	reverse_proxy 10.0.0.1:80
            }
            both.example.com {
            	templates
            	reverse_proxy 10.0.0.1:80 10.0.0.2:80 {
            		lb_policy cookie sticky geheimnis
            	}
            }
            """);
        var app = Draft(r, "app.example.com");
        Assert.Equal((HostKind.Proxy, 2048, "sticky", "geheimnis", 2, 64), (app.Kind, app.MaxRequestBodyKb, app.Balancing!.CookieName, app.Balancing.CookieSecret, app.Balancing.Retries, app.UpstreamOptions!.RequestBuffersKb));
        Assert.Equal(("502,503", "back soon", 10), (app.ErrorPages.Single().Status, app.ErrorPages.Single().Body, app.PassiveHealthCheck!.FailDurationSeconds));
        var rule = Assert.Single(app.UrlRules);
        Assert.Collection(rule.Replacements,
            x => Assert.Equal((false, "/docs/", "/v1/docs/", 1), (x.Regex, x.Find, x.Replace, x.Limit)),
            x => Assert.Equal((true, "/{2,}", "/", null), (x.Regex, x.Find, x.Replace, x.Limit)));
        Assert.Collection(rule.QueryChanges,
            x => Assert.Equal((QueryChangeKind.Rename, "old", "new"), (x.Kind, x.Name, x.Value)),
            x => Assert.Equal((QueryChangeKind.Add, "tag", "a"), (x.Kind, x.Name, x.Value)),
            x => Assert.Equal((QueryChangeKind.Add, "tag", "b"), (x.Kind, x.Name, x.Value)),
            x => Assert.Equal((QueryChangeKind.Replace, "*", "([0-9]+)", "n$1", true), (x.Kind, x.Name, x.Find, x.Value, x.Regex)));
        Assert.Equal(("en", "token"), (rule.SetQuery["lang"], rule.DeleteQuery.Single()));
        Assert.Null(app.AdvancedRoutesJson);

        // The query line comes first here, but one rule would replace the text first: not merged, nothing is lost.
        var tpl = Draft(r, "tpl.example.com");
        Assert.True(tpl.Templates is { Enabled: true });
        Assert.Equal("a", Assert.Single(tpl.UrlRules).DeleteQuery.Single());
        Assert.Contains("uri_substring", tpl.AdvancedRoutesJson);

        var lines = Draft(r, "lines.example.com");
        Assert.Null(lines.AdvancedRoutesJson);
        Assert.Equal(("/a", "/c", "d"), (Assert.Single(lines.UrlRules).StripPrefix, lines.UrlRules[0].Replacements.Single().Replace, lines.UrlRules[0].DeleteQuery.Single()));

        // Templates in front of a backend have no field; they stay a route, and the cookie's key stays out of it.
        var both = Draft(r, "both.example.com");
        Assert.Equal((HostKind.Proxy, "geheimnis"), (both.Kind, both.Balancing?.CookieSecret));
        Assert.Contains("templates", both.AdvancedRoutesJson);
        Assert.DoesNotContain("geheimnis", both.AdvancedRoutesJson);

        var commit = new HttpRequestMessage(HttpMethod.Post, "/api/config/caddyfile/import/commit") { Content = JsonContent.Create(new { hosts = new[] { app, tpl, both } }, options: Json) };
        commit.Headers.Add("X-Test-Role", "admin");
        var saved = await api.Client.SendAsync(commit);
        var answer = await saved.Content.ReadAsStringAsync();
        Assert.True(saved.IsSuccessStatusCode, answer);
        Assert.DoesNotContain("geheimnis", answer);
        Assert.All(api.Store.Col<SiteHost>().FindAll().Where(h => h.Kind == HostKind.Proxy), h => Assert.True(h.Balancing is { HasCookieSecret: true, CookieSecret: null } b && !b.CookieSecretProtected!.Contains("geheimnis")));
        var config = api.App.Services.GetRequiredService<CaddyManager.Core.ICaddyConfigService>();
        var json = config.BuildConfigJson();
        Assert.Contains("geheimnis", json);
        var valid = await config.ValidateAsync(json);
        Assert.True(valid.Valid, valid.Error);
    }

    [CaddyFact]
    public async Task Import_handles_snippets_handle_blocks_wildcards_and_dual_http_https_sites()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var (r, _) = await ImportAsync(api, Mixed);
        Assert.Equal(3, r.Drafts.Count);

        var plain = Draft(r, "plain.example.com");
        Assert.Equal(TlsMode.Acme, plain.Tls);
        Assert.False(plain.ForceHttps); // served on http:// too
        Assert.True(plain.Compression);
        Assert.Equal(UpstreamScheme.Https, plain.Upstreams.Single().Scheme);
        Assert.Equal(443, plain.Upstreams.Single().Port);
        Assert.Equal(LoadBalancingPolicy.Cookie, plain.LoadBalancing);

        var wild = Draft(r, "*.apps.example.com");
        Assert.Equal(TlsMode.Internal, wild.Tls);
        Assert.Equal(HostKind.Proxy, wild.Kind);
        Assert.Equal("10.1.0.1", wild.Upstreams.Single().Host);
        Assert.Contains(wild.RequestHeaders, h => h is { Action: HeaderAction.Delete, Name: "X-Forwarded-Host" });
        Assert.Contains(wild.RequestHeaders, h => h is { Action: HeaderAction.Set, Name: "X-Env", Value: "prod" });
        var rules = wild.UrlRules;
        Assert.Contains(rules, x => x is { Action: UrlRuleAction.Redirect, Target: "/new", StatusCode: 302 } && x.Paths.SequenceEqual(["/old"]));
        Assert.Contains(rules, x => x is { Action: UrlRuleAction.Respond, Body: "ok", StatusCode: 200 } && x.Paths.SequenceEqual(["/health"]));
        Assert.Null(wild.AdvancedRoutesJson);

        var only = Draft(r, "static-only.example.com");
        Assert.Equal(HostKind.Response, only.Kind);
        Assert.Equal(204, only.ResponseStatus);
    }

    [CaddyFact]
    public async Task Commit_creates_all_hosts_transactionally_and_rejects_conflicts()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var (_, raw) = await ImportAsync(api, Everything);
        var drafts = raw["drafts"]!.AsArray();

        var commit = await api.Client.PostAsJsonAsync("/api/config/caddyfile/import/commit", new { hosts = drafts }, Json);
        var text = await commit.Content.ReadAsStringAsync();
        Assert.True(commit.StatusCode == HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!;
        Assert.Equal(7, body["created"]!.GetValue<int>());
        Assert.True(body["apply"]!["success"]!.GetValue<bool>()); // validated by `caddy validate` (Caddy not running)
        Assert.Equal(7, api.Store.Col<SiteHost>().Count());
        Assert.Equal(7, api.Audit.Entries.Count(e => e.Action == "created" && e.ObjectType == "host"));
        Assert.Contains("secure.example.com", File.ReadAllText(api.Env.Paths.CaddyConfigFile));

        // the same import again: every domain conflicts → 409, nothing created
        var again = await api.Client.PostAsJsonAsync("/api/config/caddyfile/import/commit", new { hosts = drafts }, Json);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("app.example.com", JsonNode.Parse(await again.Content.ReadAsStringAsync())!["detail"]!.GetValue<string>());
        Assert.Equal(7, api.Store.Col<SiteHost>().Count());

        // import review warns about the existing hosts
        var (reviewed, _) = await ImportAsync(api, Everything);
        Assert.Contains(reviewed.Warnings, w => w.Contains("already served by the existing host"));
    }

    [CaddyFact]
    public async Task Commit_validates_every_host_and_rolls_back_when_caddy_rejects()
    {
        await using var api = ApiHost.Start(installBinary: true);
        async Task<HttpResponseMessage> Commit(object hosts) => await api.Client.PostAsJsonAsync("/api/config/caddyfile/import/commit", new { hosts }, Json);

        var invalid = await Commit(new object[]
        {
            new { kind = "response", domains = new[] { "ok.example.com" }, tls = "none" },
            new { kind = "proxy", domains = Array.Empty<string>(), upstreams = new[] { new { host = "127.0.0.1", port = 81 } } },
            new { kind = "static", domains = new[] { "s.example.com" }, rootPath = @"C:\Windows" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!["errors"]!.AsObject();
        Assert.NotNull(errors["hosts[1].domains"]);
        Assert.NotNull(errors["hosts[2].rootPath"]);

        var dup = await Commit(new object[]
        {
            new { kind = "response", domains = new[] { "twice.example.com" }, tls = "none" },
            new { kind = "response", domains = new[] { "twice.example.com" }, tls = "none" },
        });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        var rejected = await Commit(new object[]
        {
            new { kind = "response", domains = new[] { "fine.example.com" }, tls = "none" },
            new { kind = "response", domains = new[] { "broken.example.com" }, tls = "none", advancedRoutesJson = """[{"handle":[{"handler":"no_such_handler"}]}]""" },
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Empty(api.Store.Col<SiteHost>().FindAll());

        Assert.Equal(HttpStatusCode.BadRequest, (await Commit(Array.Empty<object>())).StatusCode);
    }

    [CaddyFact]
    public async Task Import_is_administrator_only_and_reports_invalid_caddyfiles()
    {
        await using var api = ApiHost.Start(installBinary: true);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/config/caddyfile/import") { Content = JsonContent.Create(new { caddyfile = "a.test {\n respond hi\n}" }, options: Json) };
        req.Headers.Add("X-Test-Role", "operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await api.Client.SendAsync(req)).StatusCode);
        var commit = new HttpRequestMessage(HttpMethod.Post, "/api/config/caddyfile/import/commit") { Content = JsonContent.Create(new { hosts = Array.Empty<object>() }, options: Json) };
        commit.Headers.Add("X-Test-Role", "operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await api.Client.SendAsync(commit)).StatusCode);

        var bad = await api.Client.PostAsJsonAsync("/api/config/caddyfile/import", new { caddyfile = "a.test {\n not_a_directive\n}\n" }, Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Client.PostAsJsonAsync("/api/config/caddyfile/import", new { caddyfile = " " }, Json)).StatusCode);
    }

    [Fact]
    public void Durations_and_unreadable_input()
    {
        Assert.Equal(10, CaddyfileImporter.Seconds(JsonValue.Create(10_000_000_000L)));
        Assert.Equal(90, CaddyfileImporter.Seconds(JsonValue.Create("1m30s")));
        Assert.Equal(1, CaddyfileImporter.Seconds(JsonValue.Create("500ms")));
        Assert.Null(CaddyfileImporter.Seconds(JsonValue.Create("soon")));
        var r = CaddyfileImporter.Import("not json", []);
        Assert.Empty(r.Drafts);
        Assert.NotEmpty(r.Warnings);
    }
}
