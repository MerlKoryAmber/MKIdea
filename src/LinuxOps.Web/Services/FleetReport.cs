using System.Net;
using System.Text;
using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>Сводка по парку: хосты/уязвимости, запуски, сеансы — HTML и CSV без обращений к хостам.</summary>
public static class FleetReport
{
    public sealed class Request
    {
        public string Who { get; init; } = "";
        public DateTime At { get; init; } = DateTime.Now;
        /// <summary>Пусто — всё видимое; иначе id папки (с вложенными).</summary>
        public string FolderId { get; init; } = "";
        public string ScopeLabel { get; init; } = "всё";
        public int Days { get; init; } = 30;
        public bool Hosts { get; init; } = true;
        public bool Runs { get; init; } = true;
        public bool Sessions { get; init; }
    }

    public sealed class HostLine
    {
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
        public string Folder { get; init; } = "";
        public string Os { get; init; } = "";
        public string Checked { get; init; } = "не проверялся";
        public int Urgent { get; init; }
        public int Security { get; init; }
        public int Unsupported { get; init; }
        public string Errors { get; init; } = "";
        public bool HasCheck { get; init; }
    }

    public sealed class RunLine
    {
        public string When { get; init; } = "";
        public string Host { get; init; } = "";
        public string Action { get; init; } = "";
        public string Mode { get; init; } = "";
        public string Status { get; init; } = "";
        public string Who { get; init; } = "";
    }

    public sealed class SessionLine
    {
        public string Start { get; init; } = "";
        public string End { get; init; } = "";
        public string Kind { get; init; } = "";
        public string Host { get; init; } = "";
        public string Who { get; init; } = "";
        public string Status { get; init; } = "";
    }

    public sealed class Data
    {
        public required Request Request { get; init; }
        public List<HostLine> Hosts { get; init; } = new();
        public int HostsTotal { get; init; }
        public int HostsChecked { get; init; }
        public int HostsUrgent { get; init; }
        public int HostsSecurity { get; init; }
        public List<RunLine> Runs { get; init; } = new();
        public Dictionary<string, int> RunStatusCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<SessionLine> Sessions { get; init; } = new();
        public string FileStem { get; init; } = "linuxops-report";
    }

