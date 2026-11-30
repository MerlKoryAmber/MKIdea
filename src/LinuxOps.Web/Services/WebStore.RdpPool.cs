using LinuxOps.Web.Services.Auth;
using Microsoft.Data.Sqlite;

namespace LinuxOps.Web.Services;

/// <summary>Учётка пула RDP. Пароль — в secrets, не в этой строке. Kind: admin | user.</summary>
public sealed record RdpPoolAccount(
    string Sam, string Kind, string State, string Who, string HostId, string Session, string Error, string HeldAt, bool Leaving, string Pwdat);

/// <summary>OU, две группы и учётки сброса пароля и завершения сеанса.</summary>
public sealed class RdpPoolConfig
{
    public string ResetUser { get; set; } = "";
    public string ResetPasswordEnc { get; set; } = "";
    public string OuDn { get; set; } = "";
    /// <summary>Группа доменных учёток, которым потом дают локального админа. Пусто — этого пула нет.</summary>
    public string AdminGroup { get; set; } = "";
    /// <summary>Группа обычных пользователей RDP. Пусто — этого пула нет.</summary>
    public string UserGroup { get; set; } = "";
    /// <summary>Кто гасит чужой сеанс на сервере (WinRM). Обычный пользователь RDP сам этого не может.</summary>
    public string LogoffUser { get; set; } = "";
    public string LogoffPasswordEnc { get; set; } = "";
    /// <summary>Срок пароля обычных пользователей, дней. 0 — не менять по расписанию.</summary>
    public int UserDays { get; set; }
}

public sealed partial class WebStore
{
    private static readonly object PoolGate = new();
    private bool _poolReady;
    private const string PoolCols = "sam, kind, state, who, host, session, error, held, leaving, pwdat";

