using System.Text.Json;
using LinuxOps.Services;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>CVE, которые NVD ещё не привязала к версиям (0.7.46): версия сверяется с диапазоном разработчика. Диапазоны — из настоящих записей.</summary>
public class CvePendingTests
{
    private static string? Fix(string product, string version, string vendor, string name, string versions, string extra = "")
    {
        using var d = JsonDocument.Parse($$"""{"id":"CVE-1","affected":[{"source":"x","affectedData":[{"vendor":"{{vendor}}","product":"{{name}}"{{extra}},"versions":{{versions}}}]}]}""");
        return CveCheck.AffectedFix(d.RootElement, product, version);
    }

    [Theory] // CVE-2026-143945
    [InlineData("26.15.0", "исправлено в 26.15.1")]
    [InlineData("26.0.0", "исправлено в 26.15.1")]
    [InlineData("26.15.1", null)]
    [InlineData("24.24.0", null)]
    public void Node_Range(string v, string? expected) =>
        Assert.Equal(expected, Fix("node", v, "nodejs", "node", """[{"version":"26.0.0","lessThan":"26.15.1","versionType":"semver","status":"affected"}]"""));

    [Theory] // Node.js называет только последнюю уязвимую версию ветки
    [InlineData("24.10.0", "исправлено после 24.22.0")]
    [InlineData("24.22.0", "исправлено после 24.22.0")]
    [InlineData("24.23.0", null)]
    [InlineData("20.1.0", null)]
    public void Node_LastOfBranch(string v, string? expected) =>
        Assert.Equal(expected, Fix("node", v, "nodejs", "node", """[{"version":"22.23.3","lessThanOrEqual":"22.23.3","status":"affected"},{"version":"24.22.0","lessThanOrEqual":"24.22.0","status":"affected"}]"""));

    [Theory] // CVE-2026-132779: «1.21.4 и дальше» — только старые ветки
    [InlineData("1.30.7", "исправлено в 1.30.8")]
    [InlineData("1.30.8", null)]
    [InlineData("1.31.10", null)]
    [InlineData("1.32.0", null)]
    [InlineData("1.27.5", "исправлено в 1.30.8")]
    [InlineData("1.20.1", null)]
    public void Nginx_OpenEnded(string v, string? expected) =>
        Assert.Equal(expected, Fix("nginx", v, "F5", "NGINX Open Source", """[{"version":"1.31.0","lessThan":"1.31.10","status":"affected"},{"version":"1.30.0","lessThan":"1.30.8","status":"affected"},{"version":"1.21.4","lessThan":"*","status":"affected"}]"""));

    [Theory] // CVE-2026-81934: исправленные версии — отдельными записями по веткам
    [InlineData("7.4.10", "исправлено в 7.4.11")]
    [InlineData("7.4.11", null)]
    [InlineData("7.4.12", null)]
    [InlineData("8.8.1", "исправлено в 8.8.2")]
    [InlineData("8.10.1", null)]
    public void Redis_FixedBranches(string v, string? expected) =>
        Assert.Equal(expected, Fix("redis", v, "Redis", "Redis", """[{"version":"7.4.11","status":"unaffected"},{"version":"8.8.2","status":"unaffected"},{"version":"8.10.1","status":"unaffected"},{"version":"0","lessThan":"8.8.2","status":"affected"}]"""));

    [Theory]
    [InlineData("10.11.18", "исправлено в 10.11.19")]
    [InlineData("10.11.19", null)]
    [InlineData("11.5.1", null)]
    public void MariaDb_GithubRange(string v, string? expected) =>
        Assert.Equal(expected, Fix("mariadb", v, "MariaDB", "server", """[{"version":">= 10.11.1, < 10.11.19","status":"affected"},{"version":">= 11.8.1, < 11.8.9","status":"affected"}]"""));

    [Theory]
    [InlineData("openssl", "1.1.1w", "OpenSSL", "OpenSSL", """[{"version":"1.1.1","lessThan":"1.1.1zk","status":"affected"}]""", "исправлено в 1.1.1zk")]
    [InlineData("openssl", "3.0.24", "OpenSSL", "OpenSSL", """[{"version":"3.0.0","lessThan":"3.0.24","status":"affected"}]""", null)]
    [InlineData("postgresql", "16.15", "n/a", "PostgreSQL", """[{"version":"16","lessThan":"16.16","versionType":"rpm","status":"affected"}]""", "исправлено в 16.16")]
    [InlineData("openssh", "9.9", "OpenBSD", "OpenSSH", """[{"version":"0","lessThanOrEqual":"10.6","status":"affected"}]""", "исправлено после 10.6")]
    [InlineData("python", "3.12.14", "Python Software Foundation", "CPython", """[{"version":"0","lessThan":"3.11.18","status":"affected"},{"version":"3.12.0","lessThan":"3.12.16","status":"affected"}]""", "исправлено в 3.12.16")]
    // чужие продукты с похожим именем и записи без версий
    [InlineData("nginx", "1.27.5", "0xJacky", "nginx-ui", """[{"version":"0","lessThan":"9.9","status":"affected"}]""", null)]
    [InlineData("node", "26.15.0", "isaacs", "node-tar", """[{"version":"0","lessThan":"99","status":"affected"}]""", null)]
    [InlineData("php", "8.3.1", "PHP Group", "PHP", """[{"version":"n/a","status":"affected"}]""", null)]
    [InlineData("mysql", "8.0.1", "Oracle", "MySQL", """[{"version":"0","lessThan":"9","status":"affected"}]""", null)]
    public void Others(string product, string v, string vendor, string name, string versions, string? expected) =>
        Assert.Equal(expected, Fix(product, v, vendor, name, versions));

    [Fact]
    public void WindowsOnly_IsSkipped() =>
        Assert.Null(Fix("php", "8.3.1", "PHP Group", "PHP", """[{"version":"8.3.0","lessThan":"8.3.37","status":"affected"}]""", ""","platforms":["Windows"]"""));
}