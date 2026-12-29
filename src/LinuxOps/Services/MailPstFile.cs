using System.IO;
using System.Text;
using LinuxOps.Services.Mail;
using MimeKit;
using PstBuilder.Ltp;
using PstBuilder.Messaging;

namespace LinuxOps.Services;

/// <summary>
/// Найденные письма — в файл PST на этом компьютере; больше ~3,4 ГБ PstBuilder сам делит на несколько: имя.pst, имя-002.pst… Outlook и права на сервере не нужны: письма читаются из Exchange как есть, файл пишет PstBuilder.
/// Внутри — папка на ящик, в ней папки ящика.
/// </summary>
public static class MailPstFile
{
    private const int Parallel = 3, Queue = 4; // в очереди записи — считаные письма: вложения держатся в памяти
    // без этого .NET не знает KOI8-R и Windows-1251, и русские письма в них превращаются в кракозябры
    static MailPstFile() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private const string NotRun = "не выполнялось: остановлено";

    /// <summary>Остановка не портит файл: в нём остаётся то, что успели записать, остальные письма — с пометкой. File в итоге — имена всех записанных файлов. maxBytes — предел одного файла, 0 — предел PstBuilder.</summary>
    public static async Task<List<MailActionResult>> Save(IReadOnlyList<MailHit> hits, string path, Func<MailHit, CancellationToken, Task<byte[]>> read, Action<string>? progress, CancellationToken ct, long maxBytes = 0)
    {
        var results = new MailActionResult?[hits.Count];
        var target = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException("Нет папки " + target);
        // пишем в свою временную папку: оборванная запись не выглядит готовым файлом, а чужие файлы рядом не затираются
        var title = Path.GetFileNameWithoutExtension(path);
        var temp = Directory.CreateDirectory(Path.Combine(target, $"{title}-{Guid.NewGuid().ToString("N")[..8]}.part")).FullName;
        var draft = Path.Combine(temp, title + ".pst");
        var (files, keep) = (new List<string>(), false);
        var done = 0;
        long bytes = 0;
        try
        {
            using (var pst = maxBytes > 0 ? PstExportSession.CreateSplit(draft, maxBytes, title, Queue) : PstExportSession.Create(draft, title, Queue))
            {
                try
                {
                    await System.Threading.Tasks.Parallel.ForEachAsync(Enumerable.Range(0, hits.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (i, token) =>
                    {
                        MessageItem? item = null;
                        try
                        {
                            var mime = await read(hits[i], token);
                            Interlocked.Add(ref bytes, mime.Length);
                            item = ToItem(mime, hits[i]);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex) { results[i] = new(hits[i], MailSearch.Why(ex)); }
                        // сбой самой записи (нет места, нет прав) — общий: дальше писать некуда
                        if (item is not null)
                        {
                            await pst.AddMessageAsync(FolderOf(hits[i]), item, "IPF.Note", CancellationToken.None);
                            results[i] = new(hits[i], "");
                        }
                        progress?.Invoke($"записано {Interlocked.Increment(ref done)} из {hits.Count}, {Interlocked.Read(ref bytes) / 1048576.0:0.#} МБ");
                    });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                if (results.Any(r => r is { Error.Length: 0 }))
                {
                    progress?.Invoke("завершаю файл…");
                    files.AddRange((await pst.CompleteAsync(CancellationToken.None)).Parts.Select(p => Path.GetFileName(p.Name)));
                }
            }
            try { for (var i = 0; i < files.Count; i++) files[i] = Place(Path.Combine(temp, files[i]), path, i); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                keep = true; // файлы уже готовы — не выбрасывать же их из-за занятого имени
                throw new IOException($"{ex.Message} Готовые файлы остались в папке {temp}", ex);
            }
        }
        finally { try { if (!keep) Directory.Delete(temp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        var names = string.Join(", ", files);
        return results.Select((r, i) => r is null ? new(hits[i], NotRun) : r.Error.Length == 0 ? r with { File = names } : r).ToList();
    }

    /// <summary>Готовый файл — на место. Замену первого пользователь подтвердил в окне сохранения, остальные чужого не затирают: берётся свободный номер.</summary>
    private static string Place(string from, string path, int index)
    {
        if (index == 0) { File.Move(from, path, overwrite: true); return Path.GetFileName(path); }
        for (var n = index + 1; ; n++)
        {
            var to = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{n:D3}{Path.GetExtension(path)}");
            if (File.Exists(to)) continue;
            File.Move(from, to);
            return Path.GetFileName(to);
        }
    }

    internal static string FolderOf(MailHit h) => string.Join('/', new[] { h.Mailbox, h.Store == MailSearch.StoreMail ? "" : h.Store, h.Folder.Trim('/') }.Where(s => s.Length > 0));

    internal static MessageItem ToItem(byte[] eml, MailHit hit)
    {
        using var mime = MimeMessage.Load(new MemoryStream(eml));
        var received = hit.Received == default ? mime.Date.UtcDateTime : hit.Received.ToUniversalTime();
        if (received.Year < 1980) received = DateTime.UtcNow;
        var sent = mime.Date.Year < 1980 ? received : mime.Date.UtcDateTime;
        var from = mime.From.Mailboxes.FirstOrDefault() ?? mime.Sender;
        var address = from?.Address is { Length: > 0 } a ? a : hit.SenderAddress;
        var item = new MessageItem
        {
            MessageClass = "IPM.Note", Subject = mime.Subject ?? "", Flags = PropertyTags.MsgFlagRead,
            SenderName = from?.Name is { Length: > 0 } n ? n : hit.SenderName.Length > 0 ? hit.SenderName : address, SenderEmail = address,
            DisplayTo = Names(mime.To), DeliveryTimeUtc = received, SubmitTimeUtc = sent, CreationTimeUtc = received, LastModificationTimeUtc = received
        };
        foreach (var (list, type) in new[] { (mime.To, 1), (mime.Cc, 2), (mime.Bcc, 3) })
            foreach (var m in list.Mailboxes)
                item.Recipients.Add(new RecipientItem { DisplayName = Name(m), EmailAddress = m.Address ?? "", AddressType = "SMTP", RecipientType = type });

        var parts = new List<MimeEntity>();
        Leaves(mime.Body, parts);
        var texts = parts.OfType<TextPart>().Where(t => !t.IsAttachment && string.IsNullOrEmpty(t.FileName)).ToList();
        var plain = texts.FirstOrDefault(t => t.IsPlain);
        var html = texts.FirstOrDefault(t => t.IsHtml);
        item.Body = plain?.Text ?? "";
        item.BodyHtml = html?.Text is { Length: > 0 } h ? h : null;
        foreach (var part in parts)
            if (part != plain && part != html) item.Attachments.Add(Attachment(part, item.BodyHtml, item.Attachments.Count + 1));
        // подпись и шифрование проверяются только по исходному письму — кладём его целиком
        if (parts.Any(p => p.ContentType.MimeType.Contains("pkcs7", StringComparison.OrdinalIgnoreCase)))
            item.Attachments.Add(new AttachmentItem { FileName = "Исходное письмо.eml", Content = eml, MimeType = "message/rfc822" });

        void Text(ushort id, string? value) { if (!string.IsNullOrEmpty(value)) item.Properties.Add(Property.Unicode(id, value)); }
        Text(0x0E03, Names(mime.Cc));
        Text(0x0E02, Names(mime.Bcc));
        Text(0x0C1E, "SMTP"); // вид адреса отправителя: без него Outlook не ответит на письмо
        Text(0x0064, "SMTP");
        Text(0x1035, mime.MessageId is { Length: > 0 } id ? $"<{id}>" : hit.MessageId);
        Text(0x007D, Headers(eml));
        if (item.BodyHtml is not null) item.Properties.Add(Property.Int32(0x3FDE, 65001)); // HTML пишется в UTF-8, что бы ни было указано внутри него
        return item;
    }

    /// <summary>Все части письма, включая вложенные письма (внутрь них не заходим).</summary>
    private static void Leaves(MimeEntity? e, List<MimeEntity> to)
    {
        if (e is Multipart m) foreach (var x in m) Leaves(x, to);
        else if (e is not null) to.Add(e);
    }

    private static AttachmentItem Attachment(MimeEntity part, string? html, int number)
    {
        using var ms = new MemoryStream();
        if (part is MessagePart { Message: { } inner }) inner.WriteTo(ms);
        else if (part is MimePart { Content: { } content }) content.DecodeTo(ms);
        else part.WriteTo(ms, contentOnly: true);
        var name = part.ContentDisposition?.FileName ?? part.ContentType.Name;
        if (string.IsNullOrWhiteSpace(name))
            name = part switch
            {
                MessagePart mp => MailActions.SafeName(string.IsNullOrWhiteSpace(mp.Message?.Subject) ? "Письмо" : mp.Message.Subject, 100) + ".eml",
                TextPart { IsHtml: true } => $"текст {number}.html",
                TextPart t when t.ContentType.IsMimeType("text", "calendar") => "Приглашение.ics",
                TextPart => $"текст {number}.txt",
                _ => $"вложение {number}{(MimeTypes.TryGetExtension(part.ContentType.MimeType, out var ext) ? ext : ".bin")}"
            };
        // картинка из текста письма скрыта из списка вложений, только если текст на неё ссылается
        var inline = !string.IsNullOrEmpty(part.ContentId) && html?.Contains("cid:" + part.ContentId, StringComparison.OrdinalIgnoreCase) == true;
        return new AttachmentItem { FileName = name, Content = ms.ToArray(), MimeType = part.ContentType.MimeType, ContentId = part.ContentId, IsInline = inline };
    }

    private static string Name(MailboxAddress m) => string.IsNullOrEmpty(m.Name) ? m.Address ?? "" : m.Name;
    private static string Names(InternetAddressList list) => string.Join("; ", list.Mailboxes.Select(Name));

    private static string Headers(byte[] eml)
    {
        var end = eml.AsSpan().IndexOf("\r\n\r\n"u8);
        if (end < 0) end = eml.AsSpan().IndexOf("\n\n"u8);
        return end > 0 ? Encoding.UTF8.GetString(eml, 0, Math.Min(end, 60_000)) : "";
    }
}
