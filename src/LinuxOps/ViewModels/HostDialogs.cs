using System.Windows;
using LinuxOps.Models;
using LinuxOps.Services.Net;

namespace LinuxOps.ViewModels;

/// <summary>Добавить / изменить / дублировать / удалить ресурс Inventory (хост Linux, vCenter или хост Windows).</summary>
internal static class HostDialogs
{
    public static bool TryAdd(Window owner, AppSession session, string? folderId = null)
    {
        var dlg = new HostEditWindow { Owner = owner };
        if (dlg.ShowDialog() != true) return false;
        dlg.Result.IsSelected = true;
        dlg.Result.FolderId = folderId ?? "";
        session.Hosts.Add(dlg.Result);
        session.Persist();
        return true;
    }

    public static bool TryAddVCenter(Window owner, AppSession session, string? folderId = null)
    {
        var dlg = new VCenterEditWindow { Owner = owner };
        if (dlg.ShowDialog() != true) return false;
        dlg.Result.FolderId = folderId ?? "";
        session.VCenters.Add(dlg.Result);
        session.Persist();
        return true;
    }

    public static bool TryAddWindows(Window owner, AppSession session, string? folderId = null)
    {
        var dlg = new WindowsHostEditWindow { Owner = owner };
        if (dlg.ShowDialog() != true) return false;
        dlg.Result.FolderId = folderId ?? "";
        session.WindowsHosts.Add(dlg.Result);
        session.Persist();
        return true;
    }

    public static bool TryEdit(Window owner, AppSession session, IInventoryItem item)
    {
        switch (item)
        {
            case WindowsHost win:
            {
                var dlg = new WindowsHostEditWindow(win) { Owner = owner };
                if (dlg.ShowDialog() != true) return false;
                var idx = session.WindowsHosts.IndexOf(win);
                if (idx >= 0) session.WindowsHosts[idx] = dlg.Result;
                break;
            }
            case HostConfig host:
            {
                var dlg = new HostEditWindow(host) { Owner = owner };
                if (dlg.ShowDialog() != true) return false;
                var idx = session.Hosts.IndexOf(host);
                if (idx >= 0) session.Hosts[idx] = dlg.Result;
                // снимки конфигов лежат в папке по имени/адресу/порту — переименовали хост, история едет за ним
                if (host.IsNetwork && dlg.Result.IsNetwork) NetConfigStore.MoveHost(host, dlg.Result);
                break;
            }
            case VCenterProfile vc:
            {
                var dlg = new VCenterEditWindow(vc) { Owner = owner };
                if (dlg.ShowDialog() != true) return false;
                var idx = session.VCenters.IndexOf(vc);
                if (idx >= 0) session.VCenters[idx] = dlg.Result;
                break;
            }
            default:
                return false;
        }

        session.Persist();
        return true;
    }

    public static bool TryDuplicate(Window owner, AppSession session, IInventoryItem item)
    {
        switch (item)
        {
            case HostConfig host:
            {
                var copy = new HostConfig
                {
                    Name = NextName(session, string.IsNullOrWhiteSpace(host.Name) ? host.Host : host.Name),
                    Host = host.Host,
                    Port = host.Port,
                    Username = host.Username,
                    Auth = host.Auth,
                    PrivateKeyPath = host.PrivateKeyPath,
                    Password = host.Password,
                    EnablePassword = host.EnablePassword,
                    UseSudo = host.UseSudo,
                    DistroHint = host.DistroHint,
                    IsSelected = true,
                    FolderId = host.FolderId
                };
                var dlg = new HostEditWindow(copy) { Owner = owner, Title = host.IsNetwork ? "Дублировать сетевое устройство" : "Дублировать хост" };
                if (dlg.ShowDialog() != true) return false;
                dlg.Result.IsSelected = true;
                session.Hosts.Add(dlg.Result);
                break;
            }
            case VCenterProfile vc:
            {
                var copy = new VCenterProfile
                {
                    Name = NextName(session, vc.Title), Server = vc.Server, User = vc.User, IgnoreCert = vc.IgnoreCert,
                    FolderId = vc.FolderId
                };
                var dlg = new VCenterEditWindow(copy) { Owner = owner, Title = "Дублировать vCenter" };
                if (dlg.ShowDialog() != true) return false;
                session.VCenters.Add(dlg.Result);
                break;
            }
            case WindowsHost win:
            {
                var copy = new WindowsHost
                {
                    Name = NextName(session, win.Title), Host = win.Host, Port = win.Port, User = win.User, Auth = win.Auth,
                    AdminConsole = win.AdminConsole, RedirectDrives = win.RedirectDrives, RedirectPrinters = win.RedirectPrinters,
                    FolderId = win.FolderId
                };
                var dlg = new WindowsHostEditWindow(copy) { Owner = owner, Title = "Дублировать хост Windows" };
                if (dlg.ShowDialog() != true) return false;
                session.WindowsHosts.Add(dlg.Result);
                break;
            }
            default:
                return false;
        }

        session.Persist();
        return true;
    }

