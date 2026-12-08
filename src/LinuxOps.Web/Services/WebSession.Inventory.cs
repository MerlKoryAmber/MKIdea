using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LinuxOps.Models;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>
/// Inventory 0.7.34: правила папки для делегатов, проверки адреса/типа/дубля при сохранении хоста.
/// </summary>
public sealed partial class WebSession
{
    /// <summary>Действующие правила папки (ближайший предок с записью).</summary>
    public FolderPolicy? EffectivePolicy(string folderId) =>
        _store.EffectiveFolderPolicy(folderId, _allFolders.Count > 0 ? _allFolders : Folders);

    /// <summary>Действующие правила и откуда они: "" — свои у этой папки, иначе путь папки-предка; null — правил нет нигде выше.</summary>
    public (FolderPolicy Policy, string From)? PolicySource(string folderId)
    {
        var all = _allFolders.Count > 0 ? _allFolders : Folders;
        for (var id = folderId; !string.IsNullOrEmpty(id); id = all.FirstOrDefault(f => f.Id == id)?.ParentId ?? "")
            if (_store.LoadFolderPolicy(id) is { } p) return (p, id == folderId ? "" : FolderPath(id));
        return null;
    }

    /// <summary>Неверные записи подсетей (не CIDR) — чтобы не сохранить правило, которое молча ничего не пускает. Один адрес — как 10.0.0.5/32.</summary>
    public static List<string> BadSubnets(IEnumerable<string> subnets) =>
        subnets.Where(s => !BrowserAllowlist.TryParseCidr(s, out _, out _)).ToList();

    /// <summary>Подсказка в окне «Хост» для делегата (и админа — что задано папке).</summary>
    public string PolicyHint(string folderId) => EffectivePolicy(folderId)?.HintText() ?? "";

    /// <summary>Правила самой папки (без наследования) — для окна «Папка» админа.</summary>
    public FolderPolicy? OwnFolderPolicy(string folderId) => _store.LoadFolderPolicy(folderId);

    /// <summary>Сохранить правила папки — только hosts.edit на «всё» (админ Inventory).</summary>
    public bool SaveFolderPolicy(string folderId, FolderPolicy? policy)
    {
        if (!AllowedOnFolder(Perm.HostsEdit, folderId.Length > 0 ? folderId : "", "папка: правила для делегатов")) return false;
        if (folderId.Length == 0) { Warn("Правила задают папке, не корню."); return false; }
        if (policy is not null && BadSubnets(policy.Subnets) is { Count: > 0 } bad)
        {
            Warn($"Не подсеть: {string.Join(", ", bad)}. Пишите как 192.168.0.0/24, один адрес — 192.168.0.5/32. Правила не сохранены.");
            return false;
        }
        _store.SaveFolderPolicy(folderId, policy);
        _audit.Write(Who, "папка: правила", FolderPath(folderId) + ": " + (policy is null || policy.IsEmpty ? "сняты" : policy.HintText()));
        Notify();
        return true;
    }

    /// <summary>Право inv.hosts или hosts.edit — с аудитом при отказе.</summary>
    private bool AllowedEditHost(StoredHost h, string what)
    {
        if (CanEditHost(h)) return true;
        Deny(Perm.InvHosts, $"{what}: {h.Config.Title}");
        return false;
    }

    private bool AllowedEditHostsIn(string folderId, string what)
    {
        if (CanEditHostsIn(folderId)) return true;
        Deny(Perm.InvHosts, what);
        return false;
    }

    private bool AllowedManageFoldersIn(string folderId, string what)
    {
        if (CanManageFoldersIn(folderId)) return true;
        Deny(Perm.InvFolders, what);
        return false;
    }

    /// <summary>Отказ по правилам папки — в аудит через Deny с причиной.</summary>
    private void DenyPolicy(string what, string reason)
    {
        _audit.Write(Who, "отказ: нет права", $"{what}: {reason} (нужно {Perm.InvHosts}, роли: {User.RolesText})");
        Warn(reason);
    }