    /// <summary>Собрать данные из уже загруженного парка / истории / сеансов (без SSH). Разделы без права отбрасываются (can), хосты — через canOn.</summary>
    public static Data Build(
        Request req,
        IReadOnlyList<StoredHost> allHosts,
        IReadOnlyList<HostFolder> folders,
        Func<string, StoredHost, bool> canOn,
        Func<string, bool> can,
        Func<string, string> folderPath,
        IReadOnlyList<FleetSnapshot> snaps,
        IReadOnlyList<(HistoryEntry Entry, string Who)> history,
        IReadOnlyList<SessionRow> sessions)
    {
        // права разделов — на сервере, не только в разметке; охват хостов — право Reports
        req = new Request
        {
            Who = req.Who, At = req.At, FolderId = req.FolderId, ScopeLabel = req.ScopeLabel, Days = req.Days,
            Hosts = req.Hosts && can(Perm.FleetView) && can(Perm.Reports),
            Runs = req.Runs && can(Perm.Reports),
            Sessions = req.Sessions && can(Perm.AuditView) && can(Perm.Reports)
        };
        var inScopeAll = allHosts.Where(h => InScope(h, req.FolderId, folders) && canOn(Perm.Reports, h)).ToList();
        var inScope = inScopeAll.Where(h => !h.IsWindows).ToList();
        // сеансы видны только с правом «аудит» (на всё): охват «всё» — все сеансы с Reports, папка — её хосты
        var sessTitles = inScopeAll.Select(h => h.Config.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fleetHosts = inScope.Where(h => canOn(Perm.FleetView, h)).ToList();
        var runHosts = inScope.ToList();
        var runTitles = runHosts.Select(h => h.Config.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var byId = snaps.ToDictionary(s => s.HostId, StringComparer.Ordinal);
        var hostLines = new List<HostLine>();
        if (req.Hosts)
        {
            foreach (var h in fleetHosts.OrderBy(h => h.Config.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                byId.TryGetValue(h.Id, out var snap);
                var has = snap is { At: var at } && at != default;
                var unsupported = has
                    ? snap!.Items.Count(i => i.State.Contains("без поддержки", StringComparison.OrdinalIgnoreCase))
                    : 0;
                hostLines.Add(new HostLine
                {
                    Name = h.Config.Title,
                    Address = h.Config.Host + (h.Config.Port is > 0 and not 22 ? ":" + h.Config.Port : ""),
                    Folder = folderPath(h.Config.FolderId),
                    Os = h.IsNetwork ? StoredHost.NetVendorLabel(h.NetVendor)
                        : string.IsNullOrWhiteSpace(h.Config.DistroHint) ? "—" : DistroLabel.FromHint(h.Config.DistroHint),
                    Checked = has ? snap!.At.ToString("yyyy-MM-dd HH:mm") : "не проверялся",
                    Urgent = has ? snap!.Urgent : 0,
                    Security = has ? snap!.Security : 0,
                    Unsupported = unsupported,
                    Errors = has ? snap!.Errors : "",
                    HasCheck = has
                });
            }
        }

        var since = req.At.AddDays(-req.Days);
        var runs = new List<RunLine>();
        var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (req.Runs)
        {
            foreach (var (e, who) in history)
            {
                if (e.AtUtc.ToLocalTime() < since) continue;
                var title = e.Host.Split(" · ")[0].Trim();
                if (!runTitles.Contains(title)) continue;
                runs.Add(new RunLine
                {
                    When = e.AtLocalText, Host = e.Host, Action = e.Action, Mode = e.Mode, Status = e.Status, Who = who
                });
                var st = e.Status.Length > 0 ? e.Status : "(пусто)";
                statusCounts[st] = statusCounts.TryGetValue(st, out var n) ? n + 1 : 1;
            }
        }

        var sessLines = new List<SessionLine>();
        if (req.Sessions)
        {
            foreach (var s in sessions)
            {
                if (!DateTime.TryParse(s.Start, out var start) || start < since) continue;
                // только хосты с правом Reports; PowerShell на сервере — без привязки к папке
                if (s.Host != "PowerShell (сервер)" && !sessTitles.Contains(s.Host)) continue;
                sessLines.Add(new SessionLine
                {
                    Start = s.Start, End = s.End, Kind = Kind(s.Protocol, s.Host),
                    Host = s.Host, Who = s.Who, Status = s.Status
                });
            }
        }

        var slug = Slug(req.ScopeLabel);
        return new Data
        {
            Request = req,
            Hosts = hostLines,
            HostsTotal = hostLines.Count,
            HostsChecked = hostLines.Count(h => h.HasCheck),
            HostsUrgent = hostLines.Count(h => h.Urgent > 0),
            HostsSecurity = hostLines.Count(h => h.Security > 0),
            Runs = runs,
            RunStatusCounts = statusCounts,
            Sessions = sessLines,
            FileStem = $"linuxops-report-{slug}-{req.At:yyyy-MM-dd}"
        };
    }

    public static string ToHtml(Data d)
    {
        var r = d.Request;
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"ru\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine("<title>MK LinuxOps — отчёт</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:Segoe UI,Arial,sans-serif;font-size:11pt;color:#222;margin:16px}");
        sb.AppendLine("h1{font-size:16pt;margin:0 0 8px}h2{font-size:13pt;margin:20px 0 8px}");
        sb.AppendLine(".meta{margin:0 0 12px;line-height:1.45}.sum{margin:0 0 10px}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin-bottom:12px}");
        sb.AppendLine("th,td{border:1px solid #bbb;padding:4px 6px;text-align:left;vertical-align:top}");
        sb.AppendLine("th{background:#eee}tr:nth-child(even) td{background:#fafafa}");
        sb.AppendLine("@page{size:A4 landscape;margin:12mm}");
        sb.AppendLine("@media print{body{margin:0}thead{display:table-header-group}tr{page-break-inside:avoid}}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine("<h1>MK LinuxOps — отчёт</h1>");
        sb.AppendLine("<div class=\"meta\">");
        sb.AppendLine($"<div>Кто: {E(r.Who)}</div>");
        sb.AppendLine($"<div>Когда: {E(r.At.ToString("yyyy-MM-dd HH:mm:ss"))}</div>");
        sb.AppendLine($"<div>Охват: {E(r.ScopeLabel)}</div>");
        sb.AppendLine($"<div>Период: {r.Days} дн. (с {E(r.At.AddDays(-r.Days).ToString("yyyy-MM-dd HH:mm"))})</div>");
        sb.AppendLine("</div>");

        if (r.Hosts)
        {
            sb.AppendLine("<h2>Хосты и уязвимости</h2>");
            sb.AppendLine($"<div class=\"sum\">Хостов: {d.HostsTotal}; проверено: {d.HostsChecked}; с CVE «закрыть сейчас»: {d.HostsUrgent}; с обновлениями безопасности: {d.HostsSecurity}</div>");
            sb.AppendLine("<table><thead><tr><th>Хост</th><th>Адрес</th><th>Папка</th><th>ОС</th><th>Проверен</th><th>Закрыть сейчас</th><th>Обновл. безопасности</th><th>Без поддержки</th><th>Ошибки</th></tr></thead><tbody>");
            if (d.Hosts.Count == 0) sb.AppendLine("<tr><td colspan=\"9\">Нет хостов.</td></tr>");
            else foreach (var h in d.Hosts)
            {
                sb.Append("<tr>");
                sb.Append($"<td>{E(h.Name)}</td><td>{E(h.Address)}</td><td>{E(h.Folder)}</td><td>{E(h.Os)}</td><td>{E(h.Checked)}</td>");
                if (!h.HasCheck) sb.Append("<td colspan=\"4\"></td>");
                else
                {
                    sb.Append($"<td>{h.Urgent}</td><td>{h.Security}</td><td>{h.Unsupported}</td><td>{E(h.Errors)}</td>");
                }
                sb.AppendLine("</tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        if (r.Runs)
        {
            sb.AppendLine("<h2>Запуски</h2>");
            if (d.RunStatusCounts.Count > 0)
            {
                sb.Append("<div class=\"sum\">Итог по статусам: ");
                sb.Append(E(string.Join("; ", d.RunStatusCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}: {kv.Value}"))));
                sb.AppendLine("</div>");
            }
            sb.AppendLine("<table><thead><tr><th>Когда</th><th>Хост</th><th>Действие</th><th>Режим</th><th>Статус</th><th>Кто</th></tr></thead><tbody>");
            if (d.Runs.Count == 0) sb.AppendLine("<tr><td colspan=\"6\">Нет запусков за период.</td></tr>");
            else foreach (var x in d.Runs)
                sb.AppendLine($"<tr><td>{E(x.When)}</td><td>{E(x.Host)}</td><td>{E(x.Action)}</td><td>{E(x.Mode)}</td><td>{E(x.Status)}</td><td>{E(x.Who)}</td></tr>");
            sb.AppendLine("</tbody></table>");
        }

        if (r.Sessions)
        {
            sb.AppendLine("<h2>Сеансы</h2>");
            sb.AppendLine("<table><thead><tr><th>Начало</th><th>Конец</th><th>Вид</th><th>Хост</th><th>Кто</th><th>Статус</th></tr></thead><tbody>");
            if (d.Sessions.Count == 0) sb.AppendLine("<tr><td colspan=\"6\">Нет сеансов за период.</td></tr>");
            else foreach (var s in d.Sessions)
                sb.AppendLine($"<tr><td>{E(s.Start)}</td><td>{E(s.End)}</td><td>{E(s.Kind)}</td><td>{E(s.Host)}</td><td>{E(s.Who)}</td><td>{E(s.Status)}</td></tr>");
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    /// <summary>Один CSV: разделы подряд, разделитель «;», защита от формул. Байты с BOM — через CsvBytes.</summary>
    public static string ToCsv(Data d) => ToCsvCore(d);

    private static string ToCsvCore(Data d)
    {
        var sb = new StringBuilder();
        var r = d.Request;
        Line(sb, "MK LinuxOps — отчёт");
        Line(sb, "Кто", r.Who);
        Line(sb, "Когда", r.At.ToString("yyyy-MM-dd HH:mm:ss"));
        Line(sb, "Охват", r.ScopeLabel);
        Line(sb, "Период, дн.", r.Days.ToString());
        sb.AppendLine();

        if (r.Hosts)
        {
            Line(sb, "=== Хосты и уязвимости ===");
            Line(sb, "Хостов", d.HostsTotal.ToString(), "проверено", d.HostsChecked.ToString(),
                "с CVE закрыть сейчас", d.HostsUrgent.ToString(), "с обновлениями безопасности", d.HostsSecurity.ToString());
            Line(sb, "Хост", "Адрес", "Папка", "ОС", "Проверен", "Закрыть сейчас", "Обновл. безопасности", "Без поддержки", "Ошибки");
            foreach (var h in d.Hosts)
            {
                if (!h.HasCheck)
                    Line(sb, h.Name, h.Address, h.Folder, h.Os, h.Checked, "", "", "", "");
                else
                    Line(sb, h.Name, h.Address, h.Folder, h.Os, h.Checked, h.Urgent.ToString(), h.Security.ToString(), h.Unsupported.ToString(), h.Errors);
            }
            sb.AppendLine();
        }

        if (r.Runs)
        {
            Line(sb, "=== Запуски ===");
            foreach (var kv in d.RunStatusCounts.OrderByDescending(kv => kv.Value))
                Line(sb, "статус", kv.Key, "число", kv.Value.ToString());
            Line(sb, "Когда", "Хост", "Действие", "Режим", "Статус", "Кто");
            foreach (var x in d.Runs)
                Line(sb, x.When, x.Host, x.Action, x.Mode, x.Status, x.Who);
            sb.AppendLine();
        }

        if (r.Sessions)
        {
            Line(sb, "=== Сеансы ===");
            Line(sb, "Начало", "Конец", "Вид", "Хост", "Кто", "Статус");
            foreach (var s in d.Sessions)
                Line(sb, s.Start, s.End, s.Kind, s.Host, s.Who, s.Status);
        }

        return sb.ToString();
    }

    public static byte[] CsvBytes(Data d)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(ToCsvCore(d));
        var all = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, all, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, all, preamble.Length, body.Length);
        return all;
    }

    public static byte[] HtmlBytes(Data d) => Encoding.UTF8.GetBytes(ToHtml(d));

    public static string AuditDetail(Request r, string format)
    {
        var parts = new List<string>();
        if (r.Hosts) parts.Add("хосты");
        if (r.Runs) parts.Add("запуски");
        if (r.Sessions) parts.Add("сеансы");
        return $"охват={r.ScopeLabel}; период={r.Days} дн.; разделы={string.Join(",", parts)}; формат={format}";
    }

    private static bool InScope(StoredHost h, string folderId, IReadOnlyList<HostFolder> folders)
    {
        if (folderId.Length == 0) return true;
        var fid = h.Config.FolderId;
        if (fid.Length == 0) return false;
        return Access.Under(fid, folderId, folders);
    }

    private static string Kind(string protocol, string host) =>
        protocol == "rdp" ? "RDP" : protocol == "vnc" ? "Browser" : host == "PowerShell (сервер)" ? "PS" : "SSH";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string C(string? s)
    {
        s ??= "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@') s = "'" + s;
        if (s.Contains('"') || s.Contains(';') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    private static void Line(StringBuilder sb, params string[] cells) =>
        sb.AppendLine(string.Join(";", cells.Select(C)));

    private static string Slug(string label)
    {
        if (string.IsNullOrWhiteSpace(label) || label == "всё") return "all";
        var sb = new StringBuilder();
        foreach (var ch in label.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
            else if (ch is ' ' or '/' or '\\' or '.') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        while (s.Contains("--", StringComparison.Ordinal)) s = s.Replace("--", "-", StringComparison.Ordinal);
        return s.Length > 0 ? s : "scope";
    }
}