    private static string NextName(AppSession session, string baseName)
    {
        var names = session.AllItems.Select(h => h.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 2; ; n++)
        {
            var candidate = baseName + "-" + n;
            if (!names.Contains(candidate)) return candidate;
        }
    }

    public static bool TryRemove(Window owner, AppSession session, IInventoryItem item)
    {
        if (!AppDialog.Confirm(owner, $"Удалить {item.Display}?"))
            return false;
        if (item is HostConfig h)
        {
            if (h.IsNetwork && NetConfigStore.List(h).Count > 0)
            {
                if (AppDialog.Confirm(owner, "Удалить также снимки конфигурации этого устройства с диска?", "Снимки конфигов"))
                    NetConfigStore.DeleteHost(h);
            }
            session.Hosts.Remove(h);
        }
        else if (item is VCenterProfile v) session.VCenters.Remove(v);
        else if (item is WindowsHost w) session.WindowsHosts.Remove(w);
        session.Persist();
        return true;
    }

    public static void OpenNetConfig(Window owner, HostConfig host)
    {
        if (!host.IsNetwork)
        {
            AppDialog.Info(owner, "Конфигурация — только для сетевых устройств.");
            return;
        }
        new NetConfigWindow(host) { Owner = owner }.ShowDialog();
    }

    public static async Task SnapNetFolderAsync(Window owner, AppSession session, HostFolder folder)
    {
        var hosts = session.NetworkHostsIn(folder).ToList();
        if (hosts.Count == 0)
        {
            AppDialog.Info(owner, "В этой папке (и вложенных) нет сетевых устройств.");
            return;
        }
        await SnapNetHostsAsync(owner, hosts, $"в «{folder.Name}»");
    }

    public static async Task SnapNetHostsAsync(Window owner, IReadOnlyList<HostConfig> hosts, string where)
    {
        var neu = 0; var same = 0; var fail = 0;
        string? lastError = null;
        foreach (var h in hosts)
        {
            try
            {
                var body = await Task.Run(() => NetSsh.ReadConfig(h, h.NetVendor, h.EnablePassword));
                var (ok, text, snap) = NetConfigStore.Snap(h, body);
                if (!ok) { fail++; lastError = $"{h.Title}: {text}"; }
                else if (snap is null) same++;
                else neu++;
            }
            catch (Exception ex)
            {
                fail++;
                lastError = $"{h.Title}: {ex.Message}";
                try { NetConfigStore.SetLastError(h, ex.Message); } catch { /* диск — не повод терять итог */ }
            }
        }
        var msg = $"Снимки {where}: новых {neu}, без изменений {same}, ошибок {fail}.";
        if (lastError is not null) msg += (fail > 1 ? "\n\nПоследняя ошибка — " : "\n\n") + lastError;
        AppDialog.Info(owner, msg, "Снять конфиги");
    }

    public static bool TryAddFolder(Window owner, AppSession session, string? parentId)
    {
        var where = string.IsNullOrEmpty(parentId) ? "" : $" в «{session.PathOf(parentId)}»";
        var name = AppDialog.AskText(owner, $"Имя новой папки{where}:", "Новая папка", "Папка");
        if (name is null) return false;
        session.AddFolder(name, parentId);
        return true;
    }

    public static bool TryRenameFolder(Window owner, AppSession session, HostFolder folder)
    {
        var name = AppDialog.AskText(owner, "Новое имя папки:", folder.Name, "Папка");
        if (name is null || name == folder.Name) return false;
        folder.Name = name;
        session.Commit();
        return true;
    }

    private static string Plural(int n, string one, string few, string many)
        => (n % 10 == 1 && n % 100 != 11) ? one : (n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14) ? few : many;

    public static bool TryRemoveFolder(Window owner, AppSession session, HostFolder folder)
    {
        var n = session.CountIn(folder);
        var up = session.PathOf(folder.ParentId);
        var msg = n == 0 && session.Folders.All(f => f.ParentId != folder.Id)
            ? $"Удалить пустую папку «{folder.Name}»?"
            : $"Удалить папку «{folder.Name}»? Всё, что в ней ({n} {Plural(n, "ресурс", "ресурса", "ресурсов")} и вложенные папки), переедет в «{up}» — сами ресурсы не удаляются.";
        if (!AppDialog.Confirm(owner, msg, "Папка")) return false;
        session.DeleteFolder(folder);
        return true;
    }
}