    /// <summary>
    /// Проверки адреса/типа/дубля. Для делегата — ошибки (отказ); для админа — предупреждения.
    /// null — ок (или только предупреждения уже показаны через Warn).
    /// </summary>
    private string? CheckHostPolicy(StoredHost h, bool isAdmin, out List<string> warnings)
    {
        warnings = new();
        var folderId = h.Config.FolderId;
        var policy = EffectivePolicy(folderId);
        var kind = h.IsWindows ? FolderPolicy.KindWindows
            : h.IsNetwork ? FolderPolicy.KindNetwork
            : FolderPolicy.KindLinux;
        var kindLabel = h.IsWindows ? "Windows" : h.IsNetwork ? "Сетевые устройства" : "Linux";
        var host = (h.Config.Host ?? "").Trim();

        if (policy is null)
        {
            if (isAdmin) return null; // админ без правил — без предупреждения
            return "В этой папке нет правил для делегатов — завести хост нельзя. Обратитесь к администратору.";
        }

        if (!policy.Kinds.Contains(kind, StringComparer.OrdinalIgnoreCase))
        {
            var msg = $"Тип «{kindLabel}» в этой папке не разрешён.";
            if (isAdmin) warnings.Add(msg); else return msg;
        }

        if (host.Length == 0) return null; // пустой адрес отловит форма

        if (IsForbiddenAddress(host, out var forbidReason))
        {
            if (isAdmin) warnings.Add(forbidReason); else return forbidReason;
        }

        var addrErr = CheckAddressAgainstPolicy(host, policy);
        if (addrErr is not null)
        {
            if (isAdmin) warnings.Add(addrErr); else return addrErr;
        }

        // дубль: любой другой хост в базе (включая невидимые)
        var norm = NormalizeAddress(host);
        var dup = _store.LoadHosts().FirstOrDefault(x => x.Id != h.Id &&
            string.Equals(NormalizeAddress(x.Config.Host), norm, StringComparison.Ordinal));
        if (dup is not null)
        {
            const string msg = "Адрес уже заведён в LinuxOps — обратитесь к администратору";
            if (isAdmin) warnings.Add(msg); else return msg;
        }

        return null;
    }

    private static string NormalizeAddress(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>localhost, loopback, адреса самого сервера — всегда отказ.</summary>
    private static bool IsForbiddenAddress(string host, out string reason)
    {
        reason = "";
        var h = host.Trim().TrimEnd('.');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("localhost.localdomain", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Адрес localhost запрещён.";
            return true;
        }
        if (IPAddress.TryParse(h.Trim('[', ']'), out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            // 0.0.0.0 и «::» в Linux — тоже этот же сервер
            if (IPAddress.IsLoopback(ip) || IsIpv4LoopbackNet(ip) || ip.Equals(IPAddress.IPv6Any) || IsIpv4ZeroNet(ip))
            {
                reason = "Адрес loopback запрещён.";
                return true;
            }
            if (LocalServerAddresses().Contains(ip))
            {
                reason = "Адрес самого сервера LinuxOps запрещён.";
                return true;
            }
        }
        return false;
    }

    private static bool IsIpv4LoopbackNet(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 127;
    }

    private static bool IsIpv4ZeroNet(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes()[0] == 0;

    private static HashSet<IPAddress>? _localIps;
    private static HashSet<IPAddress> LocalServerAddresses()
    {
        if (_localIps is not null) return _localIps;
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    set.Add(ua.Address);
            }
        }
        catch { /* нет сети — список пуст */ }
        _localIps = set;
        return set;
    }

    /// <summary>IP — в Subnets; имя — суффикс; при заданных подсетях — DNS и все адреса в подсетях.</summary>
    private static string? CheckAddressAgainstPolicy(string host, FolderPolicy policy)
    {
        if (IPAddress.TryParse(host.Trim(), out var ip))
        {
            if (policy.Subnets.Count == 0) return "В правилах папки нет подсетей — IP завести нельзя.";
            if (!IpInAnySubnet(ip, policy.Subnets)) return $"Адрес {host} вне разрешённых подсетей.";
            return null;
        }

        // имя
        if (policy.DnsSuffixes.Count == 0) return "В правилах папки нет DNS-суффиксов — имя завести нельзя.";
        if (!MatchesAnySuffix(host, policy.DnsSuffixes))
            return $"Имя «{host}» не заканчивается на разрешённый DNS-суффикс.";

        IPAddress[] addrs;
        if (policy.Subnets.Count == 0)
        {
            // только суффикс: имя может и не разрешаться сейчас, но если разрешилось — не в loopback и не на сам сервер
            try { addrs = Dns.GetHostAddresses(host.Trim()); } catch { return null; }
            foreach (var a in addrs)
                if (IsForbiddenAddress(a.ToString(), out var fr0)) return fr0;
            return null;
        }

        try { addrs = Dns.GetHostAddresses(host.Trim()); }
        catch (Exception ex) { return $"Имя «{host}» не разрешилось в DNS: {ex.Message}"; }
        if (addrs.Length == 0) return $"Имя «{host}» не разрешилось в DNS.";
        foreach (var a in addrs)
        {
            if (IsForbiddenAddress(a.ToString(), out var fr)) return fr;
            if (!IpInAnySubnet(a, policy.Subnets))
                return $"Адрес {a} (из DNS для «{host}») вне разрешённых подсетей.";
        }
        return null;
    }

    private static bool MatchesAnySuffix(string host, IReadOnlyList<string> suffixes)
    {
        var h = NormalizeAddress(host);
        foreach (var s in suffixes)
        {
            var suf = s.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
            if (suf.Length == 0) continue;
            if (h == suf || h.EndsWith("." + suf, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IpInAnySubnet(IPAddress ip, IReadOnlyList<string> subnets)
    {
        foreach (var s in subnets)
        {
            if (BrowserAllowlist.TryParseCidr(s, out var net, out var prefix) && BrowserAllowlist.IpInCidr(ip, net, prefix))
                return true;
        }
        return false;
    }
}
