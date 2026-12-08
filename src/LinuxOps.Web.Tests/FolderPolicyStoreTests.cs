using LinuxOps.Web.Services;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Правила папки сохраняются со всеми типами, включая сетевые (база — data\ рядом с тестами).</summary>
public class FolderPolicyStoreTests
{
    [Fact]
    public void SaveFolderPolicy_KeepsNetworkKind()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        var store = new WebStore(new SecretBox());
        var id = "test-" + Guid.NewGuid().ToString("N");
        try
        {
            store.SaveFolderPolicy(id, new FolderPolicy
            {
                Subnets = { "192.168.0.0/24" },
                Kinds = { FolderPolicy.KindNetwork, "Linux", "bogus" }
            });
            var p = store.LoadFolderPolicy(id)!;
            Assert.Contains(FolderPolicy.KindNetwork, p.Kinds);
            Assert.Contains(FolderPolicy.KindLinux, p.Kinds);
            Assert.DoesNotContain("bogus", p.Kinds);
        }
        finally { store.DeleteFolderPolicy(id); }
    }
}
