using System.IO;
using System.Text.Json;

namespace LinuxOps.Services;

/// <summary>Отметка «Не касается нас»: CVE (пусто — вся строка) продукта на хосте, пока там та же версия.</summary>
public sealed record VulnAccept(string Host, string Where, string Product, string Version, string Cve, string Reason, DateTime At);

/// <summary>
/// Настольная: отметки «Не касается нас» — файл LinuxOps.vuln-accepts.json рядом с настройками; каждая отметка и снятие —
/// записью в History. Действует, пока на хосте та же версия продукта (ключ — хост, где, продукт, версия).
/// </summary>
public static class VulnAcceptStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping // причины — читаемо в файле
    };
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(DefaultsStore.AppDirectory, "LinuxOps.vuln-accepts.json");

    public static List<VulnAccept> Load()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<VulnAccept>>(File.ReadAllText(FilePath), Json) ?? new() : new();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                CrashLog.Write("Отметки «Не касается» не прочитаны", ex);
                return new();
            }
        }
    }

    private static void Save(List<VulnAccept> all)
    {
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(all, Json));
        File.Move(FilePath + ".tmp", FilePath, overwrite: true);
    }

    private static bool Same(VulnAccept a, string host, VersionItem i) =>
        string.Equals(a.Host, host, StringComparison.OrdinalIgnoreCase) && a.Where == i.WhereText && a.Product == i.ProductText && a.Version == i.Version;

    /// <summary>Разложить отметки по строкам отчёта (после каждой проверки и после изменения отметок).</summary>
    public static void Apply(VersionReport r, IEnumerable<VulnAccept>? all = null)
    {
        var list = (all ?? Load()).Where(a => string.Equals(a.Host, r.Host, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var i in r.Items)
        {
            var mine = list.Where(a => Same(a, r.Host, i)).ToList();
            i.Accepted.Clear();
            foreach (var a in mine.Where(a => a.Cve.Length > 0)) i.Accepted.Add(a.Cve);
            i.RowAccepted = mine.Any(a => a.Cve.Length == 0);
            i.AcceptNote = mine.Count == 0 ? ""
                : "не касается: " + string.Join("; ", mine.GroupBy(a => a.Reason).Select(g =>
                    $"{g.Key} ({string.Join(", ", g.Select(a => a.Cve.Length == 0 ? "строка" : a.Cve))}, {g.Max(a => a.At):dd.MM.yyyy})"));
            i.Refresh();
        }
    }

    /// <summary>Отметить CVE строки (пустая строка в списке — вся строка). Запись — в History.</summary>
    public static void Add(string host, VersionItem i, IReadOnlyCollection<string> cves, string reason)
    {
        lock (Gate)
        {
            var all = Load();
            foreach (var cve in cves.Distinct())
            {
                all.RemoveAll(a => Same(a, host, i) && a.Cve == cve);
                all.Add(new VulnAccept(host, i.WhereText, i.ProductText, i.Version, cve, reason, DateTime.Now));
            }
            Save(all);
        }
        Log(host, "Не касается нас", i, string.Join(", ", cves.Select(c => c.Length == 0 ? "вся строка" : c)) + "; причина: " + reason);
    }

    /// <summary>Снять все отметки строки (этой версии).</summary>
    public static void RemoveRow(string host, VersionItem i)
    {
        List<VulnAccept> gone;
        lock (Gate)
        {
            var all = Load();
            gone = all.Where(a => Same(a, host, i)).ToList();
            if (gone.Count == 0) return;
            all.RemoveAll(a => Same(a, host, i));
            Save(all);
        }
        Log(host, "Отметка «Не касается» снята", i, string.Join("; ", gone.Select(a => $"{(a.Cve.Length == 0 ? "вся строка" : a.Cve)} ({a.Reason})")));
    }

    private static void Log(string host, string what, VersionItem i, string detail)
    {
        try
        {
            HistoryStore.Append(new[]
            {
                new HistoryEntry
                {
                    Mode = "отметка", Host = host, Action = $"Версии ПО: {what}", Status = "OK",
                    Preview = $"{(i.Container.Length == 0 ? "" : i.Container + ": ")}{i.ProductText} {i.Version}",
                    Detail = $"{(i.Container.Length == 0 ? "" : i.Container + ": ")}{i.ProductText} {i.Version} — {detail}"
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write("History: отметка «Не касается» не записана", ex);
        }
    }
}
