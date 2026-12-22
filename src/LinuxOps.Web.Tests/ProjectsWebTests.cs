using LinuxOps.Models;
using LinuxOps.Services.Projects;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Вкладка Projects веба (0.7.43): право, общие токены, хранение, очередь проверок, доступ к хостам.</summary>
[Collection("projects")]
public class ProjectsWebTests
{
    private readonly WebStore _store;
    private readonly AuditLog _audit;
    private readonly ProjectChecks _checks;

    public ProjectsWebTests()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        _store = new WebStore(new SecretBox());
        _audit = new AuditLog(_store);
        _checks = new ProjectChecks(_store, _audit, NullLogger<ProjectChecks>.Instance);
    }

    private WebSession Session(string scope, params string[] perms)
    {
        var s = new WebSession(_store, new HostLocks(), _audit, new PromptChannel(), new UiDialogs(), _checks);
        s.SetUser(UserInfo.Build("tester", "tester", UserKind.Local, new(), new() { new Role { Id = "r", Name = "r", Perms = perms.ToList() } },
            new() { new Assignment { Who = "tester", IsGroup = false, Local = true, RoleId = "r", Scope = scope, ObjectId = scope == Scope.All ? "" : "f1" } }), "127.0.0.1");
        s.Load();
        return s;
    }

    private static RepoInfo Repo(string name) => new(name, true, "", "main", null, RepoSources.GitLab, "http://127.0.0.1:1");

    [Fact]
    public void Permission_IsGlobal_AndOnlyAdminHasIt()
    {
        Assert.Contains(Perm.Projects, Perm.Global);
        Assert.Equal(new[] { "admin" }, Role.Builtins().Where(r => r.Perms.Contains(Perm.Projects)).Select(r => r.Id));
        Assert.True(Session(Scope.All, Perm.Projects).Can(Perm.Projects));
        Assert.False(Session(Scope.Folder, Perm.Projects).Can(Perm.Projects));
    }

    [Fact]
    public void WithoutPermission_NothingIsShownOrChanged()
    {
        var repo = Repo("t/" + Guid.NewGuid().ToString("N"));
        var s = Session(Scope.All, Perm.HostsView);
        s.AddProjects([repo]);
        Assert.Null(_store.LoadProject(repo.Key));
        Assert.Empty(s.LoadProjects());
        var before = _store.LoadRepoAccess();
        Assert.Contains("Нет права", s.SaveGitHub("x"));
        Assert.Contains("Нет права", s.SaveGitLab("https://git.example.ru", "x", false));
        Assert.Equal(before, _store.LoadRepoAccess());
    }

    [Fact]
    public async Task GitLabToken_IsEncrypted_AndNeverGoesToAnotherServer()
    {
        var s = Session(Scope.All, Perm.Settings);
        var was = _store.LoadRepoAccess();
        try
        {
            Assert.Equal("Сохранено.", s.SaveGitLab("https://one.example.ru/", "secret-one", false));
            Assert.DoesNotContain("secret-one", _store.GetSetting("projects.gitlab.token"));
            Assert.Equal("secret-one", _store.LoadRepoAccess().GitLabToken);
            Assert.Contains("введите токен", s.SaveGitLab("https://two.example.ru", "", false));
            Assert.Contains("введите токен", await s.ProbeGitLab("https://two.example.ru", "", false));
            Assert.Equal("https://one.example.ru", _store.LoadRepoAccess().GitLabUrl);
            // тот же сервер — прежний токен остаётся
            Assert.Equal("Сохранено.", s.SaveGitLab("https://one.example.ru", "", true));
            Assert.Equal(("secret-one", true), (_store.LoadRepoAccess().GitLabToken, _store.LoadRepoAccess().GitLabIgnoreCert));
            Assert.DoesNotContain("secret-one", _store.LoadRepoAccess().ToString());
            s.ForgetGitLab();
            Assert.Equal("", _store.LoadRepoAccess().GitLabToken);
        }
        finally { _store.SaveRepoAccess(was); }
    }

    [Fact]
    public void Store_KeepsReport_AndDoesNotReviveRemoved()
    {
        var p = new ProjectConfig { Repo = "t/" + Guid.NewGuid().ToString("N"), Deploys = { new ProjectDeploy { Host = "h", Kind = "path", Target = "/opt/a" } } };
        Assert.True(_store.AddProject(p));
        Assert.False(_store.AddProject(new ProjectConfig { Repo = p.Repo }));
        _store.SaveProjectReport(p.Key, new ProjectReport { Repo = p.Repo, Items = { new DepItem { Eco = "npm", Name = "x", Version = "1.0.0" } } }, "кто");
        var got = _store.LoadProject(p.Key)!;
        Assert.Equal(("кто", "/opt/a", "x"), (got.CheckedBy, got.Config.Deploys.Single().Target, got.Report!.Items.Single().Name));
        _store.DeleteProject(p.Key);
        _store.SaveProjectReport(p.Key, new ProjectReport { Repo = p.Repo }, "кто");
        _store.UpdateProject(p);
        Assert.Null(_store.LoadProject(p.Key));
    }

    [Fact]
    public async Task Queue_DropsDuplicates_AndExplainsFailure()
    {
        // проект другого сервера — отказ без обращения к сети
        var a = new ProjectConfig { Repo = "t/" + Guid.NewGuid().ToString("N"), Source = RepoSources.GitLab, Server = "http://127.0.0.1:1" };
        _store.AddProject(a);
        try
        {
            Assert.Equal(1, _checks.Enqueue([a, a], "tester", []));
            for (var i = 0; i < 100 && _checks.Busy; i++) await Task.Delay(50);
            Assert.False(_checks.Busy);
            Assert.Contains("GitLab", _checks.Error(a.Key));
            Assert.Equal("", _checks.Progress(a.Key));
            // после завершения очередь снова принимает
            Assert.Equal(1, _checks.Enqueue([a], "tester", []));
        }
        finally { _store.DeleteProject(a.Key); }
    }

    [Fact]
    public void Deploys_OnlyOnHostsWithCheckRight()
    {
        var h = new StoredHost { Id = "prj-" + Guid.NewGuid().ToString("N"), Config = new HostConfig { Name = "prj-host", Host = "192.0.2.7" } };
        _store.SaveHost(h);
        var p = new ProjectConfig { Repo = "t/" + Guid.NewGuid().ToString("N") };
        _store.AddProject(p);
        try
        {
            var d = new ProjectDeploy { Host = h.Config.Title, Kind = "path", Target = "/opt/app" };
            Assert.Contains("Нет права на опрос", Session(Scope.All, Perm.Projects, Perm.HostsView).SetProjectDeploys(p, [d]));
            Assert.Null(Session(Scope.All, Perm.Projects, Perm.HostsView, Perm.RunCheck).SetProjectDeploys(p, [d]));
            Assert.Single(_store.LoadProject(p.Key)!.Config.Deploys);
            // чужое развёртывание можно оставить или убрать, новое — нельзя
            Assert.Null(Session(Scope.All, Perm.Projects, Perm.HostsView).SetProjectDeploys(p, [d]));
        }
        finally { _store.DeleteProject(p.Key); _store.DeleteHost(h.Id); }
    }

    [Theory]
    [InlineData("container", "web-1", true)]
    [InlineData("container", "--privileged", false)]
    [InlineData("container", "a b", false)]
    [InlineData("path", "/opt/app", true)]
    [InlineData("path", "opt/app", false)]
    [InlineData("path", "/", false)]
    public void DeployInput_IsChecked(string kind, string target, bool ok) =>
        Assert.Equal(ok, WebSession.DeployError(new ProjectDeploy { Host = "h", Kind = kind, Target = target }) is null);
}
