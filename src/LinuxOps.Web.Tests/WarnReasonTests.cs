using LinuxOps.Services;
using LinuxOps.Web.Components;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Api;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>History: за что WARN (0.7.45) — в итоге, в деталях и под действием в списке.</summary>
public class WarnReasonTests
{
    private static VersionReport Report()
    {
        var r = new VersionReport { CveDone = true };
        r.Items.Add(new VersionItem { Product = "openssh", Version = "9.9p1", Severity = "ok", StateText = "актуально в репозитории" });
        r.Items.Add(new VersionItem { Product = "python", Version = "3.9.25", Severity = "warn", StateText = "есть обновление 3.9.25-18.el9" });
        r.Items.Add(new VersionItem { Product = "openssl", Version = "3.0.13", Container = "web", Severity = "bad", StateText = "ветка 3.0 без поддержки с 07.09.2026" });
        return r;
    }

    [Fact]
    public void Summary_And_Detail_NameTheReasons()
    {
        var r = Report();
        Assert.Contains("внимание: 1 (OpenSSL 3.0.13 в web — ветка 3.0 без поддержки с 07.09.2026) · есть новее: 1 (Python 3.9.25 — есть обновление 3.9.25-18.el9)", r.Summary);
        var d = VersionsCheck.Format("h", r);
        Assert.Contains("Почему WARN:", d);
        Assert.DoesNotContain("• OpenSSH", d);
    }

    [Fact]
    public void Clean_HasNoReasons()
    {
        var r = new VersionReport();
        r.Items.Add(new VersionItem { Product = "nginx", Version = "1.31.0", Severity = "ok" });
        Assert.EndsWith("замечаний нет", r.Summary);
        Assert.DoesNotContain("Почему WARN", VersionsCheck.Format("h", r));
    }

    [Fact]
    public void Long_List_IsCut()
    {
        var r = new VersionReport();
        for (var i = 0; i < 5; i++) r.Items.Add(new VersionItem { Product = "nginx", Version = "1." + i, Severity = "warn", StateText = "есть обновление" });
        Assert.Contains("есть новее: 5 (", r.Summary);
        Assert.Contains("; ещё 2)", r.Summary);
    }

    [Theory]
    [InlineData("WARN", "nginx 1.20 · контейнеров 8 · внимание: 1 (x) · есть новее: 2 (y)", "внимание: 1 (x) · есть новее: 2 (y)")]
    [InlineData("WARN", "nginx 1.20 · CVE закрыть сейчас: 3 (продуктов: 1) · внимание: 1 (x)", "CVE закрыть сейчас: 3 (продуктов: 1) · внимание: 1 (x)")]
    [InlineData("WARN", "nginx 1.20 · внимание: 4", "внимание: 4")]
    [InlineData("WARN", "готово · перезапуск нужен: crond", "готово · перезапуск нужен: crond")]
    [InlineData("FAIL", "ключ не найден", "ключ не найден")]
    [InlineData("OK", "замечаний нет", "")]
    public void History_ShowsReason(string status, string preview, string expected) =>
        Assert.Equal(expected, HistoryTab.Reason(new HistoryEntry { Status = status, Preview = preview }));

    /// <summary>До 0.7.45 отчёт с хоста, где есть ссылки на программы, не записывался — задание висело «running».</summary>
    [Fact]
    public void ApiJob_WithRealReport_IsSaved_WithReasons()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        var store = new WebStore(new SecretBox());
        var r = Report();
        r.Resolved[("", "/usr/bin/python3")] = "/usr/bin/python3.9";
        r.Listeners.Add(("0.0.0.0:22", "/usr/sbin/sshd"));
        r.Running[""] = new() { "/usr/sbin/sshd" };
        r.ProcUid[""] = "0";
        var host = new ApiHostResult { Host = "h", Status = "WARN", Summary = r.Summary, Report = r };
        host.Reasons = ApiJobs.ReasonsOf(host);
        var job = new ApiJob { Client = "warn-test", Status = "done", Results = { host } };
        store.SaveApiJob(job);
        var back = store.LoadApiJob(job.Id)!;
        Assert.Equal("done", back.Status);
        Assert.Equal(new[] { "OpenSSL 3.0.13 в web — ветка 3.0 без поддержки с 07.09.2026", "Python 3.9.25 — есть обновление 3.9.25-18.el9" }, back.Results[0].Reasons);
        Assert.Contains("\"items\"", back.Results[0].Report!.ToString());
    }

    [Fact]
    public void Api_Reasons_ForOtherResults()
    {
        Assert.Equal(new[] { "ключ не найден" }, ApiJobs.ReasonsOf(new ApiHostResult { Status = "FAIL", Summary = "ключ не найден" }));
        Assert.Empty(ApiJobs.ReasonsOf(new ApiHostResult { Status = "OK", Summary = "готово" }));
    }
}
