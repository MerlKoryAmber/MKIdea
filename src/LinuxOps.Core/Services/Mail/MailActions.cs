using System.IO;
using System.Text;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>Итог действия с письмом: Error пусто — сделано. File — куда выгружено.</summary>
public sealed record MailActionResult(MailHit Hit, string Error, string File = "");

/// <summary>Действия с найденными письмами: выгрузка в .eml и удаление. Каждое письмо отчитывается отдельно.</summary>
public static class MailActions
{
    private const int DeleteBatch = 50, Parallel = 3;
    private const string NotRun = "не выполнялось: остановлено";
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M;

    /// <summary>Письма как есть, со вложениями и заголовками: папка на ящик, файл на письмо, список — в index.csv.</summary>
    public static async Task<List<MailActionResult>> ExportEml(MailServer server, IReadOnlyList<MailHit> hits, string folder, Action<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        using var ews = new EwsClient(server);
        var results = new MailActionResult[hits.Count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = hits.Select(h => UniquePath(used, SafeName(h.Mailbox, 80), FileName(h))).ToArray();
        var done = 0;
        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(Enumerable.Range(0, hits.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (i, token) =>
            {
                var (h, path) = (hits[i], Path.Combine(folder, paths[i]));
                try
                {
                    var mime = await Mime(ews, h, token);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    // сначала во временный файл: оборванная запись не должна выглядеть готовым письмом
                    await File.WriteAllBytesAsync(path + ".part", mime, token);
                    File.Move(path + ".part", path);
                    results[i] = new(h, "", paths[i]);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { results[i] = new(h, MailSearch.Why(ex)); }
                progress?.Invoke($"выгружено {Interlocked.Increment(ref done)} из {hits.Count}");
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        foreach (var part in Directory.EnumerateFiles(folder, "*.part", SearchOption.AllDirectories).ToList()) File.Delete(part);
        var list = results.Select((r, i) => r ?? new(hits[i], NotRun)).ToList();
        await File.WriteAllTextAsync(Path.Combine(folder, "index.csv"), IndexCsv(list), new UTF8Encoding(true), CancellationToken.None);
        return list;
    }

    /// <summary>Письмо как есть: заголовки, текст, вложения. Прочитанным не помечается.</summary>
    internal static async Task<byte[]> Mime(EwsClient ews, MailHit h, CancellationToken ct)
    {
        var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "IncludeMimeContent", "true")),
            new XElement(M + "ItemIds", new XElement(T + "ItemId", new XAttribute("Id", h.Id)))), h.Mailbox, ct);
        return Convert.FromBase64String(r.Descendants(T + "MimeContent").FirstOrDefault()?.Value ?? throw new InvalidOperationException("Exchange не отдал содержимое письма"));
    }

    /// <summary>
    /// Удаление. hard = false — письмо уходит в «восстановимые» и его можно вернуть, пока не вышел срок хранения базы (обычно 14 дней).
    /// Письма, уже лежащие в восстановимых, мягко удалить нельзя — они пропускаются.
    /// </summary>
    public static async Task<List<MailActionResult>> Delete(MailServer server, IReadOnlyList<MailHit> hits, bool hard, Action<string>? progress, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var results = new List<MailActionResult>();
        var work = hits.ToLookup(h => hard || !h.InRecoverable);
        results.AddRange(work[false].Select(h => new MailActionResult(h, "уже в восстановимых — удаляется только безвозвратно")));
        string? fatal = null;
        foreach (var box in work[true].GroupBy(h => h.Mailbox, StringComparer.OrdinalIgnoreCase))
            foreach (var chunk in box.Chunk(DeleteBatch))
            {
                if (fatal is not null || ct.IsCancellationRequested) { results.AddRange(chunk.Select(h => new MailActionResult(h, fatal ?? NotRun))); continue; }
                try
                {
                    // начатую порцию не обрываем: иначе неизвестно, что из неё удалено
                    var r = await ews.Call(new XElement(M + "DeleteItem", new XAttribute("DeleteType", hard ? "HardDelete" : "SoftDelete"),
                        new XAttribute("SendMeetingCancellations", "SendToNone"), new XAttribute("AffectedTaskOccurrences", "AllOccurrences"),
                        new XElement(M + "ItemIds", chunk.Select(h => new XElement(T + "ItemId", new XAttribute("Id", h.Id))))), box.Key, CancellationToken.None);
                    var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                    for (var i = 0; i < chunk.Length; i++) results.Add(new(chunk[i], i < answers.Count ? Error(answers[i]) : "нет ответа — проверьте повторным поиском"));
                }
                catch (EwsException ex) when (ex.Code is "Unauthorized" or "Redirect")
                {
                    fatal = "не выполнялось: " + ex.Message;
                    results.AddRange(chunk.Select(h => new MailActionResult(h, ex.Message)));
                }
                catch (EwsException ex) { results.AddRange(chunk.Select(h => new MailActionResult(h, ex.Message))); }
                catch (Exception ex) { results.AddRange(chunk.Select(h => new MailActionResult(h, MailSearch.Why(ex) + " — проверьте повторным поиском"))); }
                progress?.Invoke($"обработано {results.Count} из {hits.Count}");
            }
        return results;
    }

    internal static string Error(XElement answer) => (string?)answer.Attribute("ResponseClass") == "Success" ? ""
        : EwsClient.Explain((string?)answer.Element(M + "ResponseCode") ?? "Error", (string?)answer.Element(M + "MessageText") ?? "");

    internal static string FileName(MailHit h) => $"{h.Received:yyyy-MM-dd HHmm} {SafeName(h.SenderAddress.Length > 0 ? h.SenderAddress : h.SenderName, 40)} - {SafeName(h.SubjectText, 70)}.eml";

    /// <summary>Тему пишет отправитель: «..\», «:» и управляющие символы не должны попасть в путь.</summary>
    internal static string SafeName(string s, int max)
    {
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(c < ' ' || char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        var name = sb.ToString();
        if (name.Length > max) name = name[..(char.IsHighSurrogate(name[max - 1]) ? max - 1 : max)];
        name = name.Trim().TrimEnd('.', ' ');
        return name.Length > 0 && name.Any(c => c != '.') ? name : "_";
    }

    internal static string UniquePath(HashSet<string> used, string dir, string file)
    {
        var path = Path.Combine(dir, file);
        for (var n = 2; !used.Add(path); n++) path = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)} ({n}).eml");
        return path;
    }

    internal static string IndexCsv(IEnumerable<MailActionResult> list)
    {
        var sb = new StringBuilder("Файл;Ошибка;Ящик;Папка;Получено;Отправитель;Тема;Message-ID\r\n");
        foreach (var r in list)
            sb.Append(string.Join(";", new[] { r.File, r.Error, r.Hit.Mailbox, r.Hit.Place, r.Hit.ReceivedText, r.Hit.SenderText, r.Hit.Subject, r.Hit.MessageId }.Select(MailReportWriter.Cell))).Append("\r\n");
        return sb.ToString();
    }
}