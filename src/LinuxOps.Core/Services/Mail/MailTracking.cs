using System.Globalization;
using System.Text;

namespace LinuxOps.Services.Mail;

/// <summary>Условия поиска в журнале доставки. Адреса — точные, тема — часть.</summary>
public sealed record MailTrackQuery
{
    public string MessageId { get; init; } = "";
    public string Sender { get; init; } = "";
    public string Recipient { get; init; } = "";
    public string Subject { get; init; } = "";
    /// <summary>Дни включительно.</summary>
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    public string? Problem()
    {
        if (From.Date > To.Date) return "Дата «с» позже даты «по».";
        if (new[] { MessageId, Sender, Recipient, Subject }.All(s => s.Trim().Length == 0)) return "Укажите Message-ID, отправителя, получателя или тему.";
        foreach (var (name, v) in new[] { ("отправителя", Sender), ("получателя", Recipient) })
            if (v.Trim().Length > 0 && (v.Trim().IndexOf('@') <= 0 || v.Any(c => c is ';' or ',' or '*'))) return $"Адрес {name} нужен один и целиком, например ivanov@corp.local: журнал не ищет по части адреса.";
        return null;
    }

    public string Describe()
    {
        var p = new List<string> { $"{From:dd.MM.yyyy} – {To:dd.MM.yyyy}" };
        void Add(string n, string v) { if (v.Trim().Length > 0) p.Add($"{n}: {v.Trim()}"); }
        Add("Message-ID", MessageId); Add("отправитель", Sender); Add("получатель", Recipient); Add("тема", Subject);
        return string.Join("; ", p);
    }
}

public sealed record MailTrackEvent(DateTime Time, string Event, string Source, string Server, string Sender, string Subject, string MessageId, string[] Recipients, string[] Status);

/// <summary>Что стало с письмом для одного получателя.</summary>
public sealed record MailTrackRow(DateTime Time, string Recipient, string Result, string Detail, string Sender, string Subject, string MessageId, string Server)
{
    public string TimeText => Time == default ? "" : Time.ToString("dd.MM.yyyy HH:mm:ss");
}

public sealed record MailTrackReport(List<MailTrackRow> Rows, string Notes)
{
    public string Summary
    {
        get
        {
            if (Rows.Count == 0) return "В журнале доставки ничего не найдено.";
            return $"Писем: {Rows.Select(r => r.MessageId).Distinct().Count()}, получателей: {Rows.Select(r => r.Recipient.ToLowerInvariant()).Distinct().Count()} · "
                + string.Join(", ", Rows.GroupBy(r => r.Result).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}: {g.Count()}"));
        }
    }
}

/// <summary>«Кому пришло» — журнал доставки (message tracking) всех серверов Exchange. Находит и письма, которых в ящиках уже нет.</summary>
public static class MailTracking
{
    public const string Delivered = "доставлено", External = "ушло наружу", Failed = "не доставлено", Deferred = "отложено", Expanded = "рассылка раскрыта", Accepted = "принято, итога нет";
    private const int PerServer = 5000;
    private static readonly string[] Fields = ["Timestamp", "EventId", "Source", "Sender", "MessageSubject", "MessageId", "Recipients", "RecipientStatus"];

