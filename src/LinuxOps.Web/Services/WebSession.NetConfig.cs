using System.Text;
using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Net;

namespace LinuxOps.Web.Services;

/// <summary>Снимки конфигураций сетевых устройств (0.7.36): право net.config.</summary>
public sealed partial class WebSession
{
    public List<NetConfigSnap> ListNetConfigs(StoredHost h)
    {
        if (!h.IsNetwork) return new();
        if (!CanOn(Perm.NetConfig, h)) return new();
        return _store.ListNetConfigs(h.Id);
    }

    public (string Error, string At) NetConfigLastError(StoredHost h) => _store.NetConfigError(h.Id);

    public async Task<(bool Ok, string Text, NetConfigSnap? Snap)> SnapNetConfigAsync(StoredHost h)
    {
        if (!h.IsNetwork) return (false, "Снимок конфига — только для сетевых устройств.", null);
        if (!AllowedOn(Perm.NetConfig, h, "конфиг: снять")) return (false, "Нет права «Конфиги сетевых устройств».", null);
        WebPrompts.Channel.Value = Prompts;
        try
        {
            var cfg = _store.ForConnect(h);
            var enable = _store.SecretOf(h.Id, "enable");
            var body = await Task.Run(() => NetSsh.ReadConfig(cfg, h.NetVendor, enable));
            var norm = NetConfigNorm.Normalize(h.NetVendor, body);
            var hash = NetConfigNorm.Hash(norm);
            var snap = _store.AddNetConfigIfChanged(h.Id, Who, body, hash);
            if (snap is null)
            {
                // без изменений — в аудит не каждый день при расписании; вручную — короткое сообщение
                return (true, "Без изменений — новая версия не создана.", null);
            }
            _audit.Write(Who, "конфиг: снимок", $"{h.Config.Title}: версия {snap.Id}, {snap.Size} байт");
            Notify();
            return (true, $"Снято: версия от {snap.At:dd.MM.yyyy HH:mm}, {snap.Size} байт.", snap);
        }
        catch (Exception ex)
        {
            _store.SetNetConfigError(h.Id, ex.Message);
            _audit.Write(Who, "конфиг: ошибка снимка", $"{h.Config.Title}: {ex.Message}");
            return (false, ex.Message, null);
        }
    }

    /// <summary>Снять сейчас по папке (и вложенным): сетевые хосты с правом net.config.</summary>
    public async Task<string> SnapNetConfigsInFolderAsync(string folderId)
    {
        if (!Can(Perm.NetConfig) && !Can(Perm.HostsEdit)) return "Нет права «Конфиги сетевых устройств».";
        var hosts = Hosts.Where(h => h.IsNetwork && CanOn(Perm.NetConfig, h)
            && (folderId.Length == 0 || h.Config.FolderId == folderId || Under(h.Config.FolderId, folderId))).ToList();
        if (hosts.Count == 0) return "Нет сетевых устройств с правом net.config в этой папке.";
        int ok = 0, same = 0, fail = 0;
        foreach (var h in hosts)
        {
            var (good, text, snap) = await SnapNetConfigAsync(h);
            if (!good) fail++;
            else if (snap is null) same++;
            else ok++;
        }
        var msg = $"снято новых: {ok}, без изменений: {same}" + (fail > 0 ? $", ошибок: {fail}" : "");
        _audit.Write(Who, "конфиг: снять папку", FolderPath(folderId) + ": " + msg);
        return msg;
    }

    public NetConfigSnap? ViewNetConfig(StoredHost h, long id)
    {
        if (!h.IsNetwork || !AllowedOn(Perm.NetConfig, h, "конфиг: просмотр")) return null;
        var snap = _store.GetNetConfig(id);
        if (snap is null || snap.HostId != h.Id) return null;
        _audit.Write(Who, "конфиг: просмотр", $"{h.Config.Title}: версия {id} от {snap.At:yyyy-MM-dd HH:mm}");
        return snap;
    }

    public (NetConfigSnap? A, NetConfigSnap? B, List<(string Kind, string Text)> Diff)? DiffNetConfigs(StoredHost h, long idA, long idB)
    {
        if (!h.IsNetwork || !AllowedOn(Perm.NetConfig, h, "конфиг: сравнение")) return null;
        var a = _store.GetNetConfig(idA);
        var b = _store.GetNetConfig(idB);
        if (a is null || b is null || a.HostId != h.Id || b.HostId != h.Id) return null;
        var left = NetConfigNorm.Normalize(h.NetVendor, a.Body);
        var right = NetConfigNorm.Normalize(h.NetVendor, b.Body);
        _audit.Write(Who, "конфиг: сравнение", $"{h.Config.Title}: {idA} ↔ {idB}");
        return (a, b, NetConfigNorm.Diff(left, right));
    }

    public (string? Name, byte[]? Bytes) DownloadNetConfig(StoredHost h, long id)
    {
        if (!h.IsNetwork || !AllowedOn(Perm.NetConfig, h, "конфиг: скачать")) return (null, null);
        var snap = _store.GetNetConfig(id);
        if (snap is null || snap.HostId != h.Id) return (null, null);
        _audit.Write(Who, "конфиг: скачивание", $"{h.Config.Title}: версия {id} от {snap.At:yyyy-MM-dd HH:mm}");
        var name = $"{Sanitize(h.Config.Title)}_{snap.At:yyyyMMdd_HHmm}.txt";
        return (name, Encoding.UTF8.GetBytes(snap.Body));
    }

    private static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        return string.Concat(s.Select(ch => bad.Contains(ch) ? '_' : ch));
    }
}
