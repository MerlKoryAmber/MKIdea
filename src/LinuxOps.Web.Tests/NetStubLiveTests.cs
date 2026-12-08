using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Net;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>
/// Живая проверка против заглушек tools/netstub. Запускается, только если задано NETSTUB_HOST
/// (и NETSTUB_PASSWORD, NETSTUB_ENABLE_PASSWORD); иначе тесты ничего не делают.
/// Порты: cisco 2201, f5 2202, checkpoint 2203.
/// </summary>
public class NetStubLiveTests
{
    private sealed class TrustAll : IUserPrompts
    {
        public string? KeyPassphrase(HostConfig host, string keyPath, string? error) => null;
        public bool TrustHostKey(HostConfig host, string message, bool changed) => true;
        public string? SudoPassword(HostConfig host) => null;
    }

    private static HostConfig? Stub(int port)
    {
        var host = Environment.GetEnvironmentVariable("NETSTUB_HOST");
        if (string.IsNullOrEmpty(host)) return null;
        UserPrompts.Current = new TrustAll();
        return new HostConfig
        {
            Name = "stub" + port, Host = host, Port = port,
            Username = Environment.GetEnvironmentVariable("NETSTUB_USER") ?? "admin",
            Auth = "Password", Password = Environment.GetEnvironmentVariable("NETSTUB_PASSWORD") ?? "",
            UseSudo = false
        };
    }

    [Fact]
    public void Cisco_FirmwareAndConfigWithEnable()
    {
        if (Stub(2201) is not { } h) return;
        var fw = NetSsh.ReadFirmware(h, "cisco");
        Assert.Equal("17.9.4a", fw.Version);
        var cfg = NetSsh.ReadConfig(h, "cisco", Environment.GetEnvironmentVariable("NETSTUB_ENABLE_PASSWORD"));
        // ловушки заглушки: «#» и «>» в description и banner не обрывают снимок
        Assert.Contains("description uplink-to-core#1 > dist", cfg);
        Assert.Contains("Lab switch> authorized access only", cfg);
        Assert.Contains("hostname lab-sw01", cfg);
        Assert.EndsWith("end\n", cfg);
        Assert.DoesNotContain("lab-sw01#", cfg);
        Assert.DoesNotContain("show running-config", cfg);
    }

    [Fact]
    public void Cisco_NoEnablePassword_ClearError()
    {
        if (Stub(2201) is not { } h) return;
        var ex = Assert.Throws<InvalidOperationException>(() => NetSsh.ReadConfig(h, "cisco", null));
        Assert.Contains("enable", ex.Message);
    }

    [Fact]
    public void Cisco_WrongEnablePassword_ClearError()
    {
        if (Stub(2201) is not { } h) return;
        var ex = Assert.Throws<InvalidOperationException>(() => NetSsh.ReadConfig(h, "cisco", "wrong-" + Guid.NewGuid()));
        Assert.Contains("не принят", ex.Message);
    }

    [Fact]
    public void F5_FirmwareAndConfig()
    {
        if (Stub(2202) is not { } h) return;
        var fw = NetSsh.ReadFirmware(h, "f5");
        Assert.Equal("15.1.5", fw.Version);
        var cfg = NetSsh.ReadConfig(h, "f5", null);
        Assert.Null(NetSsh.ConfigProblem("f5", cfg));
    }

    [Fact]
    public void Checkpoint_FirmwareAndConfig()
    {
        if (Stub(2203) is not { } h) return;
        var fw = NetSsh.ReadFirmware(h, "checkpoint");
        Assert.Equal("r81.20", fw.Version);
        var cfg = NetSsh.ReadConfig(h, "checkpoint", null);
        Assert.Null(NetSsh.ConfigProblem("checkpoint", cfg));
    }
}
