using System.Text.Json;
using LinuxOps.Services;

namespace LinuxOps.Web.Services;

/// <summary>Строка сводки: что требует внимания на хосте (CVE «закрыть сейчас», обновления безопасности, ветка без поддержки).</summary>
public sealed record FleetItem(string Where, string Product, string Version, string Update, bool Security, string Cve, string CveIds, string State, string Severity)
{
    /// <summary>now — обновить сейчас; plan — плановое. Пусто — снимок до 0.7.40 (группа по <see cref="Cve"/>).</summary>
    public string Group { get; init; } = "";
    /// <summary>CVE, срочные по оценке, но программа недоступна из сети — в план.</summary>
    public string PlanIds { get; init; } = "";
    /// <summary>Доступность из сети: «слушает 0.0.0.0:443», «не запущен», «порты контейнера наружу не проброшены».</summary>
    public string Why { get; init; } = "";
    public string Exposure { get; init; } = "";
    /// <summary>Своё состояние строки без CVE: bad/warn — обновление, ветка без поддержки; пусто — снимок до 0.7.40.</summary>
    public string Base { get; init; } = "";
}

/// <summary>Отметка «Не касается нас»: CVE (или вся строка — Cve пустой) продукта на хосте, пока там та же версия.</summary>
public sealed record FleetAccept(long Id, string HostId, string Where, string Product, string Version, string Cve, string Reason, string Who, DateTime At);

/// <summary>Строка вкладки после отметок: группа (now / plan / ignored) и какие CVE остались.</summary>
public sealed record FleetRow(FleetItem Item, string Group, List<string> Now, List<string> Plan, List<FleetAccept> Accepted)
{
    /// <summary>Есть что показать помимо CVE: обновление, ветка без поддержки, CVE не проверены.</summary>
    public bool HasOwnReason => FleetView.OwnReason(Item);
}

/// <summary>Раскладка снимка по группам с учётом отметок «Не касается нас».</summary>
public static class FleetView
{
    public static string[] Ids(string s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool OwnReason(FleetItem i) =>
        i.Security || (i.State ?? "").StartsWith("CVE не проверены", StringComparison.Ordinal)
        || ((i.Base ?? "").Length > 0 ? i.Base is "bad" or "warn" : (i.Cve ?? "").Length == 0 && i.Severity is "bad" or "warn");

    public static bool Matches(FleetAccept a, FleetItem i) =>
        a.Where == i.Where && a.Product == i.Product && a.Version == i.Version;

    public static List<FleetRow> Rows(FleetSnapshot s, IEnumerable<FleetAccept> accepts)
    {
        var mine = accepts.Where(a => a.HostId == s.HostId).ToList();
        var rows = new List<FleetRow>();
        foreach (var i in s.Items)
        {
            var acc = mine.Where(a => Matches(a, i)).ToList();
            var gone = acc.Select(a => a.Cve).ToHashSet(StringComparer.Ordinal);
            var now = Ids(i.CveIds).Where(id => !gone.Contains(id)).ToList();
            var plan = Ids(i.PlanIds).Where(id => !gone.Contains(id)).ToList();
            var rowAccepted = gone.Contains("");
            var group = now.Count > 0 ? "now"
                : plan.Count > 0 || (OwnReason(i) && !rowAccepted) ? "plan"
                : acc.Count > 0 ? "ignored"
                : "plan";
            rows.Add(new FleetRow(i, group, now, plan, acc));
        }
        return rows;
    }

    /// <summary>Сколько разных CVE «обновить сейчас» после отметок.</summary>
    public static int Urgent(List<FleetRow> rows) =>
        rows.Where(r => r.Group == "now").SelectMany(r => r.Now.Select(id => (r.Item.Where, id))).Distinct().Count();
}

/// <summary>Последняя проверка «Версии ПО» хоста — для сводки по парку (Ф2+). Только срочное, полный отчёт — в History.</summary>
public sealed class FleetSnapshot
{
    public string HostId { get; set; } = "";
    public string Host { get; set; } = "";
    public DateTime At { get; set; }
    public string Who { get; set; } = "";
    public string Summary { get; set; } = "";
    public string UpdatesText { get; set; } = "";
    public string CveSummary { get; set; } = "";
    public string Errors { get; set; } = "";
    public int Updates { get; set; }
    public int Security { get; set; }
    public int Urgent { get; set; }
    public int Bad { get; set; }
    public int Warn { get; set; }
    public List<FleetItem> Items { get; set; } = new();

