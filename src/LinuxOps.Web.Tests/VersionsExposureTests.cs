using LinuxOps.Services;
using LinuxOps.Web.Services;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Доступность из сети (0.7.40): кто слушает, запущен ли, проброшены ли порты контейнера; раскладка с отметками «Не касается».</summary>
public class VersionsExposureTests
{
    // вывод скрипта «Версий ПО» (синтетический, по образцу лабного хоста с контейнерами)
    private const string Out = """
        PM	dnf
        V		nginx	1.20.1	/usr/sbin/nginx	nginx	1.20.1-16.el9	1	nginx-1.20.1-16.el9.src.rpm	AlmaLinux
        X		/usr/sbin/nginx	/usr/sbin/nginx
        V		openssh	9.9p1	/usr/sbin/sshd	openssh-server	9.9p1-1.el9	(none)	openssh-9.9p1-1.el9.src.rpm	AlmaLinux
        X		/usr/sbin/sshd	/usr/sbin/sshd
        V		postgresql	16.4	/usr/bin/postgres	postgresql-server	16.4-1.el9	(none)	postgresql-16.4-1.el9.src.rpm	AlmaLinux
        X		/usr/bin/postgres	/usr/bin/postgres
        V		php-fpm	8.3.1	/usr/sbin/php-fpm	php-fpm	8.3.1-1.el9	(none)	php-8.3.1-1.el9.src.rpm	AlmaLinux
        X		/usr/sbin/php-fpm	/usr/sbin/php-fpm
        V		openssl	3.5.1	/usr/bin/openssl	openssl	3.5.1-1.el9	1	openssl-3.5.1-1.el9.src.rpm	AlmaLinux
        X		/usr/bin/openssl	/usr/bin/openssl
        R		/usr/sbin/sshd
        R		/usr/bin/postgres
        R		/usr/sbin/php-fpm
        RX		0
        LX	0
        L		0.0.0.0:22	/usr/sbin/sshd
        L		127.0.0.1:5432	/usr/bin/postgres
        CT	web	nginx:1.27	docker	exec	0.0.0.0:443->443/tcp, [::]:443->443/tcp	app_net
        V	web	nginx	1.27.5	/usr/sbin/nginx
        X	web	/usr/sbin/nginx	/usr/sbin/nginx
        RC	web	nginx
        RX	web	0
        CT	api	api	docker	exec	8000/tcp	app_net
        V	api	python	3.12.1	/usr/local/bin/python3
        X	api	/usr/local/bin/python3	/usr/local/bin/python3.12
        R	api	/usr/local/bin/python3.12
        RX	api	0
        CT	db	postgres:16	docker	exec	5432/tcp	app_net
        V	db	postgresql	16.4	/usr/local/bin/postgres
        X	db	/usr/local/bin/postgres	/usr/local/bin/postgres
        RC	db	postgres
        RX	db	0
        CT	cli	docker:27-cli	docker	exec		other_net
        V	cli	openssh	9.9p1	/usr/bin/ssh
        X	cli	/usr/bin/ssh	/usr/bin/ssh
        RX	cli	0
        CT	dns	dns:1	docker	exec	127.0.0.1:5380->5380/tcp	dns_net
        V	dns	openssl	3.0.13	/usr/bin/openssl
        RX	dns	0
        """;

    private static VersionItem At(VersionReport r, string where, string product) =>
        r.Items.Single(i => i.Container == where && i.Product == product);

    [Fact]
    public void Host_ListenRunningAndProxy()
    {
        var r = VersionsCheck.Parse(Out)!;
        Assert.Equal(("off", "не запущен"), (At(r, "", "nginx").Exposure, At(r, "", "nginx").ExposureText));
        Assert.Equal("net", At(r, "", "openssh").Exposure);
        Assert.Contains("0.0.0.0:22", At(r, "", "openssh").ExposureText);
        Assert.Equal(("local", "слушает только 127.0.0.1:5432"), (At(r, "", "postgresql").Exposure, At(r, "", "postgresql").ExposureText));
        Assert.Equal("local", At(r, "", "php-fpm").Exposure); // nginx на хосте не запущен — прокси нет
        Assert.Equal("unknown", At(r, "", "openssl").Exposure);
        Assert.False(At(r, "", "openssl").NotExposed);
    }

    [Fact]
    public void Host_AppBehindProxyIsReachable()
    {
        var r = VersionsCheck.Parse(Out.Replace("R\t\t/usr/sbin/sshd", "R\t\t/usr/sbin/sshd\nR\t\t/usr/sbin/nginx")
            .Replace("L\t\t0.0.0.0:22", "L\t\t0.0.0.0:443\t/usr/sbin/nginx\nL\t\t0.0.0.0:22"))!;
        Assert.Equal("net", At(r, "", "nginx").Exposure);
        Assert.Equal("net", At(r, "", "php-fpm").Exposure);
        Assert.StartsWith("за обратным прокси nginx", At(r, "", "php-fpm").ExposureText);
        Assert.Equal("local", At(r, "", "postgresql").Exposure); // база за прокси не считается
    }

