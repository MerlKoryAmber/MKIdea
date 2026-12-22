using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LinuxOps.Models;
using LinuxOps.Services.Projects;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Api;
using LinuxOps.Web.Services.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Отчёты проектов через API (0.7.44) — настоящими запросами HTTP: право, ответы, ошибки, аудит, чего в ответе быть не должно.</summary>
[Collection("projects")] // общие токены и таблица проектов — не вперемешку с ProjectsWebTests
public sealed class ApiProjectsTests : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _clients = new(), _roles = new(), _keys = new();
    private readonly DateTime _checked = new(2026, 12, 22, 15, 9, 0, DateTimeKind.Local);
    private WebApplication _app = null!;
    private WebStore _store = null!;
    private ProjectChecks _checks = null!;
    private HttpClient _http = null!;
    private StoredHost _host = null!;
    private ProjectConfig _full = null!, _empty = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSingleton<SecretBox>().AddSingleton<WebStore>().AddSingleton<AuditLog>().AddSingleton<HostLocks>().AddSingleton<ApiJobs>().AddSingleton<ProjectChecks>();
        _app = b.Build();
        _app.MapApi();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _store = _app.Services.GetRequiredService<WebStore>();
        _checks = _app.Services.GetRequiredService<ProjectChecks>();

        _host = new StoredHost { Id = "apiprj-" + _id, Config = new HostConfig { Name = "apiprj-" + _id, Host = "192.0.2.9" } };
        _store.SaveHost(_host);
        _full = Project("Группа/вложенная/app-" + _id);
        _full.Deploys.Add(new ProjectDeploy { Host = "секретный-хост", Kind = "path", Target = "/opt/секрет" });
        _store.UpdateProject(_full);
        _empty = Project("group/new-" + _id);
        _store.SaveProjectReport(_full.Key, new ProjectReport
        {
            Repo = _full.Repo, Key = _full.Key, Branch = "master", Commit = "99bb744", CheckedAt = _checked, StaleSince = _checked.AddHours(-2),
            Files = { "requirements.txt" }, Problems = { "реестр не ответил" },
            Items =
            {
                new DepItem { Eco = "PyPI", Name = "cryptography", Version = "49.0.0", Spec = ">=49.0.0", Range = true, Where = "requirements.txt", Latest = "51.0.1", FixTo = "50.0.0", Severity = "bad", StateText = "1 уязв.",
                    Vulns = { new DepVuln("GHSA-x", "CVE-2026-1", "HIGH", 7.5, "кратко", "50.0.0", false) } },
                new DepItem { Eco = "npm", Name = "ms", Version = "2.1.3", Direct = false, Severity = "ok", Where = "package-lock.json" },
                new DepItem { Eco = "Docker", Name = "python", Version = "3.8", Severity = "bad", Where = "Dockerfile" }
            }
        }, "кто");
    }

    public async Task DisposeAsync()
    {
        foreach (var k in _keys) _store.DeleteProject(k);
        foreach (var c in _clients) _store.DeleteApiClient(c);
        foreach (var r in _roles) _store.DeleteRole(r);
        _store.DeleteHost(_host.Id);
        _http.Dispose();
        await _app.DisposeAsync();
    }

    private ProjectConfig Project(string repo)
    {
        var p = new ProjectConfig { Repo = repo, Source = RepoSources.GitLab, Server = "https://git.example.ru" };
        _store.AddProject(p);
        _keys.Add(p.Key);
        return p;
    }

    /// <summary>Учётка API с ролью из этих прав; возвращает токен.</summary>
    private (string Name, string Token) Client(string scope, params string[] perms)
    {
        var name = $"t{_clients.Count}-{_id}";
        var token = ApiClient.NewToken();
        _store.AddApiClient(new ApiClient { Name = name, TokenHash = ApiClient.Hash(token), TokenHint = token[..6] });
        _clients.Add(name);
        var role = new Role { Name = name, Perms = perms.ToList() };
        _store.SaveRole(role);
        _roles.Add(role.Id);
        _store.SaveAssignment(new Assignment { Who = name, Api = true, IsGroup = false, RoleId = role.Id, Scope = scope, ObjectId = scope == Scope.All ? "" : "folder-x" });
        return (name, token);
    }

    private async Task<(HttpStatusCode Code, string Body)> Send(string? token, string path, object? post = null)
    {
        var m = new HttpRequestMessage(post is null ? HttpMethod.Get : HttpMethod.Post, "/api/v1" + path);
        if (token is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (post is not null) m.Content = JsonContent.Create(post);
        var r = await _http.SendAsync(m);
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    private static string Report(string key) => "/projects/report?key=" + Uri.EscapeDataString(key);
    private static string ErrorCode(string body) => JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetString()!;
    private List<string> AuditOf(string client) => File.ReadAllLines(WebPaths.AuditFile).Where(l => l.Contains($"api:{client} (")).ToList();

    [Fact]
    public void Permission_IsGlobal_AndOnlyAdminHasIt()
    {
        Assert.Contains(Perm.ApiProjects, Perm.Global);
        Assert.Contains((Perm.ApiProjects, "API: читать отчёты проектов (только для сервисов API)"), Perm.All);
        Assert.Equal(new[] { "admin" }, Role.Builtins().Where(r => r.Perms.Contains(Perm.ApiProjects)).Select(r => r.Id));
        // вкладку человеку не открывает
        var man = UserInfo.Build("u", "u", UserKind.Local, new(), new() { new Role { Id = "r", Perms = { Perm.ApiProjects } } },
            new() { new Assignment { Who = "u", IsGroup = false, Local = true, RoleId = "r" } });
        Assert.False(man.Can(Perm.Projects));
    }

    [Fact]
    public async Task OnlyApiProjects_ReadsReports_AndNothingElse()
    {
        var (name, token) = Client(Scope.All, Perm.ApiProjects);

        var (code, body) = await Send(token, "/projects");
        Assert.Equal(HttpStatusCode.OK, code);
        var list = JsonDocument.Parse(body).RootElement.EnumerateArray().ToList();
        Assert.Equal(_store.LoadProjects().Select(p => p.Key).Where(_keys.Contains), list.Select(p => p.GetProperty("key").GetString()!).Where(_keys.Contains));
        var full = list.Single(p => p.GetProperty("key").GetString() == _full.Key);
        Assert.False(full.TryGetProperty("items", out _));
        Assert.Equal(("gitlab", "https://git.example.ru", _full.Repo), (full.GetProperty("source").GetString(), full.GetProperty("server").GetString(), full.GetProperty("repo").GetString()));
        var empty = list.Single(p => p.GetProperty("key").GetString() == _empty.Key);
        Assert.Equal(new[] { "key", "source", "server", "repo", "has_report", "last_error" }, empty.EnumerateObject().Select(x => x.Name));
        Assert.False(empty.GetProperty("has_report").GetBoolean());

        Assert.Equal((HttpStatusCode.OK, "[]"), await Send(token, "/hosts"));
        var job = await Send(token, "/jobs", new { action = "versions-check", hosts = new[] { _host.Id } });
        Assert.Equal((HttpStatusCode.NotFound, "host_not_found"), (job.Code, ErrorCode(job.Body)));

        // чтение записано один раз, хотя запросов два; проверка не запускалась
        await Send(token, "/projects");
        Assert.Single(AuditOf(name), l => l.Contains("API: отчёты проектов"));
        Assert.DoesNotContain(AuditOf(name), l => l.Contains("проекты: проверка"));
        Assert.False(_checks.Busy);
    }

    [Fact]
    public async Task Report_MatchesStored_AndHidesDeploysAndTokens()
    {
        var (name, token) = Client(Scope.All, Perm.ApiProjects);
        var was = _store.LoadRepoAccess();
        try
        {
            _store.SaveRepoAccess(new RepoAccess("hub-secret-1", "https://git.example.ru", "lab-secret-2", false));
            // без учёта регистра, путь со вложенными группами и кириллицей
            var (code, body) = await Send(token, Report(_full.Key.ToUpperInvariant()));
            Assert.Equal(HttpStatusCode.OK, code);
            var r = JsonDocument.Parse(body).RootElement;
            var rep = _store.LoadProject(_full.Key)!.Report!;
            Assert.Equal((rep.VulnPackages, rep.SeriousPackages, rep.OutdatedPackages, rep.BadImages, 1), (r.GetProperty("vuln_packages").GetInt32(), r.GetProperty("serious_packages").GetInt32(),
                r.GetProperty("outdated_packages").GetInt32(), r.GetProperty("bad_images").GetInt32(), r.GetProperty("problems_count").GetInt32()));
            Assert.Equal((1, 1, 1, 1), (rep.VulnPackages, rep.SeriousPackages, rep.OutdatedPackages, rep.BadImages));
            Assert.Equal(rep.Summary, r.GetProperty("summary").GetString());
            // местное время сервера → UTC
            Assert.EndsWith("Z", r.GetProperty("checked_at").GetString());
            Assert.Equal(_checked.ToUniversalTime(), r.GetProperty("checked_at").GetDateTime());
            Assert.Equal(_checked.AddHours(-2).ToUniversalTime(), r.GetProperty("stale_since").GetDateTime());
            Assert.Equal(new[] { "cryptography", "ms", "python" }, r.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
            var item = r.GetProperty("items")[0];
            Assert.Equal(new[] { "eco", "name", "version", "spec", "range", "direct", "dev", "where", "from_host", "latest", "latest_same", "next_platform", "fix_to", "severity", "state_text", "note", "vulns" },
                item.EnumerateObject().Select(x => x.Name));
            Assert.Equal(">=49.0.0", item.GetProperty("spec").GetString());
            var v = item.GetProperty("vulns")[0];
            Assert.Equal(new[] { "id", "cve", "also", "severity", "score", "kev", "serious", "fixed", "summary" }, v.EnumerateObject().Select(x => x.Name));
            Assert.True(v.GetProperty("serious").GetBoolean());
            Assert.Contains("вложенная", body);

            foreach (var text in new[] { body, (await Send(token, "/projects")).Body })
                foreach (var secret in new[] { "hub-secret-1", "lab-secret-2", "секретный-хост", "/opt/секрет", "deploys", "checked_by" })
                    Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(_checked, _store.LoadProject(_full.Key)!.Report!.CheckedAt);
            Assert.DoesNotContain(AuditOf(name), l => l.Contains(token));
        }
        finally { _store.SaveRepoAccess(was); }
    }

    [Fact]
    public async Task Report_Errors()
    {
        var (name, token) = Client(Scope.All, Perm.ApiProjects);
        var noKey = await Send(token, "/projects/report");
        Assert.Equal((HttpStatusCode.BadRequest, "bad_request"), (noKey.Code, ErrorCode(noKey.Body)));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(token, "/projects/report?key=%20")).Code);
        var unknown = await Send(token, Report("gitlab:git.example.ru/нет/та\nкого"));
        Assert.Equal((HttpStatusCode.NotFound, "project_not_found"), (unknown.Code, ErrorCode(unknown.Body)));
        // отказ не прячет чтение и наоборот
        var empty = await Send(token, Report(_empty.Key));
        Assert.Equal(HttpStatusCode.OK, empty.Code);
        var e = JsonDocument.Parse(empty.Body).RootElement;
        Assert.False(e.GetProperty("has_report").GetBoolean());
        foreach (var f in new[] { "files", "problems", "items", "branch" }) Assert.False(e.TryGetProperty(f, out _));
        Assert.Equal(2, AuditOf(name).Count);
    }

    [Theory]
    [InlineData(Scope.Folder, Perm.ApiProjects)]
    [InlineData(Scope.All, Perm.HostsView, Perm.RunCheck, Perm.ApiUpdate)]
    [InlineData(Scope.All, Perm.Projects)]
    public async Task WithoutPermissionOnAll_Forbidden_EvenForUnknownKey(string scope, params string[] perms)
    {
        var (name, token) = Client(scope, perms);
        foreach (var path in new[] { "/projects", Report(_full.Key), Report("gitlab:git.example.ru/no/such"), "/projects/report" })
        {
            var r = await Send(token, path);
            Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), (r.Code, ErrorCode(r.Body)));
        }
        Assert.Equal(2, AuditOf(name).Count(l => l.Contains("API: отказ")));
    }

    [Fact]
    public async Task WithoutToken_Unauthorized_AndWithoutAssignments_NoAccess()
    {
        foreach (var path in new[] { "/projects", Report(_full.Key) })
        {
            Assert.Equal("unauthorized", ErrorCode((await Send(null, path)).Body));
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send("lo_wrong", path)).Code);
        }
        var token = ApiClient.NewToken();
        _store.AddApiClient(new ApiClient { Name = "bare-" + _id, TokenHash = ApiClient.Hash(token) });
        _clients.Add("bare-" + _id);
        var r = await Send(token, "/projects");
        Assert.Equal((HttpStatusCode.Forbidden, "no_access"), (r.Code, ErrorCode(r.Body)));
    }

    [Fact]
    public async Task LastError_IsShown_WithPreviousReport()
    {
        var (_, token) = Client(Scope.All, Perm.ApiProjects);
        // у GitLab этого адреса нет настроек — проверка не удастся без обращения к сети
        _checks.Enqueue([_full], "tester", []);
        for (var i = 0; i < 100 && _checks.Busy; i++) await Task.Delay(50);
        var r = JsonDocument.Parse((await Send(token, Report(_full.Key))).Body).RootElement;
        Assert.Equal(_checks.Error(_full.Key), r.GetProperty("last_error").GetString());
        Assert.NotEmpty(_checks.Error(_full.Key));
        Assert.True(r.GetProperty("has_report").GetBoolean());
        Assert.Equal(_checked.ToUniversalTime(), r.GetProperty("checked_at").GetDateTime());
    }
}
