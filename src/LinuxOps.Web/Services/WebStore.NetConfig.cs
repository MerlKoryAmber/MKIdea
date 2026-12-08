using System.Text.Json;

namespace LinuxOps.Web.Services;

/// <summary>Снимок конфигурации сетевого устройства (тело зашифровано SecretBox).</summary>
public sealed class NetConfigSnap
{
    public long Id { get; set; }
    public string HostId { get; set; } = "";
    public DateTime At { get; set; }
    public string Who { get; set; } = "";
    public string Hash { get; set; } = "";
    public int Size { get; set; }
    /// <summary>Расшифрованное тело — только при чтении для просмотра/diff/скачивания.</summary>
    public string Body { get; set; } = "";
}

public sealed partial class WebStore
{
    private bool _netCfgReady;

    private void EnsureNetConfigs()
    {
        if (_netCfgReady) return;
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS net_configs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                host_id TEXT NOT NULL,
                at TEXT NOT NULL,
                who TEXT NOT NULL,
                hash TEXT NOT NULL,
                size INTEGER NOT NULL,
                body TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_net_configs_host ON net_configs(host_id, at DESC);
            """);
        _netCfgReady = true;
    }

    public List<NetConfigSnap> ListNetConfigs(string hostId, bool withBody = false)
    {
        EnsureNetConfigs();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = withBody
            ? "SELECT id, host_id, at, who, hash, size, body FROM net_configs WHERE host_id=$h ORDER BY at DESC, id DESC"
            : "SELECT id, host_id, at, who, hash, size, '' FROM net_configs WHERE host_id=$h ORDER BY at DESC, id DESC";
        cmd.Parameters.AddWithValue("$h", hostId);
        var list = new List<NetConfigSnap>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var bodyEnc = r.GetString(6);
            list.Add(new NetConfigSnap
            {
                Id = r.GetInt64(0),
                HostId = r.GetString(1),
                At = DateTime.TryParse(r.GetString(2), out var at) ? at : default,
                Who = r.GetString(3),
                Hash = r.GetString(4),
                Size = r.GetInt32(5),
                Body = bodyEnc.Length > 0 ? _box.Unprotect(bodyEnc) : ""
            });
        }
        return list;
    }

    public NetConfigSnap? GetNetConfig(long id)
    {
        EnsureNetConfigs();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, host_id, at, who, hash, size, body FROM net_configs WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new NetConfigSnap
        {
            Id = r.GetInt64(0),
            HostId = r.GetString(1),
            At = DateTime.TryParse(r.GetString(2), out var at) ? at : default,
            Who = r.GetString(3),
            Hash = r.GetString(4),
            Size = r.GetInt32(5),
            Body = _box.Unprotect(r.GetString(6))
        };
    }

    public NetConfigSnap? LastNetConfig(string hostId)
    {
        EnsureNetConfigs();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, host_id, at, who, hash, size, body FROM net_configs WHERE host_id=$h ORDER BY at DESC, id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$h", hostId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new NetConfigSnap
        {
            Id = r.GetInt64(0),
            HostId = r.GetString(1),
            At = DateTime.TryParse(r.GetString(2), out var at) ? at : default,
            Who = r.GetString(3),
            Hash = r.GetString(4),
            Size = r.GetInt32(5),
            Body = _box.Unprotect(r.GetString(6))
        };
    }

    /// <summary>Добавить снимок, если хеш нормализованного текста новый. null — без изменений.</summary>
    public NetConfigSnap? AddNetConfigIfChanged(string hostId, string who, string rawBody, string normHash)
    {
        EnsureNetConfigs();
        var last = LastNetConfig(hostId);
        if (last is not null && string.Equals(last.Hash, normHash, StringComparison.OrdinalIgnoreCase))
            return null;
        using var c = Open();
        Exec(c, "INSERT INTO net_configs(host_id, at, who, hash, size, body) VALUES($h,$a,$w,$hash,$sz,$b)",
            ("$h", hostId),
            ("$a", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
            ("$w", who),
            ("$hash", normHash),
            ("$sz", rawBody.Length),
            ("$b", _box.Protect(rawBody)));
        PutSetting("netcfg.err:" + hostId, "");
        PutSetting("netcfg.errat:" + hostId, "");
        return LastNetConfig(hostId);
    }

    public void SetNetConfigError(string hostId, string error)
    {
        PutSetting("netcfg.err:" + hostId, error);
        PutSetting("netcfg.errat:" + hostId, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    public (string Error, string At) NetConfigError(string hostId) =>
        (GetSetting("netcfg.err:" + hostId) ?? "", GetSetting("netcfg.errat:" + hostId) ?? "");

    /// <summary>Удалить старые снимки, кроме последней версии каждого хоста. days ≤ 0 — не чистить.</summary>
    public int PurgeNetConfigs(int days)
    {
        if (days <= 0) return 0;
        EnsureNetConfigs();
        using var c = Open();
        // последняя версия хоста не удаляется
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            DELETE FROM net_configs
            WHERE id NOT IN (
                SELECT id FROM net_configs n
                WHERE n.at = (SELECT MAX(at) FROM net_configs x WHERE x.host_id = n.host_id)
            )
            AND at < $cut
            """;
        cmd.Parameters.AddWithValue("$cut", DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss"));
        return cmd.ExecuteNonQuery();
    }
}