    [Fact]
    public void Host_WithoutRoot_Unknown()
    {
        var r = VersionsCheck.Parse(Out.Replace("RX\t\t0\n", "RX\t\t1000\n"))!;
        Assert.Equal("unknown", At(r, "", "postgresql").Exposure);
        Assert.False(At(r, "", "postgresql").NotExposed);
    }

    [Fact]
    public void Containers_PortsNeighborsAndRunning()
    {
        var r = VersionsCheck.Parse(Out)!;
        Assert.Equal("net", At(r, "web", "nginx").Exposure);                     // свои порты наружу; запущен по comm
        Assert.Equal(("net", "через соседний контейнер web"), (At(r, "api", "python").Exposure, At(r, "api", "python").ExposureText));
        Assert.Equal("closed", At(r, "db", "postgresql").Exposure);              // база: соседство не в счёт
        Assert.Equal(("off", "в контейнере не запущен"), (At(r, "cli", "openssh").Exposure, At(r, "cli", "openssh").ExposureText));
        Assert.Equal("closed", At(r, "dns", "openssl").Exposure);                // проброс только на 127.0.0.1
    }

    [Fact]
    public void PortsAndAddresses()
    {
        Assert.Equal(new[] { "0.0.0.0:80", "[::]:80" }, VersionsExposure.Published("0.0.0.0:80->80/tcp, [::]:80->80/tcp, 5432/tcp, 127.0.0.1:5380->5380/tcp"));
        Assert.True(VersionsExposure.IsLoopback("[::1]:323"));
        Assert.True(VersionsExposure.IsLoopback("127.0.0.53%lo:53"));
        Assert.False(VersionsExposure.IsLoopback("*:22"));
        Assert.False(VersionsExposure.IsLoopback("[::]:443"));
    }

    [Fact]
    public void Summary_PlanAndNow()
    {
        var r = VersionsCheck.Parse(Out)!;
        r.CveDone = true;
        At(r, "", "nginx").SetCve("plan", new List<CveHit> { new("CVE-2026-1", 9.8, true, false, null, "plan", "", "") }, "");
        At(r, "web", "nginx").SetCve("now", new List<CveHit> { new("CVE-2026-2", 9.8, true, false, null, "now", "", "") }, "");
        Assert.Equal(1, r.CveNowCount);
        Assert.Contains("Закрыть сейчас: nginx в web — 1", r.CveSummary);
        Assert.Contains("в план, из сети не достать: nginx — 1 (не запущен)", r.CveSummary);
    }

    // ---------- раскладка во вкладке с отметками ----------

    private static FleetSnapshot Snap() => new()
    {
        HostId = "h1", Host = "vm", At = DateTime.Now,
        Items =
        {
            new FleetItem("web", "nginx", "1.27.5", "", false, "2 CVE", "CVE-1, CVE-2", "ветка 1.27 без поддержки", "bad") { Group = "now", Base = "bad" },
            new FleetItem("хост", "nginx", "1.20.1", "", false, "", "", "актуально в репозитории", "ok") { Group = "plan", PlanIds = "CVE-3", Base = "ok", Why = "не запущен" },
            new FleetItem("хост", "PHP", "8.1", "8.1.2", true, "", "", "обновление безопасности 8.1.2", "bad") { Group = "plan", Base = "bad" }
        }
    };

    [Fact]
    public void Rows_Groups()
    {
        var rows = FleetView.Rows(Snap(), Array.Empty<FleetAccept>());
        Assert.Equal(new[] { "now", "plan", "plan" }, rows.Select(r => r.Group));
        Assert.Equal(2, FleetView.Urgent(rows));
    }

