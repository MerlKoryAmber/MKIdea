namespace LinuxOps.Services.Mail;

/// <summary>Что выгружать в PST. Пустые условия — ящик целиком.</summary>
public sealed record MailPstOptions
{
    /// <summary>Сетевая папка: файл пишет сам Exchange, ему нужны права на неё.</summary>
    public string Folder { get; init; } = "";
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public string Sender { get; init; } = "";
    public string Subject { get; init; } = "";
    public bool Archive { get; init; }

    public string? Problem()
    {
        var f = Folder.Trim();
        if (!f.StartsWith(@"\\", StringComparison.Ordinal) || f.Trim('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            return @"Папка нужна сетевая, например \\server\share: файл пишет сервер Exchange, а не этот компьютер.";
        if (From is { } a && To is { } b && a.Date > b.Date) return "Дата «с» позже даты «по».";
        if (Sender.Trim().Length > 0 && Sender.Trim().IndexOf('@') <= 0) return "Адрес отправителя нужен целиком, например ivanov@corp.local.";
        return null;
    }

    /// <summary>Фильтр Exchange. Кавычка в значении удваивается, звёздочки ставим сами.</summary>
    internal string Filter()
    {
        static string Q(string v) => "'" + v.Trim().Replace("'", "''").Replace("’", "’’").Replace("‘", "‘‘") + "'";
        var p = new List<string>();
        if (From is { } f) p.Add($"(Received -ge '{f:yyyy-MM-dd}T00:00:00')");
        if (To is { } t) p.Add($"(Received -lt '{t.AddDays(1):yyyy-MM-dd}T00:00:00')");
        if (Sender.Trim().Length > 0) p.Add($"(Sender -eq {Q(Sender)})");
        if (Subject.Trim().Length > 0) p.Add($"(Subject -like {Q("*" + Subject.Trim() + "*")})");
        return string.Join(" -and ", p);
    }

    public string Describe() => Filter() is { Length: > 0 } f ? f : "ящик целиком";
}

public sealed record MailPstJob(string Id, string Mailbox, string File, string Status, int Percent, string Items, string Detail)
{
    public bool Finished => Status is "Completed" or "CompletedWithWarning" or "Failed";
    public string StatusText => Status switch
    {
        "Queued" => "в очереди", "InProgress" => "выгружается", "Completed" => "готово", "CompletedWithWarning" => "готово с предупреждением",
        "Failed" => "ошибка", "Suspended" => "приостановлено", _ => Status
    };
    public string PercentText => Percent >= 0 ? Percent + "%" : "";
}

/// <summary>Выгрузка ящиков в PST силами Exchange (New-MailboxExportRequest). Задания идут на сервере и не зависят от этого окна.</summary>
public static class MailPst
{
    private const string Role = "Mailbox Import Export", Prefix = "LinuxOps ";

    /// <summary>Возвращает ошибки по ящикам: задания остальных ящиков созданы.</summary>
    public static async Task<List<string>> Start(ExchangeShell shell, IReadOnlyList<MailBox> boxes, MailPstOptions o, Action<string>? progress, CancellationToken ct)
    {
        if (o.Problem() is { } bad) throw new InvalidOperationException(bad);
        var errors = new List<string>();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var done = 0;
        foreach (var box in boxes)
        {
            foreach (var archive in o.Archive ? new[] { false, true } : [false])
            {
                ct.ThrowIfCancellationRequested();
                var args = new Dictionary<string, object>
                {
                    ["Mailbox"] = box.Address, ["Name"] = Prefix + stamp + (archive ? " archive" : ""), ["BatchName"] = Prefix + stamp,
                    ["FilePath"] = $@"{o.Folder.Trim().TrimEnd('\\')}\{MailActions.SafeName(box.Address, 80)}-{stamp}{(archive ? "-archive" : "")}.pst"
                };
                if (archive) args["IsArchive"] = true;
                if (o.Filter() is { Length: > 0 } f) args["ContentFilter"] = f;
                var a = await shell.Run("New-MailboxExportRequest", args, ["Status"], ct);
                if (a.Errors.Count > 0) errors.Add($"{box.Address}{(archive ? ", архив" : "")}: {ExchangeShell.CommandError(a.Errors[0], Role)}");
            }
            progress?.Invoke($"создано заданий: {++done} из {boxes.Count}");
        }
        return errors;
    }

    /// <summary>Задания, созданные из LinuxOps (по имени пакета), с ходом выполнения.</summary>
    public static async Task<List<MailPstJob>> Jobs(ExchangeShell shell, CancellationToken ct)
    {
        var list = await shell.Run("Get-MailboxExportRequest", new() { ["ResultSize"] = 1000 }, ["RequestGuid", "Mailbox", "FilePath", "Status", "BatchName"], ct);
        if (list.Errors.Count > 0) throw new InvalidOperationException(ExchangeShell.CommandError(list.Errors[0], Role));
        var jobs = new List<MailPstJob>();
        foreach (var r in list.Rows.Where(r => r["BatchName"].StartsWith(Prefix, StringComparison.Ordinal)).OrderByDescending(r => r["BatchName"], StringComparer.Ordinal).ThenBy(r => r["FilePath"], StringComparer.OrdinalIgnoreCase))
        {
            var s = await shell.Run("Get-MailboxExportRequestStatistics", new() { ["Identity"] = r["RequestGuid"] }, ["PercentComplete", "ItemsTransferred", "Message"], ct);
            var x = s.Rows.FirstOrDefault();
            jobs.Add(new(r["RequestGuid"], r["Mailbox"].Split('/').Last(), r["FilePath"], r["Status"], int.TryParse(x?["PercentComplete"], out var p) ? p : -1,
                x?["ItemsTransferred"] ?? "", (x?["Message"] ?? s.Errors.FirstOrDefault() ?? "").ReplaceLineEndings(" ")));
        }
        return jobs;
    }

    /// <summary>Убирает записи о завершённых заданиях; файлы PST остаются.</summary>
    public static async Task<List<string>> Clear(ExchangeShell shell, IEnumerable<MailPstJob> finished, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var j in finished.Where(j => j.Finished))
            errors.AddRange((await shell.Run("Remove-MailboxExportRequest", new() { ["Identity"] = j.Id, ["Confirm"] = false }, [], ct)).Errors);
        return errors;
    }
}