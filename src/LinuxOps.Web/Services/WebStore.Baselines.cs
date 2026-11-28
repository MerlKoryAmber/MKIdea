namespace LinuxOps.Web.Services;

/// <summary>Эталоны хостов (снимок JSON) — таблица baselines.</summary>
public sealed partial class WebStore
{
    private bool _baselinesReady;

    private void EnsureBaselines()
    {
        if (_baselinesReady) return;
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS baselines(
              id TEXT PRIMARY KEY,
              name TEXT NOT NULL,
              source_host_id TEXT NOT NULL,
              source_host_title TEXT NOT NULL,
              at TEXT NOT NULL,
              who TEXT NOT NULL,
              json TEXT NOT NULL
            )
            """);
        _baselinesReady = true;
    }

    public List<BaselineRecord> LoadBaselines()
    {
        EnsureBaselines();
        var list = new List<BaselineRecord>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, source_host_id, source_host_title, at, who, json FROM baselines ORDER BY at DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BaselineRecord
            {
                Id = r.GetString(0),
                Name = r.GetString(1),
                SourceHostId = r.GetString(2),
                SourceHostTitle = r.GetString(3),
                AtUtc = DateTime.TryParse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : DateTime.UtcNow,
                Who = r.GetString(5),
                SnapshotJson = r.GetString(6)
            });
        }
        return list;
    }

    public BaselineRecord? GetBaseline(string id)
    {
        EnsureBaselines();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, source_host_id, source_host_title, at, who, json FROM baselines WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new BaselineRecord
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            SourceHostId = r.GetString(2),
            SourceHostTitle = r.GetString(3),
            AtUtc = DateTime.TryParse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : DateTime.UtcNow,
            Who = r.GetString(5),
            SnapshotJson = r.GetString(6)
        };
    }

    public void SaveBaseline(BaselineRecord rec)
    {
        EnsureBaselines();
        using var c = Open();
        Exec(c, """
            INSERT INTO baselines(id, name, source_host_id, source_host_title, at, who, json)
            VALUES($id, $n, $hid, $ht, $at, $who, $j)
            ON CONFLICT(id) DO UPDATE SET
              name=$n, source_host_id=$hid, source_host_title=$ht, at=$at, who=$who, json=$j
            """,
            ("$id", rec.Id), ("$n", rec.Name), ("$hid", rec.SourceHostId), ("$ht", rec.SourceHostTitle),
            ("$at", rec.AtUtc.ToString("o")), ("$who", rec.Who), ("$j", rec.SnapshotJson));
    }

    public bool DeleteBaseline(string id)
    {
        EnsureBaselines();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM baselines WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }
}