    [Fact]
    public void Rows_AcceptCveAndRow_UntilVersionChanges()
    {
        var s = Snap();
        var acc = new List<FleetAccept>
        {
            new(1, "h1", "web", "nginx", "1.27.5", "CVE-1", "только внутренняя сеть", "admin", DateTime.Now),
            new(2, "h1", "хост", "nginx", "1.20.1", "CVE-3", "не используется", "admin", DateTime.Now),
            new(3, "h1", "хост", "PHP", "8.0", "", "старая версия", "admin", DateTime.Now) // другая версия — не действует
        };
        var rows = FleetView.Rows(s, acc);
        Assert.Equal("now", rows[0].Group);
        Assert.Equal(new[] { "CVE-2" }, rows[0].Now);
        Assert.Equal("ignored", rows[1].Group);
        Assert.Equal("plan", rows[2].Group);
        Assert.Equal(1, FleetView.Urgent(rows));

        acc.Add(new(4, "h1", "web", "nginx", "1.27.5", "CVE-2", "x", "admin", DateTime.Now));
        rows = FleetView.Rows(s, acc);
        Assert.Equal("plan", rows[0].Group); // CVE отмечены, но ветка без поддержки осталась
        acc.Add(new(5, "h1", "web", "nginx", "1.27.5", "", "x", "admin", DateTime.Now));
        Assert.Equal("ignored", FleetView.Rows(s, acc)[0].Group);
    }

    [Fact]
    public void Desktop_AcceptsByVersion()
    {
        var r = VersionsCheck.Parse(Out)!;
        r.Host = "vm"; r.CveDone = true;
        var web = At(r, "web", "nginx");
        web.SetCve("now", new List<CveHit> { new("CVE-A", 9.8, true, false, null, "now", "", ""), new("CVE-B", 9.8, true, false, null, "now", "", "") }, "");
        Assert.Equal("now", web.Group);
        Assert.Equal(2, r.CveNowCount);

        var acc = new List<VulnAccept>
        {
            new("vm", "web", "nginx", "1.27.5", "CVE-A", "внутренняя сеть", DateTime.Now),
            new("vm", "web", "nginx", "1.27.4", "CVE-B", "старая версия", DateTime.Now) // другая версия — не действует
        };
        VulnAcceptStore.Apply(r, acc);
        Assert.Equal("1 CVE", web.CveText);
        Assert.Equal(1, r.CveNowCount);
        Assert.StartsWith("не касается: внутренняя сеть (CVE-A", web.AcceptNote);

        acc.Add(new("VM", "web", "nginx", "1.27.5", "CVE-B", "x", DateTime.Now));
        VulnAcceptStore.Apply(r, acc);
        Assert.Equal(web.Severity is "bad" or "warn" ? "plan" : "ignored", web.Group);
        Assert.DoesNotContain("Закрыть сейчас", r.CveSummary);
    }

    [Theory]
    // CVE-2022-0543: redis И (Ubuntu/Debian) — пакет дистрибутива; CVE-2022-3734: redis И Windows — сборка для Windows
    [InlineData("""{"configurations":[{"operator":"AND","nodes":[{"cpeMatch":[{"vulnerable":true,"criteria":"cpe:2.3:a:redis:redis:-:*:*:*:*:*:*:*"}]},{"cpeMatch":[{"vulnerable":false,"criteria":"cpe:2.3:o:debian:debian_linux:11.0:*:*:*:*:*:*:*"},{"vulnerable":false,"criteria":"cpe:2.3:o:canonical:ubuntu_linux:20.04:*:*:*:lts:*:*:*"}]}]}]}""", false)]
    [InlineData("""{"configurations":[{"operator":"AND","nodes":[{"cpeMatch":[{"vulnerable":true,"criteria":"cpe:2.3:a:redis:redis:-:*:*:*:*:*:*:*"}]},{"cpeMatch":[{"vulnerable":false,"criteria":"cpe:2.3:o:microsoft:windows:-:*:*:*:*:*:*:*"}]}]}]}""", false)]
    [InlineData("""{"configurations":[{"operator":"AND","nodes":[{"cpeMatch":[{"vulnerable":true,"criteria":"cpe:2.3:a:redis:redis:*:*:*:*:*:*:*:*"}]},{"cpeMatch":[{"vulnerable":false,"criteria":"cpe:2.3:o:linux:linux_kernel:-:*:*:*:*:*:*:*"}]}]}]}""", true)]
    [InlineData("""{"configurations":[{"nodes":[{"cpeMatch":[{"vulnerable":true,"criteria":"cpe:2.3:a:redis:redis:*:*:*:*:*:*:*:*","versionEndExcluding":"7.4.11"}]}]}]}""", true)]
    public void Nvd_PlatformOnlyConfigsSkipped(string json, bool expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(expected, CveCheck.VulnerableFor(doc.RootElement, "redis:redis") && CveCheck.VersionInRange(doc.RootElement, "redis:redis", "7.4.10"));
    }

    [Fact]
    public void Rows_OldSnapshotWithoutGroup()
    {
        var s = new FleetSnapshot { HostId = "h", At = DateTime.Now, Items = { new FleetItem("хост", "nginx", "1", "", false, "1 CVE", "CVE-9", "x", "bad") } };
        var rows = FleetView.Rows(s, Array.Empty<FleetAccept>());
        Assert.Equal("now", rows[0].Group);
    }
}
