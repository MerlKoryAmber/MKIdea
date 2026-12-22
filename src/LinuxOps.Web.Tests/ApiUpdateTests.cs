using System.Text.Json;
using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Api;
using LinuxOps.Web.Services.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Установка обновлений через API (0.7.42): отдельное право, список действий, разбор пакетов, отчёт.</summary>
public class ApiUpdateTests
{
    private static UserInfo User(params string[] perms)
    {
        var role = new Role { Id = "r", Name = "r", Perms = perms.ToList() };
        return UserInfo.Build("svc", "svc", UserKind.Api, new List<string>(), new List<Role> { role },
            new List<Assignment> { new() { Who = "svc", Api = true, IsGroup = false, RoleId = "r" } });
    }

    [Fact]
    public void UpdateActions_OnlyWithOwnPermission()
    {
        // «Применить» у токена установку через API не открывает
        Assert.DoesNotContain(ApiJobs.ActionsFor(User(Perm.HostsView, Perm.RunCheck, Perm.RunApply)), a => ApiJobs.IsUpdate(a.Id));
        var ids = ApiJobs.ActionsFor(User(Perm.HostsView, Perm.ApiUpdate)).Select(a => a.Id).ToList();
        Assert.Contains("install-updates", ids);
        Assert.Contains(PackageUpdate.ActionId, ids);
        Assert.DoesNotContain("proxy-set", ids);
        Assert.DoesNotContain(PackageUpdate.RestartId, ids);
    }

    [Fact]
    public void BuiltinRoles_OnlyAdminHasApiUpdate() =>
        Assert.Equal(new[] { "admin" }, Role.Builtins().Where(r => r.Perms.Contains(Perm.ApiUpdate)).Select(r => r.Id));

    [Theory]
    [InlineData("nginx openssl", "nginx openssl")]
    [InlineData("nginx, nginx,libstdc++", "nginx libstdc++")]
    [InlineData("", null)]
    [InlineData("nginx;$(id)", null)]
    [InlineData("--allowerasing", null)]
    [InlineData("nginx*", null)]
    public void ParsePackages_Checks(string text, string? want) =>
        Assert.Equal(want, ApiJobs.ParsePackages(text) is { } l ? string.Join(" ", l) : null);

    [Fact]
    public void Start_ChecksPermissionApplyAndPackages()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        var store = new WebStore(new SecretBox());
        var h = new StoredHost { Id = "api-" + Guid.NewGuid().ToString("N"), Config = new HostConfig { Name = "api-test", Host = "192.0.2.1" } };
        store.SaveHost(h);
        try
        {
            var jobs = new ApiJobs(store, new HostLocks(), new AuditLog(store), NullLogger<ApiJobs>.Instance);
            var client = new ApiClient { Name = "svc" };
            ApiJobs.StartResult Go(UserInfo u, string action, bool apply, string? pkgs = null) => jobs.Start(client, u, "test", action, new() { h.Id },
                pkgs is null ? null : new() { [PackageUpdate.PkgsParam] = pkgs }, apply);
            var reader = User(Perm.HostsView, Perm.RunCheck, Perm.RunApply);
            var updater = User(Perm.HostsView, Perm.ApiUpdate);

            Assert.Equal((403, "forbidden"), (Go(reader, "install-updates", true).Code, Go(reader, "install-updates", true).Error));
            Assert.Equal(403, Go(reader, "install-updates", false).Code);
            Assert.Equal(403, Go(updater, "check-updates", false).Code);
            Assert.Equal(400, Go(reader, "check-updates", true).Code);
            Assert.Equal("action_not_readonly", Go(updater, "proxy-set", true).Error);
            Assert.Equal(400, Go(updater, PackageUpdate.ActionId, true).Code);
            Assert.Equal(400, Go(updater, PackageUpdate.ActionId, true, "a;b$(id)").Code);
        }
        finally { store.DeleteHost(h.Id); }
    }

    [Fact]
    public void UpdateReport_SerializesInstalledAndMissing()
    {
        var u = PackageUpdate.Parse("PM\tdnf\nMISS\tredis\nPKGS\tnginx nginx-core\nRC\t0\nNOW\tnginx\t1.20.1-33.el9\nRESTART\tnginx.service\n", false)!;
        var json = JsonSerializer.Serialize(ApiJobs.UpdateReport(u), ApiJob.Json);
        Assert.Contains("\"installed\":[{\"name\":\"nginx\",\"version\":\"1.20.1-33.el9\"}]", json);
        Assert.Contains("\"missing\":[\"redis\"]", json);
        Assert.Contains("\"restart_services\":[\"nginx.service\"]", json);
    }

    [Fact]
    public void Apply_NothingChanged_KeepsRestartNote()
    {
        var u = PackageUpdate.Parse("PM\tdnf\nPKGS\topenssl\nRC\t0\nNOTHING\nRESTART\tsquid.service\n", false)!;
        Assert.Empty(u.Installed);
        Assert.Equal("обновлять нечего — пакеты уже свежие · перезапуск нужен: squid", u.Summary);
    }

    [Fact]
    public void Missing_AllNotInstalled_IsNothingToDo()
    {
        var u = PackageUpdate.Parse("PM\tdnf\nMISS\tredis\nPKGS\t\nNOTHING\nRC\t0\n", true)!;
        Assert.Equal("обновлять нечего — не установлены: redis", u.Summary);
    }

    [Theory]
    [InlineData("Errors during downloading metadata for repository 'x':\nError: Failed to download metadata for repo 'x'", "ошибка: Failed to download metadata for repo 'x'")]
    [InlineData("E: Could not get lock /var/lib/dpkg/lock-frontend", "ошибка: Could not get lock /var/lib/dpkg/lock-frontend")]
    [InlineData("Operation aborted.", null)]
    public void InstallError_FromPackageManager(string text, string? want) => Assert.Equal(want, PlanRunner.InstallError(text));
}
