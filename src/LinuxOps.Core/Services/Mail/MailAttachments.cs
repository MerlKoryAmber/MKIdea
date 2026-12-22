using System.Globalization;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>Вложение найденного письма. Locked — почему его нельзя убрать отдельно от письма (пусто — можно).</summary>
public sealed record MailAttachment(MailHit Hit, string Id, string Name, long Size, bool Inline, string Locked)
{
    public string SizeText => Size >= 1 << 20 ? $"{Size / 1048576.0:0.0} МБ" : $"{Math.Max(1, Size / 1024)} КБ";
    public string Note => Locked.Length > 0 ? Locked : Inline ? "картинка в тексте" : "";
}

/// <summary>Итог: Error пусто — вложение убрано; Warning — убрано, но строка в письмо не добавлена.</summary>
public sealed record MailAttachmentResult(MailAttachment Attachment, string Error, string Warning = "");

/// <summary>Удаление выбранных вложений: письмо остаётся на месте. Exchange копию вложения не хранит — вернуть его нельзя.</summary>
public static class MailAttachments
{
    private const int Batch = 50;
    private const string NotRun = "не выполнялось: остановлено";
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M;
    private static XElement Field(string uri) => new(T + "FieldURI", new XAttribute("FieldURI", uri));

    /// <summary>Вложения писем и ошибки чтения.</summary>
    public static async Task<(List<MailAttachment> Found, List<string> Errors)> List(MailServer server, IReadOnlyList<MailHit> hits, Action<string>? progress, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var found = new List<MailAttachment>();
        var errors = new List<string>();
        var done = 0;
        foreach (var box in hits.GroupBy(h => h.Mailbox, StringComparer.OrdinalIgnoreCase))
            foreach (var chunk in box.Chunk(Batch))
            {
                ct.ThrowIfCancellationRequested();
                List<XElement> answers;
                try
                {
                    var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"),
                            new XElement(T + "AdditionalProperties", Field("item:Attachments"), Field("item:ItemClass"))),
                        new XElement(M + "ItemIds", chunk.Select(h => new XElement(T + "ItemId", new XAttribute("Id", h.Id))))), box.Key, ct);
                    answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                }
                catch (EwsException ex) when (ex.Code is not ("Unauthorized" or "Redirect")) { errors.AddRange(chunk.Select(h => $"{h.Mailbox}, «{h.SubjectText}»: {ex.Message}")); continue; }
                for (var i = 0; i < chunk.Length; i++)
                {
                    var item = i < answers.Count ? answers[i].Element(M + "Items")?.Elements().FirstOrDefault() : null;
                    if (item is null)
                    {
                        errors.Add($"{chunk[i].Mailbox}, «{chunk[i].SubjectText}»: {(i < answers.Count ? MailActions.Error(answers[i]) : "нет ответа")}");
                        continue;
                    }
                    found.AddRange(Parse(chunk[i], item));
                }
                progress?.Invoke($"прочитано писем {done += chunk.Length} из {hits.Count}");
            }
        return (found, errors);
    }

    internal static List<MailAttachment> Parse(MailHit hit, XElement item)
    {
        var cls = (string?)item.Element(T + "ItemClass") ?? "";
        var list = (item.Element(T + "Attachments")?.Elements() ?? []).Select(a => (
            Id: (string?)a.Element(T + "AttachmentId")?.Attribute("Id") ?? "", Name: Clean((string?)a.Element(T + "Name") ?? ""),
            Size: long.TryParse((string?)a.Element(T + "Size"), out var s) ? s : 0, Inline: (string?)a.Element(T + "IsInline") == "true")).ToList();
        // у подписанного или зашифрованного письма «вложение» — само письмо или его подпись
        var locked = cls.Contains(".SMIME", StringComparison.OrdinalIgnoreCase) || cls.StartsWith("IPM.Note.Secure", StringComparison.OrdinalIgnoreCase)
            || list.Any(a => a.Name.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) || a.Name.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase)) ? "письмо подписано или зашифровано"
            : list.Any(a => a.Name.EndsWith(".rpmsg", StringComparison.OrdinalIgnoreCase)) ? "письмо защищено правами (IRM)" : "";
        return list.Where(a => a.Id.Length > 0).Select(a => new MailAttachment(hit, a.Id, a.Name.Length > 0 ? a.Name : "(без имени)", a.Size, a.Inline, locked)).ToList();
    }

    /// <summary>Имя пишет отправитель: символ разворота текста показал бы «exe.docx» вместо «xcod.exe».</summary>
    private static string Clean(string name) => new(name.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '_' : c).ToArray());

    /// <summary>Содержимое вложения. Вложенное письмо отдаётся файлом .eml.</summary>
    public static async Task<(string Name, byte[] Data)> Content(MailServer server, MailAttachment a, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var r = await ews.Call(new XElement(M + "GetAttachment", new XElement(M + "AttachmentShape", new XElement(T + "IncludeMimeContent", "true")),
            new XElement(M + "AttachmentIds", new XElement(T + "AttachmentId", new XAttribute("Id", a.Id)))), a.Hit.Mailbox, ct);
        if (r.Descendants(T + "FileAttachment").FirstOrDefault() is { } file)
            return (a.Name, Convert.FromBase64String((string?)file.Element(T + "Content") ?? ""));
        if (r.Descendants(T + "MimeContent").FirstOrDefault()?.Value is { } mime)
            return (a.Name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? a.Name : a.Name + ".eml", Convert.FromBase64String(mime));
        throw new InvalidOperationException(r.Descendants(T + "ReferenceAttachment").Any() ? "это ссылка на файл в облаке, самого файла в письме нет" : "Exchange не отдал содержимое вложения");
    }

    /// <summary>Вложения одним архивом: папка на письмо. Что не прочиталось — в списке ошибок и в «ошибки.txt» архива.</summary>
    public static async Task<(byte[] Zip, List<string> Errors)> Zip(MailServer server, IReadOnlyList<MailAttachment> files, Action<string>? progress, CancellationToken ct)
    {
        var errors = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            async Task Add(string path, byte[] data) { await using var s = zip.CreateEntry(path, System.IO.Compression.CompressionLevel.Fastest).Open(); await s.WriteAsync(data, ct); }
            var done = 0;
            foreach (var a in files)
            {
                try
                {
                    var (name, data) = await Content(server, a, ct);
                    var dir = $"{MailActions.SafeName(a.Hit.Mailbox, 80)}/{Path.GetFileNameWithoutExtension(MailActions.FileName(a.Hit))}";
                    var file = MailActions.SafeName(name, 120);
                    var path = $"{dir}/{file}";
                    for (var n = 2; !used.Add(path); n++) path = $"{dir}/{Path.GetFileNameWithoutExtension(file)} ({n}){Path.GetExtension(file)}";
                    await Add(path, data);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { errors.Add($"{a.Hit.Mailbox}, «{a.Hit.SubjectText}», {a.Name}: {MailSearch.Why(ex)}"); }
                progress?.Invoke($"скачано вложений {++done} из {files.Count}");
            }
            if (errors.Count > 0) await Add("ошибки.txt", System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", errors)));
        }
        return (ms.ToArray(), errors);
    }

    /// <summary>
    /// Копия письма целиком — в «Восстановимые» того же ящика (в архиве — в восстановимые архива): удалённое вложение можно вернуть,
    /// пока не вышел срок хранения базы, и почта не ложится на диск сервера. Возвращает письма, которые скопировать не удалось.
    /// </summary>
    public static async Task<Dictionary<MailHit, string>> KeepCopies(MailServer server, IReadOnlyList<MailHit> hits, Action<string>? progress, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var bad = new Dictionary<MailHit, string>(ReferenceEqualityComparer.Instance);
        var done = 0;
        foreach (var h in hits)
        {
            if (ct.IsCancellationRequested) { bad[h] = NotRun; continue; }
            try
            {
                var target = h.Store == MailSearch.StoreArchive || h.InRecoverable && h.Store != MailSearch.StoreRecoverable ? "archiverecoverableitemsdeletions" : "recoverableitemsdeletions";
                var r = await ews.Call(new XElement(M + "CopyItem", new XElement(M + "ToFolderId", new XElement(T + "DistinguishedFolderId", new XAttribute("Id", target))),
                    new XElement(M + "ItemIds", new XElement(T + "ItemId", new XAttribute("Id", h.Id)))), h.Mailbox, CancellationToken.None);
                if (r.Element(M + "ResponseMessages")?.Elements().FirstOrDefault() is not { } answer) bad[h] = "нет ответа";
                else if (MailActions.Error(answer) is { Length: > 0 } err) bad[h] = err;
            }
            catch (Exception ex) { bad[h] = MailSearch.Why(ex); }
            progress?.Invoke($"копии писем: {++done} из {hits.Count}");
        }
        return bad;
    }

    /// <summary>note — дописать в конец письма, что и когда убрано.</summary>
    public static async Task<List<MailAttachmentResult>> Delete(MailServer server, IReadOnlyList<MailAttachment> chosen, bool note, Action<string>? progress, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var results = new List<MailAttachmentResult>();
        results.AddRange(chosen.Where(a => a.Locked.Length > 0).Select(a => new MailAttachmentResult(a, a.Locked)));
        string? fatal = null;
        // по одному письму за вызов: ошибка одного не задевает другие
        foreach (var mail in chosen.Where(a => a.Locked.Length == 0).GroupBy(a => (a.Hit.Mailbox, a.Hit.Id)))
        {
            var files = mail.ToList();
            if (fatal is not null || ct.IsCancellationRequested) { results.AddRange(files.Select(a => new MailAttachmentResult(a, fatal ?? NotRun))); continue; }
            var mine = new List<MailAttachmentResult>();
            try
            {
                // начатое письмо не обрываем: иначе неизвестно, что из него убрано
                var r = await ews.Call(new XElement(M + "DeleteAttachment", new XElement(M + "AttachmentIds", files.Select(a => new XElement(T + "AttachmentId", new XAttribute("Id", a.Id))))), mail.Key.Mailbox, CancellationToken.None);
                var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                for (var i = 0; i < files.Count; i++) mine.Add(new(files[i], i < answers.Count ? MailActions.Error(answers[i]) : "нет ответа — проверьте письмо"));
            }
            catch (EwsException ex)
            {
                if (ex.Code is "Unauthorized" or "Redirect") fatal = "не выполнялось: " + ex.Message;
                mine = files.Select(a => new MailAttachmentResult(a, ex.Message)).ToList();
            }
            catch (Exception ex) { mine = files.Select(a => new MailAttachmentResult(a, MailSearch.Why(ex) + " — проверьте письмо")).ToList(); }

            if (note && mine.Where(m => m.Error.Length == 0).Select(m => m.Attachment.Name).ToList() is { Count: > 0 } gone)
                try { await AddNote(ews, files[0].Hit, $"Вложения удалены администратором {DateTime.Now:dd.MM.yyyy HH:mm}: {string.Join("; ", gone)}"); }
                catch (Exception ex) { mine = mine.Select(m => m.Error.Length == 0 ? m with { Warning = "строка в письмо не добавлена: " + MailSearch.Why(ex) } : m).ToList(); }
            results.AddRange(mine);
            progress?.Invoke($"обработано {results.Count} из {chosen.Count}");
        }
        return results;
    }

    /// <summary>Дописывает в конец: тело письма не переписывается, вид остального текста не меняется.</summary>
    private static async Task AddNote(EwsClient ews, MailHit hit, string text)
    {
        var got = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "AdditionalProperties", Field("item:Body"))),
            new XElement(M + "ItemIds", new XElement(T + "ItemId", new XAttribute("Id", hit.Id)))), hit.Mailbox, CancellationToken.None);
        var html = (string?)got.Descendants(T + "Body").FirstOrDefault()?.Attribute("BodyType") == "HTML";
        await ews.Call(new XElement(M + "UpdateItem", new XAttribute("MessageDisposition", "SaveOnly"), new XAttribute("ConflictResolution", "AlwaysOverwrite"),
            new XElement(M + "ItemChanges", new XElement(T + "ItemChange", new XElement(got.Descendants(T + "ItemId").First()),
                new XElement(T + "Updates", new XElement(T + "AppendToItemField", Field("item:Body"), new XElement(T + "Message",
                    new XElement(T + "Body", new XAttribute("BodyType", html ? "HTML" : "Text"), html ? $"<p>[{System.Net.WebUtility.HtmlEncode(text)}]</p>" : $"\u00A0\r\n\r\n[{text}]"))))))), hit.Mailbox, CancellationToken.None);
    }
}