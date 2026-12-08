using LinuxOps.Services;
using LinuxOps.Services.Net;
using Xunit;

namespace LinuxOps.Web.Tests;

public class NetFirmwareTests
{
    [Fact]
    public void ParseCisco_IosXe()
    {
        var text = File.ReadAllText(Sample("cisco-ios-xe-show-version.txt"));
        var info = NetFirmware.ParseCisco(text);
        Assert.NotNull(info);
        Assert.Equal("ios-xe", info!.OsFamily);
        Assert.Equal("17.9.4a", info.Version);
        Assert.Contains("IOS XE", info.Display);
        Assert.Equal("cisco-ios-xe", info.CveProduct);
    }

    [Fact]
    public void ParseCisco_IosClassic()
    {
        var text = File.ReadAllText(Sample("cisco-ios-show-version.txt"));
        var info = NetFirmware.ParseCisco(text)!;
        Assert.Equal("ios", info.OsFamily);
        Assert.Equal("15.2(4)M7", info.Version);
    }

    [Fact]
    public void ParseCisco_NxOs()
    {
        var text = File.ReadAllText(Sample("cisco-nxos-show-version.txt"));
        var info = NetFirmware.ParseCisco(text)!;
        Assert.Equal("nx-os", info.OsFamily);
        Assert.Equal("9.3(8)", info.Version);
    }

    [Fact]
    public void ParseF5()
    {
        var ver = File.ReadAllText(Sample("f5-show-sys-version.txt"));
        var prov = File.ReadAllText(Sample("f5-list-sys-provision.txt"));
        var info = NetFirmware.ParseF5(ver, prov)!;
        Assert.Equal("15.1.5", info.Version);
        Assert.Contains("ltm", info.Modules);
        Assert.Contains("BIG-IP", info.Display);
    }

    [Fact]
    public void ParseCheckpoint()
    {
        var text = File.ReadAllText(Sample("checkpoint-show-version-all.txt"));
        var info = NetFirmware.ParseCheckpoint(text)!;
        Assert.Equal("r81.20", info.Version);
        Assert.Equal("89", info.Hotfix);
        Assert.Contains("Jumbo", info.Display);
        Assert.NotEmpty(info.CveCaveat);
    }

    [Fact]
    public void NormCisco_DropsVolatileLines()
    {
        var raw = File.ReadAllText(Sample("cisco-running-config.txt"));
        var n = NetConfigNorm.Normalize("cisco", raw);
        Assert.DoesNotContain("Last configuration change", n);
        Assert.DoesNotContain("ntp clock-period", n);
        Assert.DoesNotContain("Current configuration", n);
        Assert.Contains("hostname", n);
        var again = NetConfigNorm.Normalize("cisco", raw + "\n! Last configuration change at 01:00\n");
        Assert.Equal(NetConfigNorm.Hash(n), NetConfigNorm.Hash(again));
    }

    [Fact]
    public void Diff_ShowsChange()
    {
        var a = "hostname sw1\ninterface Gi0/1\n";
        var b = "hostname sw1\ninterface Gi0/2\n";
        var d = NetConfigNorm.Diff(a, b);
        Assert.Contains(d, x => x.Kind == "-" && x.Text.Contains("Gi0/1"));
        Assert.Contains(d, x => x.Kind == "+" && x.Text.Contains("Gi0/2"));
    }

