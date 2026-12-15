namespace LinuxOps.Services;

/// <summary>
/// Доступна ли программа из сети — по данным той же проверки «Версий ПО» (ss, /proc/PID/exe, порты и сети контейнеров).
/// Срочные CVE программы, до которой из сети не достать, уходят в план (кроме атакуемых — CISA KEV).
/// Осторожно с понижением: за обратным прокси (nginx и т. п.) приложение на 127.0.0.1 или unix-сокете получает чужие
/// запросы — такое считается доступным; так же контейнер без своих портов рядом с опубликованным (через соседа).
/// </summary>
public static class VersionsExposure
{
    /// <summary>Библиотеки: кто их использует, по процессам не видно — на хосте не понижаем.</summary>
    private static readonly HashSet<string> Libraries = new(StringComparer.Ordinal) { "openssl" };

    /// <summary>Приложения, до которых доходят запросы через обратный прокси или соседний контейнер.</summary>
    private static readonly HashSet<string> AppServers = new(StringComparer.Ordinal)
        { "php", "php-fpm", "python", "node", "java", "apache", "nginx" };

    /// <summary>Обратные прокси на хосте.</summary>
    private static readonly string[] Proxies = { "nginx", "httpd", "apache2", "haproxy", "caddy", "traefik", "envoy" };

    public static void Apply(VersionReport r)
    {
        foreach (var i in r.Items)
        {
            if (r.IsFirmware) continue;
            var (e, t) = i.Container.Length == 0 ? Host(r, i) : Container(r, i);
            i.Exposure = e;
            i.ExposureText = t;
        }
    }

    // ---------- хост ----------

    private static (string, string) Host(VersionReport r, VersionItem i)
    {
        if (Libraries.Contains(i.Product)) return ("unknown", "библиотека — кто её использует, не определить");
        if (!r.ProcUid.TryGetValue("", out var uid) || uid.Length == 0) return ("", "");
        if (uid != "0") return ("unknown", "не проверено: без root (sudo) чужие процессы не видны");

        var exe = r.Resolved.TryGetValue(("", i.Path), out var res) ? res : i.Path;
        var running = IsRunning(r, "", exe);
        var proxy = ExternalProxy(r);

        // PHP без FPM работает внутри Apache (mod_php): доступен, если доступен Apache
        if (i.Product == "php" && !running)
        {
            var apache = r.Listeners.Where(l => IsApache(l.Exe) && !IsLoopback(l.Addr)).Select(l => l.Addr).FirstOrDefault();
            if (apache is not null) return ("net", $"через Apache (mod_php), {apache}");
        }
        if (!running) return ("off", "не запущен");

        if (r.ListenUid != "0") return ("unknown", "не проверено: ss без root не видит процессы");
        var mine = r.Listeners.Where(l => l.Exe == exe).Select(l => l.Addr).Distinct().ToList();
        var outer = mine.Where(a => !IsLoopback(a)).ToList();
        if (outer.Count > 0) return ("net", "слушает " + Few(outer));
        if (AppServers.Contains(i.Product) && proxy is not null && !IsProxyExe(exe))
            return ("net", $"за обратным прокси {proxy} на хосте");
        return mine.Count > 0
            ? ("local", "слушает только " + Few(mine))
            : ("local", "запущен, сеть не слушает");
    }

    /// <summary>Запущена ли программа: по пути (/proc/PID/exe) или, если путь не прочитать, по имени процесса (comm — 15 знаков).</summary>
    private static bool IsRunning(VersionReport r, string where, string exe)
    {
        if (!r.Running.TryGetValue(where, out var set)) return false;
        if (set.Contains(exe)) return true;
        var name = Path.GetFileName(exe);
        return set.Contains("comm:" + (name.Length > 15 ? name[..15] : name));
    }

    private static string? ExternalProxy(VersionReport r) =>
        r.Listeners.Where(l => IsProxyExe(l.Exe) && !IsLoopback(l.Addr))
            .Select(l => $"{Path.GetFileName(l.Exe)} {l.Addr}").FirstOrDefault();

    private static bool IsProxyExe(string exe)
    {
        var n = Path.GetFileName(exe);
        return Proxies.Any(p => n.Equals(p, StringComparison.Ordinal) || n.StartsWith(p + "-", StringComparison.Ordinal));
    }

    private static bool IsApache(string exe) => Path.GetFileName(exe) is "httpd" or "apache2";

    // ---------- контейнер ----------

    private static (string, string) Container(VersionReport r, VersionItem i)
    {
        var ct = r.Containers.FirstOrDefault(c => c.Name == i.Container);
        if (ct is null) return ("", "");

        var lib = Libraries.Contains(i.Product);
        var rootKnown = r.ProcUid.TryGetValue(i.Container, out var uid) && uid == "0";
        if (!lib && rootKnown)
        {
            var exe = r.Resolved.TryGetValue((i.Container, i.Path), out var res) ? res : i.Path;
            if (!IsRunning(r, i.Container, exe)) return ("off", "в контейнере не запущен");
        }

        if (ct.Networks.Split(',').Any(n => n.Trim() == "host")) return ("net", "контейнер в сети хоста");
        var pub = Published(ct.Ports);
        if (pub.Count > 0) return ("net", "порты наружу: " + Few(pub));

        if (lib || AppServers.Contains(i.Product) || !rootKnown)
        {
            var mine = Nets(ct);
            var neighbor = r.Containers.Where(c => c.Name != ct.Name && Published(c.Ports).Count > 0 && Nets(c).Overlaps(mine))
                .Select(c => c.Name).FirstOrDefault();
            if (neighbor is not null) return ("net", $"через соседний контейнер {neighbor}");
        }
        return ("closed", "порты контейнера наружу не проброшены");
    }

    private static HashSet<string> Nets(ContainerInfo c) =>
        c.Networks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n is not ("none" or "")).ToHashSet(StringComparer.Ordinal);

    /// <summary>Проброшенные наружу порты из «docker ps»: «0.0.0.0:443->443/tcp» — да, «127.0.0.1:5380->5380/tcp» и «5432/tcp» — нет.</summary>
    public static List<string> Published(string ports)
    {
        var list = new List<string>();
        foreach (var raw in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var arrow = raw.IndexOf("->", StringComparison.Ordinal);
            if (arrow < 0) continue;
            var left = raw[..arrow];
            if (!IsLoopback(left)) list.Add(left);
        }
        return list.Distinct().ToList();
    }

    /// <summary>Адрес вида «0.0.0.0:22», «[::1]:323», «127.0.0.53%lo:53», «*:22» — только этот хост?</summary>
    public static bool IsLoopback(string addr)
    {
        var colon = addr.LastIndexOf(':');
        var host = colon > 0 ? addr[..colon] : addr;
        host = host.Trim('[', ']');
        var pct = host.IndexOf('%');
        if (pct >= 0) host = host[..pct];
        return host.StartsWith("127.", StringComparison.Ordinal) || host is "::1" or "localhost"
            || host.StartsWith("::ffff:127.", StringComparison.Ordinal);
    }

    private static string Few(List<string> a) => string.Join(", ", a.Take(3)) + (a.Count > 3 ? $" и ещё {a.Count - 3}" : "");
}