    private void EnsurePool()
    {
        if (_poolReady) return;
        lock (PoolGate)
        {
            if (_poolReady) return;
            using var c = Open();
            Exec(c, """
                CREATE TABLE IF NOT EXISTS rdp_pool(
                    sam TEXT PRIMARY KEY COLLATE NOCASE,
                    state TEXT NOT NULL,
                    who TEXT NOT NULL DEFAULT '',
                    host TEXT NOT NULL DEFAULT '',
                    session TEXT NOT NULL DEFAULT '',
                    error TEXT NOT NULL DEFAULT '',
                    held TEXT NOT NULL DEFAULT '',
                    kind TEXT NOT NULL DEFAULT 'admin',
                    leaving INTEGER NOT NULL DEFAULT 0,
                    pwdat TEXT NOT NULL DEFAULT '')
                """);
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = c.CreateCommand())
            {
                info.CommandText = "PRAGMA table_info(rdp_pool)";
                using var r = info.ExecuteReader();
                while (r.Read()) have.Add(r.GetString(1));
            }
            if (!have.Contains("kind")) Exec(c, "ALTER TABLE rdp_pool ADD COLUMN kind TEXT NOT NULL DEFAULT 'admin'");
            if (!have.Contains("leaving")) Exec(c, "ALTER TABLE rdp_pool ADD COLUMN leaving INTEGER NOT NULL DEFAULT 0");
            if (!have.Contains("pwdat")) Exec(c, "ALTER TABLE rdp_pool ADD COLUMN pwdat TEXT NOT NULL DEFAULT ''");
            _poolReady = true;
        }
    }

    public RdpPoolConfig LoadPoolConfig()
    {
        var s = GetSetting("rdppool");
        return s is null ? new RdpPoolConfig() : System.Text.Json.JsonSerializer.Deserialize<RdpPoolConfig>(s, Json) ?? new RdpPoolConfig();
    }

    public void SavePoolConfig(RdpPoolConfig cfg) =>
        PutSetting("rdppool", System.Text.Json.JsonSerializer.Serialize(cfg));

    public string PoolSecret(string enc) => enc.Length == 0 ? "" : Unprotect(enc);

    public List<RdpPoolAccount> LoadPool()
    {
        EnsurePool();
        var list = new List<RdpPoolAccount>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT " + PoolCols + " FROM rdp_pool ORDER BY kind, sam";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadPool(r));
        return list;
    }

    public RdpPoolAccount? FindPool(string sam)
    {
        EnsurePool();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT " + PoolCols + " FROM rdp_pool WHERE sam=$s";
        cmd.Parameters.AddWithValue("$s", sam);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPool(r) : null;
    }

    public RdpPoolAccount? FindPoolBySession(string session)
    {
        if (session.Length == 0) return null;
        EnsurePool();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT " + PoolCols + " FROM rdp_pool WHERE session=$s";
        cmd.Parameters.AddWithValue("$s", session);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPool(r) : null;
    }

    /// <summary>Свободная учётка этого вида становится занятой. Пустой Sam — свободных нет.</summary>
    public (string Sam, string Password) TakePool(string kind, string hostId, string who)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT sam FROM rdp_pool WHERE state='free' AND kind=$k AND leaving=0 ORDER BY sam LIMIT 1";
            cmd.Parameters.AddWithValue("$k", kind);
            if (cmd.ExecuteScalar() is not string sam) return ("", "");
            Exec(c, "UPDATE rdp_pool SET state='held', who=$w, host=$h, session='', error='', held=$t WHERE sam=$sam AND state='free'",
                ("$w", who), ("$h", hostId), ("$t", DateTime.UtcNow.ToString("o")), ("$sam", sam));
            return (sam, PoolPassword(c, sam));
        }
    }

    public void InsertPool(string sam, string kind, string password)
    {
        EnsurePool();
        var pwdat = kind == RdpPool.KindUser ? DateTime.UtcNow.ToString("o") : "";
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "INSERT INTO rdp_pool(sam, kind, state, pwdat) VALUES($s, $k, 'free', $p)",
                ("$s", sam), ("$k", kind), ("$p", pwdat));
            SetSecret(c, PoolOwner(sam), "password", password);
        }
    }

    public void BindPool(string sam, string session)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "UPDATE rdp_pool SET session=$s WHERE sam=$sam AND state='held'", ("$s", session), ("$sam", sam));
        }
    }

    public void SetPoolPassword(string sam, string password)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            SetSecret(c, PoolOwner(sam), "password", password);
        }
    }

    public void SetPoolKind(string sam, string kind)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "UPDATE rdp_pool SET kind=$k, pwdat=CASE WHEN $k=$user AND pwdat='' THEN $t ELSE pwdat END WHERE sam=$s",
                ("$k", kind), ("$user", RdpPool.KindUser), ("$t", DateTime.UtcNow.ToString("o")), ("$s", sam));
        }
    }

    public void SetPoolLeaving(string sam, bool leaving)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "UPDATE rdp_pool SET leaving=$v WHERE sam=$s", ("$v", leaving ? 1 : 0), ("$s", sam));
        }
    }

    public void StampPoolPassword(string sam)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "UPDATE rdp_pool SET pwdat=$t WHERE sam=$s", ("$t", DateTime.UtcNow.ToString("o")), ("$s", sam));
        }
    }

    public string PoolPasswordOf(string sam)
    {
        EnsurePool();
        using var c = Open();
        return PoolPassword(c, sam);
    }

    public void MarkPool(string sam, string state, string error, bool clearHold)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            if (clearHold)
                Exec(c, "UPDATE rdp_pool SET state=$st, error=$e, who='', host='', session='', held='' WHERE sam=$s",
                    ("$st", state), ("$e", error), ("$s", sam));
            else
                Exec(c, "UPDATE rdp_pool SET state=$st, error=$e WHERE sam=$s",
                    ("$st", state), ("$e", error), ("$s", sam));
        }
    }

    public void DeletePool(string sam)
    {
        EnsurePool();
        lock (PoolGate)
        {
            using var c = Open();
            Exec(c, "DELETE FROM rdp_pool WHERE sam=$s", ("$s", sam));
            Exec(c, "DELETE FROM secrets WHERE owner=$o AND kind='password'", ("$o", PoolOwner(sam)));
        }
    }

    private static RdpPoolAccount ReadPool(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
        r.GetString(7), r.GetInt64(8) != 0, r.GetString(9));

    private static string PoolOwner(string sam) => "pool:" + sam.ToLowerInvariant();

    private string PoolPassword(SqliteConnection c, string sam)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM secrets WHERE owner=$o AND kind='password'";
        cmd.Parameters.AddWithValue("$o", PoolOwner(sam));
        return cmd.ExecuteScalar() is string v ? _box.Unprotect(v) : "";
    }
}
