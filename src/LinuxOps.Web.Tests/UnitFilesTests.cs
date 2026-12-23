using System.Runtime.CompilerServices;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Юниты systemd из deploy (0.7.50): ранние юниты не ждут сеть — иначе круг, и сервер может загрузиться без сети.</summary>
public class UnitFilesTests
{
    [Fact]
    public void EarlyUnits_DoNotWaitForNetwork()
    {
        var deploy = Path.Combine(Path.GetDirectoryName(Here())!, "..", "LinuxOps.Web", "deploy");
        var units = Directory.GetFiles(deploy).Where(f => Path.GetExtension(f) is ".path" or ".timer" or ".socket").ToList();
        Assert.NotEmpty(units);
        foreach (var unit in units)
            Assert.DoesNotContain(File.ReadLines(unit), l => !l.TrimStart().StartsWith('#') && l.Contains("network"));
    }

    private static string Here([CallerFilePath] string path = "") => path;
}
