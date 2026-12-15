using LinuxOps.Services;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Сообщения о тайм-ауте сверки CVE называют базу, которую ждали (замечание владельца 15.12.2026).</summary>
public class CveTimeoutTextTests
{
    [Fact]
    public void TimeoutText_NamesWaitingAndSlowestSource()
    {
        var ctx = CveCheck.NewSession(CancellationToken.None);
        ctx.Account("OSV.dev (api.osv.dev)", 3, false);
        ctx.Account("NVD (services.nvd.nist.gov)", 120, false);
        ctx.Account("NVD (services.nvd.nist.gov)", 60, true);
        ctx.CutOff["NVD (services.nvd.nist.gov)"] = 0;
        var text = CveCheck.TimeoutText(ctx);
        Assert.StartsWith("не уложились в 4 мин: ждали ответа от NVD (services.nvd.nist.gov)", text);
        Assert.Contains("дольше всего: NVD (services.nvd.nist.gov) — 2 запр., 3 мин, без ответа 1", text);
    }

    [Fact]
    public void SourceName_KnownHostsAndOther()
    {
        Assert.Equal("NVD (services.nvd.nist.gov)", CveCheck.SourceName("https://services.nvd.nist.gov/rest/json/cves/2.0?cveId=X"));
        Assert.Equal("endoflife.date", CveCheck.SourceName("https://endoflife.date/api/nginx.json"));
    }

    [Fact]
    public void CveFailShort_FromTimeoutAndHost()
    {
        var a = new VersionItem();
        a.SetCve("none", new List<CveHit>(), "не уложились в 4 мин: ждали ответа от NVD (services.nvd.nist.gov); дольше всего: …", true);
        Assert.Equal("не дождались: NVD (services.nvd.nist.gov)", a.CveFailShort);
        var b = new VersionItem();
        b.SetCve("none", new List<CveHit>(), "OSV недоступна: нет ответа за 60 с (api.osv.dev)", true);
        Assert.Equal("нет ответа: api.osv.dev", b.CveFailShort);
        Assert.Equal("", new VersionItem().CveFailShort);
    }

    [Fact]
    public void Summary_NamesSourcesWithoutDuplicates()
    {
        var r = new VersionReport { CveDone = true };
        var a = new VersionItem();
        a.SetCve("none", new List<CveHit>(), "не уложились в 4 мин: ждали ответа от NVD (services.nvd.nist.gov); дольше всего: …", true);
        var b = new VersionItem();
        b.SetCve("none", new List<CveHit>(), "NVD недоступна: нет ответа за 60 с (services.nvd.nist.gov)", true);
        r.Items.Add(a); r.Items.Add(b);
        Assert.Contains("не проверены (нет ответа: NVD (services.nvd.nist.gov)):", r.CveSummary);
        Assert.DoesNotContain("база не ответила", r.CveSummary);
    }
}