    public static FleetSnapshot From(StoredHost h, VersionReport r, string who) => new()
    {
        HostId = h.Id, Host = h.Config.Title, At = DateTime.Now, Who = who,
        Summary = r.Summary, UpdatesText = r.UpdatesText, CveSummary = r.CveSummary,
        Errors = string.Join("; ", new[] { r.UpdateError, r.CveErrors }.Concat(r.ContainerErrors).Where(e => !string.IsNullOrWhiteSpace(e))),
        Updates = r.Items.Count(i => i.Update.Length > 0),
        Security = r.Items.Count(i => i.SecurityUpdate),
        Urgent = r.CveNowCount,
        Bad = r.BadCount, Warn = r.WarnCount,
        Items = r.Items
            .Where(i => i.CveLevel is "now" or "plan" || i.SecurityUpdate || i.Severity is "bad" or "warn" || i.CveFailed)
            .OrderByDescending(i => i.CveLevel == "now").ThenByDescending(i => i.CveLevel == "plan")
            .ThenByDescending(i => i.Severity == "bad").ThenByDescending(i => i.SecurityUpdate)
            .Select(i => new FleetItem(i.WhereText, i.ProductText, i.Version, i.Update, i.SecurityUpdate, i.CveText,
                string.Join(", ", i.NowCves.Select(c => c.Id)),
                i.CveFailed ? $"CVE не проверены — {i.CveFailShort} · {i.StateText}" : i.StateText,
                i.CveLevel == "now" ? "bad" : i.Severity)
            {
                Group = i.CveLevel == "now" ? "now" : "plan",
                PlanIds = string.Join(", ", i.PlanCves.Select(c => c.Id)),
                Why = i.ExposureText,
                Exposure = i.Exposure,
                Base = i.Severity
            })
            .ToList()
    };
}

public sealed partial class WebStore
{
    private bool _fleetReady;

    private void EnsureFleet()
    {
        if (_fleetReady) return;
        using var c = Open();
        Exec(c, "CREATE TABLE IF NOT EXISTS fleet(host_id TEXT PRIMARY KEY, json TEXT NOT NULL)");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS fleet_accept(
              id INTEGER PRIMARY KEY AUTOINCREMENT, host_id TEXT NOT NULL, where_ TEXT NOT NULL, product TEXT NOT NULL,
              version TEXT NOT NULL, cve TEXT NOT NULL, reason TEXT NOT NULL, who TEXT NOT NULL, at TEXT NOT NULL,
              UNIQUE(host_id, where_, product, version, cve))
            """);
        _fleetReady = true;
    }

    public void SaveFleet(FleetSnapshot s)
    {
        EnsureFleet();
        using var c = Open();
        Exec(c, "INSERT INTO fleet(host_id, json) VALUES($id, $j) ON CONFLICT(host_id) DO UPDATE SET json=$j",
            ("$id", s.HostId), ("$j", JsonSerializer.Serialize(s)));
    }

    public List<FleetSnapshot> LoadFleet()
    {
        EnsureFleet();
        var list = new List<FleetSnapshot>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM fleet";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (JsonSerializer.Deserialize<FleetSnapshot>(r.GetString(0), Json) is { } s) list.Add(s);
        return list;
    }

    public void DeleteFleet(string hostId)
    {
        EnsureFleet();
        using var c = Open();
        Exec(c, "DELETE FROM fleet WHERE host_id=$id", ("$id", hostId));
        Exec(c, "DELETE FROM fleet_accept WHERE host_id=$id", ("$id", hostId));
    }

    // ---------- «Не касается нас» ----------

    public List<FleetAccept> LoadAccepts()
    {
        EnsureFleet();
        var list = new List<FleetAccept>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, host_id, where_, product, version, cve, reason, who, at FROM fleet_accept ORDER BY at DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FleetAccept(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetString(6), r.GetString(7), DateTime.TryParse(r.GetString(8), out var at) ? at : default));
        return list;
    }

    /// <summary>Отметить: по записи на CVE (пустая — вся строка). Повтор — обновляет причину и кто.</summary>
    public void AddAccepts(string hostId, FleetItem i, IEnumerable<string> cves, string reason, string who)
    {
        EnsureFleet();
        using var c = Open();
        var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        foreach (var cve in cves.Distinct())
            Exec(c, """
                INSERT INTO fleet_accept(host_id, where_, product, version, cve, reason, who, at) VALUES($h, $w, $p, $v, $c, $r, $who, $at)
                ON CONFLICT(host_id, where_, product, version, cve) DO UPDATE SET reason=$r, who=$who, at=$at
                """,
                ("$h", hostId), ("$w", i.Where), ("$p", i.Product), ("$v", i.Version), ("$c", cve), ("$r", reason), ("$who", who), ("$at", at));
    }

    public void DeleteAccept(long id)
    {
        EnsureFleet();
        using var c = Open();
        Exec(c, "DELETE FROM fleet_accept WHERE id=$id", ("$id", id));
    }
}
