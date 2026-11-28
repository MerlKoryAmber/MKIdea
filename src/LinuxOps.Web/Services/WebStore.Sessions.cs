namespace LinuxOps.Web.Services;

/// <summary>Сеанс SSH или RDP через guacd: кто, куда, когда; файл записи — в каталоге записей (WebPaths.RecordingsDir).</summary>
public sealed record SessionRow(string Id, string Start, string End, string Who, string Protocol, string Host, string Status);

public sealed partial class WebStore
{
    private bool _sessionsReady;

    private void EnsureSessions()
    {
        if (_sessionsReady) return;
        using var c = Open();
        Exec(c, "CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY, start TEXT NOT NULL, end TEXT NOT NULL DEFAULT '', who TEXT NOT NULL, protocol TEXT NOT NULL, host TEXT NOT NULL, status TEXT NOT NULL DEFAULT '')");
        // служба остановилась посреди сеанса — такие сеансы уже не идут
        Exec(c, "UPDATE sessions SET status='прерван (перезапуск службы)' || CASE WHEN instr(status, ' · ') > 0 THEN substr(status, instr(status, ' · ')) ELSE '' END WHERE status='идёт' OR status LIKE 'идёт · %'");
        _sessionsReady = true;
    }

    public void SessionStart(string id, string who, string protocol, string host)
    {
        EnsureSessions();
        using var c = Open();
        Exec(c, "INSERT INTO sessions(id, start, who, protocol, host, status) VALUES($id, $s, $w, $p, $h, 'идёт')",
            ("$id", id), ("$s", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("$w", who), ("$p", protocol), ("$h", host));
    }

    public void SessionEnd(string id, string status)
    {
        EnsureSessions();
        using var c = Open();
        // пометки, сделанные во время сеанса («без записи: …»), остаются после итогового статуса
        Exec(c, "UPDATE sessions SET end=$e, status = $st || CASE WHEN instr(status, ' · ') > 0 THEN substr(status, instr(status, ' · ')) ELSE '' END WHERE id=$id",
            ("$id", id), ("$e", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("$st", status));
    }

    /// <summary>Пометка к статусу сеанса (запись удалена и т. п.): «статус · пометка».</summary>
    public void SessionNote(string id, string note)
    {
        EnsureSessions();
        using var c = Open();
        Exec(c, "UPDATE sessions SET status = CASE WHEN status='' THEN $n ELSE status || ' · ' || $n END WHERE id=$id", ("$id", id), ("$n", note));
    }

    public List<SessionRow> LoadSessions(int limit = 500)
    {
        EnsureSessions();
        var list = new List<SessionRow>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, start, end, who, protocol, host, status FROM sessions ORDER BY start DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new SessionRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
        return list;
    }

    /// <summary>Сеансы с началом не раньше since (локальное время, формат как в SessionStart).</summary>
    public List<SessionRow> LoadSessionsSince(DateTime since)
    {
        EnsureSessions();
        var list = new List<SessionRow>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, start, end, who, protocol, host, status FROM sessions WHERE start >= $s ORDER BY start DESC";
        cmd.Parameters.AddWithValue("$s", since.ToString("yyyy-MM-dd HH:mm:ss"));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new SessionRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
        return list;
    }

    public SessionRow? FindSession(string id) => LoadSessions(100000).FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// Выборка сеансов по фильтрам (кто/хост/вид/период). Параметры — через $p, без склейки SQL.
    /// Предел 2000; Truncated — нашлось больше, показаны первые 2000.
    /// </summary>
    public (List<SessionRow> Rows, bool Truncated) QuerySessions(string? who, string? host, string? kind, string? fromStart, string? toStart, int limit = 2000)
    {
        EnsureSessions();
        if (limit < 1) limit = 1;
        if (limit > 2000) limit = 2000;
        var list = new List<SessionRow>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        var sql = new System.Text.StringBuilder("SELECT id, start, end, who, protocol, host, status FROM sessions WHERE 1=1");
        if (!string.IsNullOrWhiteSpace(who))
        {
            sql.Append(" AND who LIKE $who ESCAPE '\\'");
            cmd.Parameters.AddWithValue("$who", "%" + LikeEscape(who.Trim()) + "%");
        }
        if (!string.IsNullOrWhiteSpace(host))
        {
            sql.Append(" AND host LIKE $host ESCAPE '\\'");
            cmd.Parameters.AddWithValue("$host", "%" + LikeEscape(host.Trim()) + "%");
        }
        switch (kind?.Trim())
        {
            case "RDP":
                sql.Append(" AND protocol = 'rdp'");
                break;
            case "Browser":
                sql.Append(" AND protocol = 'vnc'");
                break;
            case "PS":
                sql.Append(" AND host = 'PowerShell (сервер)'");
                break;
            case "SSH":
                sql.Append(" AND protocol = 'ssh' AND host != 'PowerShell (сервер)'");
                break;
        }
        if (!string.IsNullOrWhiteSpace(fromStart))
        {
            sql.Append(" AND start >= $from");
            cmd.Parameters.AddWithValue("$from", fromStart.Trim());
        }
        if (!string.IsNullOrWhiteSpace(toStart))
        {
            sql.Append(" AND start <= $to");
            cmd.Parameters.AddWithValue("$to", toStart.Trim());
        }
        sql.Append(" ORDER BY start DESC LIMIT $n");
        cmd.Parameters.AddWithValue("$n", limit + 1);
        cmd.CommandText = sql.ToString();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SessionRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
        var truncated = list.Count > limit;
        if (truncated) list.RemoveRange(limit, list.Count - limit);
        return (list, truncated);
    }

    private static string LikeEscape(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
