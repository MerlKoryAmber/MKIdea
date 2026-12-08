using LinuxOps.Models;
using LinuxOps.Services.Net;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Снимки настольной версии (папка рядом с программой, DPAPI): дубль не пишется, переименование переносит историю.</summary>
public class NetConfigStoreTests
{
    private static HostConfig Host(string name) => new()
    {
        Name = name, Host = "192.0.2.10", Port = 22, DistroHint = HostConfig.NetHint("cisco")
    };

    [Fact]
    public void Snap_EncryptsDedupesAndMovesOnRename()
    {
        var a = Host("t-" + Guid.NewGuid().ToString("N")[..8]);
        var b = Host(a.Name + "-renamed");
        try
        {
            const string body = "hostname sw\n! Last configuration change at x\ninterface Gi1\nend\n";
            Assert.NotNull(NetConfigStore.Snap(a, body).Snap);
            Assert.Null(NetConfigStore.Snap(a, body.Replace("at x", "at y")).Snap); // меняется только строка с датой
            var list = NetConfigStore.List(a);
            Assert.Single(list);
            Assert.DoesNotContain("hostname", File.ReadAllText(list[0].Path)); // на диске не текст
            Assert.Equal(body, NetConfigStore.ReadBody(list[0]));

            NetConfigStore.MoveHost(a, b);
            Assert.Empty(NetConfigStore.List(a));
            Assert.Single(NetConfigStore.List(b));
        }
        finally
        {
            NetConfigStore.DeleteHost(a);
            NetConfigStore.DeleteHost(b);
        }
    }
}
