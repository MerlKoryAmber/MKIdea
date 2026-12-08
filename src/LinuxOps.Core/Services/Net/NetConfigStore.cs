using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxOps.Models;

namespace LinuxOps.Services.Net;

/// <summary>Метаданные снимка конфига (рядом с зашифрованным .cfg).</summary>
public sealed class NetConfigSnapInfo
{
    public string Path { get; init; } = "";
    public string MetaPath { get; init; } = "";
    public DateTime At { get; init; }
    public string Hash { get; init; } = "";
    public int Size { get; init; }
    public string Stamp { get; init; } = "";
}

/// <summary>
/// Снимки конфигов сетевых устройств на диске рядом с настройками:
/// &lt;root&gt;\&lt;hostKey&gt;\&lt;yyyyMMdd-HHmmss&gt;.cfg (DPAPI) + .meta.json.
/// </summary>
public static class NetConfigStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly Regex BadChars = new(@"[^\w\-.]+", RegexOptions.Compiled);

    public static string RootDir
    {
        get
        {
            var custom = DefaultsStore.NetConfigPath;
            if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim().TrimEnd('\\', '/');
            return Path.Combine(DefaultsStore.AppDirectory, "netconfigs");
        }
    }

    public static string HostKey(HostConfig host)
    {
        var raw = $"{host.Title}_{host.Host}_{host.Port}";
        var key = BadChars.Replace(raw, "_").Trim('_');
        return key.Length > 0 ? key : "host";
    }

    public static string HostDir(HostConfig host) => Path.Combine(RootDir, HostKey(host));

    /// <summary>Хост переименован или сменил адрес/порт: перенести его снимки (если у нового ключа своих нет).</summary>
    public static void MoveHost(HostConfig before, HostConfig after)
    {
        var from = HostDir(before);
        var to = HostDir(after);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(from) || Directory.Exists(to)) return;
        try { Directory.Move(from, to); } catch { /* снимки остаются под старым именем */ }
    }

    public static List<NetConfigSnapInfo> List(HostConfig host)
    {
        var dir = HostDir(host);
        if (!Directory.Exists(dir)) return new();
        var list = new List<NetConfigSnapInfo>();
        foreach (var cfg in Directory.EnumerateFiles(dir, "*.cfg"))
        {
            var stamp = Path.GetFileNameWithoutExtension(cfg);
            var metaPath = Path.ChangeExtension(cfg, ".meta.json");
            var at = TryParseStamp(stamp) ?? File.GetLastWriteTime(cfg);
            var hash = "";
            var size = 0;
            if (File.Exists(metaPath))
            {
                try
                {
                    var meta = JsonSerializer.Deserialize<MetaFile>(File.ReadAllText(metaPath), Json);
                    if (meta is not null)
                    {
                        hash = meta.Hash ?? "";
                        size = meta.Size;
                        if (meta.At is { } t) at = t;
                    }
                }
                catch { /* битый meta — всё равно показать файл */ }
            }
            if (size <= 0)
                try { size = (int)new FileInfo(cfg).Length; } catch { /* ignore */ }
            list.Add(new NetConfigSnapInfo
            {
                Path = cfg, MetaPath = metaPath, At = at, Hash = hash, Size = size, Stamp = stamp
            });
        }
        return list.OrderByDescending(x => x.At).ToList();
    }

    public static string? LastError(HostConfig host)
    {
        var path = Path.Combine(HostDir(host), "last-error.txt");
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    public static void SetLastError(HostConfig host, string? error)
    {
        var dir = HostDir(host);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "last-error.txt");
        if (string.IsNullOrWhiteSpace(error))
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
            return;
        }
        File.WriteAllText(path, error.Trim() + "\n");
    }

    /// <summary>Снять и сохранить, если хеш изменился. Чистка по сроку — здесь же.</summary>
    public static (bool Ok, string Text, NetConfigSnapInfo? Snap) Snap(HostConfig host, string body)
    {
        try
        {
            var vendor = host.NetVendor;
            var norm = NetConfigNorm.Normalize(vendor, body);
            var hash = NetConfigNorm.Hash(norm);
            var existing = List(host);
            if (existing.Count > 0 && string.Equals(existing[0].Hash, hash, StringComparison.OrdinalIgnoreCase))
            {
                SetLastError(host, null);
                Purge(host, existing);
                return (true, "Без изменений — новая версия не создана.", null);
            }

            var dir = HostDir(host);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var cfgPath = Path.Combine(dir, stamp + ".cfg");
            var metaPath = Path.Combine(dir, stamp + ".meta.json");
            File.WriteAllText(cfgPath, DefaultsStore.Protect(body), Encoding.UTF8);
            var meta = new MetaFile { Hash = hash, Size = Encoding.UTF8.GetByteCount(body), At = DateTime.Now };
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, Json));
            SetLastError(host, null);
            var snap = new NetConfigSnapInfo
            {
                Path = cfgPath, MetaPath = metaPath, At = meta.At!.Value, Hash = hash, Size = meta.Size, Stamp = stamp
            };
            Purge(host, List(host));
            return (true, "Снята новая версия.", snap);
        }
        catch (Exception ex)
        {
            SetLastError(host, ex.Message);
            return (false, ex.Message, null);
        }
    }

    public static string ReadBody(NetConfigSnapInfo snap)
    {
        var raw = File.ReadAllText(snap.Path);
        return DefaultsStore.Unprotect(raw);
    }

    public static void DeleteHost(HostConfig host)
    {
        var dir = HostDir(host);
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); }
        catch { /* каталог мог быть занят */ }
    }

    public static void Purge(HostConfig host, List<NetConfigSnapInfo>? listed = null)
    {
        var days = DefaultsStore.NetConfigRetentionDays;
        if (days <= 0) return;
        var list = listed ?? List(host);
        if (list.Count <= 1) return;
        var keepNewest = list[0];
        var cut = DateTime.Now.Date.AddDays(-days);
        foreach (var s in list.Skip(1).Where(s => s.At.Date < cut))
        {
            try { if (File.Exists(s.Path)) File.Delete(s.Path); } catch { /* ignore */ }
            try { if (File.Exists(s.MetaPath)) File.Delete(s.MetaPath); } catch { /* ignore */ }
        }
        _ = keepNewest;
    }

    private static DateTime? TryParseStamp(string stamp)
    {
        if (DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", null,
                System.Globalization.DateTimeStyles.None, out var at))
            return at;
        return null;
    }

    private sealed class MetaFile
    {
        public string? Hash { get; set; }
        public int Size { get; set; }
        public DateTime? At { get; set; }
    }
}