    [Fact]
    public void FormatDiff_OnlyChangesWithContext()
    {
        var a = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"line {i}"));
        var b = a.Replace("line 20", "line 20 changed");
        var text = NetConfigNorm.FormatDiff(NetConfigNorm.Diff(a, b));
        Assert.StartsWith("Добавлено строк: 1, удалено: 1.", text);
        Assert.Contains("- line 20\n", text.Replace("\r\n", "\n"));
        Assert.Contains("+ line 20 changed", text);
        Assert.Contains("  line 17", text);      // контекст
        Assert.DoesNotContain("line 16\n", text.Replace("\r\n", "\n")); // дальше контекста — нет
        Assert.Contains("…", text);
        Assert.StartsWith("Различий нет", NetConfigNorm.FormatDiff(NetConfigNorm.Diff(a, a)));
    }

    [Fact]
    public void FirmwareReport_NoPackagesNoContainers()
    {
        var r = new VersionReport { Host = "sw", PackageManager = "firmware", Os = { [""] = "Cisco IOS XE 17.9.4a" }, CveOff = true };
        r.Items.Add(new VersionItem { Product = "cisco-ios-xe", Version = "17.9.4a", Path = "firmware", StateText = "прошивка", Severity = "ok" });
        Assert.StartsWith("Прошивка: Cisco IOS XE 17.9.4a", r.UpdatesText);
        Assert.Contains("CVE не сверялись", r.UpdatesText);
        Assert.Equal("", r.ContainersText);
        Assert.Contains("CVE не сверялись", r.Summary);
        Assert.DoesNotContain("замечаний нет", r.Summary);
        var text = VersionsCheck.Format("sw", r);
        Assert.DoesNotContain("docker", text);
        Assert.DoesNotContain("пометки безопасности", text);
        Assert.Contains("show version по SSH", text);
    }

    [Fact]
    public void CpeEscape_CiscoParens()
    {
        var esc = CveCheck.CpeEscapeVersion("15.2(4)M7");
        Assert.Equal(@"15.2\(4\)M7", esc);
        Assert.Equal("15.2(4)M7", CveCheck.CpeUnescapeVersion(esc));
    }

    [Fact]
    public void VersionInRange_EscapedExact()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"configurations":[{"nodes":[{"cpeMatch":[{
              "vulnerable":true,
              "criteria":"cpe:2.3:o:cisco:ios:15.2\\(4\\)m7:*:*:*:*:*:*:*"
            }]}]}]}
            """);
        // в NVD версии Cisco строчными; NvdVersion приводит версию устройства к тому же виду
        Assert.True(CveCheck.VersionInRange(doc.RootElement, "cisco:ios", "15.2(4)m7"));
        Assert.False(CveCheck.VersionInRange(doc.RootElement, "cisco:ios", "15.2(4)m8"));
    }

    [Fact]
    public void ConfigProblem_CiscoFullAccepted()
    {
        var text = File.ReadAllText(Sample("cisco-running-config.txt"));
        Assert.Null(NetSsh.ConfigProblem("cisco", text));
    }

    [Fact]
    public void ConfigProblem_CiscoTruncatedRejected()
    {
        var text = File.ReadAllText(Sample("cisco-running-config.txt"));
        var cut = text[..(text.IndexOf("interface", StringComparison.Ordinal) + 10)];
        Assert.NotNull(NetSsh.ConfigProblem("cisco", cut));
        Assert.NotNull(NetSsh.ConfigProblem("cisco", "% Invalid input detected at '^' marker.\n"));
        Assert.NotNull(NetSsh.ConfigProblem("cisco", "!\nversion 17.9\n!\nend\n")); // без hostname — урезанный уровнем
    }

    [Fact]
    public void ConfigProblem_F5AndCheckpoint()
    {
        Assert.Null(NetSsh.ConfigProblem("f5", "ltm pool web {\n    members {\n        10.0.0.1:80 { }\n    }\n}\n"));
        Assert.NotNull(NetSsh.ConfigProblem("f5", "ltm pool web {\n    members {\n        10.0.0.1:80 { }\n"));
        Assert.Null(NetSsh.ConfigProblem("checkpoint", "#\n# Configuration of gw\nset hostname gw\nset interface eth0 state on\n"));
        Assert.NotNull(NetSsh.ConfigProblem("checkpoint", "CLINFR0329  Invalid command: 'show configuration'.\n"));
    }

    private static string Sample(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Samples", name);
}
