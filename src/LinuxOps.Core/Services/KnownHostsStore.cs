using System.IO;
using System.Text.Json;

namespace LinuxOps.Services;

public sealed class KnownHostRecord
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Fingerprint { get; set; } = "";
}

public static class KnownHostsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();

    public static string PathFile { get; } = Path.Combine(
        Path.GetDirectoryName(DefaultsStore.DefaultsPath) ?? AppContext.BaseDirectory,
        "known_hosts.json");

    public static string? Find(string host, int port)
    {
        lock (Gate)
        {
            return Load().FirstOrDefault(x =>
                x.Port == port && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase))?.Fingerprint;
        }
    }

    public static void Remember(string host, int port, string fingerprint)
    {
        lock (Gate)
        {
            var list = Load();
            list.RemoveAll(x => x.Port == port && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase));
            list.Add(new KnownHostRecord { Host = host, Port = port, Fingerprint = fingerprint });
            File.WriteAllText(PathFile, JsonSerializer.Serialize(list, JsonOptions));
        }
    }

    /// <summary>Убрать запись (смена IP не удалась — временный отпечаток нового адреса больше не нужен).</summary>
    public static void Forget(string host, int port)
    {
        lock (Gate)
        {
            var list = Load();
            if (list.RemoveAll(x => x.Port == port && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)) > 0)
                File.WriteAllText(PathFile, JsonSerializer.Serialize(list, JsonOptions));
        }
    }

    /// <summary>Перенести отпечаток со старого адреса на новый (смена IP хоста).</summary>
    public static void Move(string oldHost, int oldPort, string newHost, int newPort)
    {
        lock (Gate)
        {
            var list = Load();
            var old = list.FirstOrDefault(x =>
                x.Port == oldPort && string.Equals(x.Host, oldHost, StringComparison.OrdinalIgnoreCase));
            if (old is null) return;
            list.RemoveAll(x =>
                (x.Port == oldPort && string.Equals(x.Host, oldHost, StringComparison.OrdinalIgnoreCase))
                || (x.Port == newPort && string.Equals(x.Host, newHost, StringComparison.OrdinalIgnoreCase)));
            list.Add(new KnownHostRecord { Host = newHost, Port = newPort, Fingerprint = old.Fingerprint });
            File.WriteAllText(PathFile, JsonSerializer.Serialize(list, JsonOptions));
        }
    }

    private static List<KnownHostRecord> Load()
    {
        try
        {
            if (!File.Exists(PathFile)) return new List<KnownHostRecord>();
            return JsonSerializer.Deserialize<List<KnownHostRecord>>(File.ReadAllText(PathFile), JsonOptions)
                   ?? new List<KnownHostRecord>();
        }
        catch
        {
            return new List<KnownHostRecord>();
        }
    }
}