    public static async Task<MailTrackReport> Run(MailServer server, MailTrackQuery q, Action<string>? progress, CancellationToken ct)
    {
        if (q.Problem() is { } bad) throw new InvalidOperationException(bad);
        progress?.Invoke("Подключаюсь к Exchange PowerShell…");
        await using var shell = await ExchangeShell.Open(server, ct);
        var notes = new List<string>();
        var all = await shell.Run("Get-ExchangeServer", [], ["Name", "Fqdn", "ServerRole"], ct);
        // журнал ведут серверы почтовых ящиков (и роль транспорта прежних версий); Edge из домена не опрашивается
        var servers = all.Rows.Where(r => r["ServerRole"] is var role && (role.Contains("Mailbox", StringComparison.OrdinalIgnoreCase) || role.Contains("Hub", StringComparison.OrdinalIgnoreCase)
            || int.TryParse(role, out var bits) && (bits & (2 | 32)) != 0)).Select(r => r["Fqdn"].Length > 0 ? r["Fqdn"] : r["Name"]).ToList();
        if (all.Rows.Any(r => r["ServerRole"] is "Edge" or "64")) notes.Add("Журнал серверов Edge отсюда не читается.");
        if (servers.Count == 0) notes.Add("Список серверов не получен — просмотрен только журнал сервера подключения." + (all.Errors.Count > 0 ? " " + ExchangeShell.CommandError(all.Errors[0], "Message Tracking") : ""));

        var events = new List<MailTrackEvent>();
        var ok = 0;
        foreach (var name in servers.Count > 0 ? servers : [""])
        {
            progress?.Invoke("Читаю журнал" + (name.Length > 0 ? ": " + name : "") + "…");
            var args = new Dictionary<string, object> { ["Start"] = ExchangeShell.Date(q.From.Date), ["End"] = ExchangeShell.Date(q.To.Date.AddDays(1)), ["ResultSize"] = PerServer };
            void Add(string key, string v) { if (v.Trim().Length > 0) args[key] = v.Trim(); }
            Add("Server", name); Add("Sender", q.Sender); Add("Recipients", q.Recipient); Add("MessageSubject", q.Subject);
            if (q.MessageId.Trim().Length > 0) args["MessageId"] = "<" + q.MessageId.Trim().Trim('<', '>') + ">";
            var a = await shell.Run("Get-MessageTrackingLog", args, Fields, ct);
            // предупреждение о пределе Exchange пишет не в ошибки — сверяем число строк
            if (a.Rows.Count >= PerServer) notes.Add($"{name}: показаны первые {PerServer} записей журнала — сузьте условия.");
            if (a.Errors.Count > 0) notes.Add($"{(name.Length > 0 ? name : "журнал")}: {ExchangeShell.CommandError(a.Errors[0], "Message Tracking")}"); else ok++;
            events.AddRange(a.Rows.Select(r => Event(r, name)));
        }
        if (ok == 0) throw new InvalidOperationException("Журнал доставки не прочитан. " + string.Join(" ", notes));
        return new MailTrackReport(Collapse(events, q.Recipient.Trim()), string.Join("\n", notes));
    }

    private static MailTrackEvent Event(Dictionary<string, string> r, string server)
    {
        static string[] List(string s) => s.Length == 0 ? [] : s.Split('\n');
        return new(DateTime.TryParse(r["Timestamp"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime() : default,
            r["EventId"].ToUpperInvariant(), r["Source"], server, r["Sender"], r["MessageSubject"], r["MessageId"], List(r["Recipients"]), List(r["RecipientStatus"]));
    }

    /// <summary>
    /// События → итог по каждому получателю. На одно письмо журнал пишет десяток записей (приём, передача между серверами, копии) —
    /// берём самую значимую: доставка важнее отказа, отказ важнее задержки.
    /// </summary>
    internal static List<MailTrackRow> Collapse(IEnumerable<MailTrackEvent> events, string onlyRecipient = "")
    {
        var best = new Dictionary<(string, string), (int Rank, MailTrackRow Row)>();
        foreach (var e in events.OrderBy(e => e.Time))
        {
            var (rank, result) = e.Event switch
            {
                "DELIVER" or "DUPLICATEDELIVER" => (6, Delivered),
                "SENDEXTERNAL" => (5, External),
                "FAIL" or "POISONMESSAGE" or "DROP" => (4, Failed),
                "EXPAND" => (3, Expanded),
                "DEFER" => (2, Deferred),
                "RECEIVE" => (1, Accepted),
                _ => (0, "")
            };
            // копии для отказоустойчивости (Shadow Redundancy) и журнал агентов — не доставка
            if (rank == 0 || e.MessageId.Length == 0) continue;
            for (var i = 0; i < e.Recipients.Length; i++)
            {
                var who = e.Recipients[i];
                if (who.Length == 0) continue;
                if (onlyRecipient.Length > 0 && !who.Equals(onlyRecipient, StringComparison.OrdinalIgnoreCase)) continue;
                var key = (e.MessageId, who.ToLowerInvariant());
                if (best.TryGetValue(key, out var old) && old.Rank >= rank) continue;
                best[key] = (rank, new MailTrackRow(e.Time, who, result, result is Failed or Deferred && i < e.Status.Length ? Reason(e.Status[i]) : "", e.Sender, e.Subject, e.MessageId, e.Server));
            }
        }
        return best.Values.Select(v => v.Row).OrderByDescending(r => r.Time).ThenBy(r => r.Recipient, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>«[{LED=550 5.1.10 …};{MSG=};…]» → сама причина.</summary>
    internal static string Reason(string status)
    {
        var m = System.Text.RegularExpressions.Regex.Match(status, @"\{LED=([^}]+)\}");
        return m.Success ? m.Groups[1].Value.Trim() : status;
    }

    public static string Csv(MailTrackReport r)
    {
        var sb = new StringBuilder("Время;Получатель;Итог;Подробности;Отправитель;Тема;Message-ID;Сервер\r\n");
        foreach (var x in r.Rows)
            sb.Append(string.Join(";", new[] { x.TimeText, x.Recipient, x.Result, x.Detail, x.Sender, x.Subject, x.MessageId, x.Server }.Select(MailReportWriter.Cell))).Append("\r\n");
        return sb.ToString();
    }
}