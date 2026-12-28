using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Поиск писем по ящикам Exchange. Только чтение: письма не меняются и не помечаются прочитанными.
/// Условия проверяет сам Exchange (точно, частью слова); имя вложения и адрес получателя он по условию не находит — их сверяем здесь.
/// </summary>
public static partial class MailSearch
{
    public const string StoreMail = "Почта", StoreArchive = "Архив", StoreRecoverable = "Удалённые (восстановимые)";
    private const int Parallel = 4, FoldersPerCall = 10, PageSize = 100, ItemsPerGet = 50, ItemsWithBody = 10;
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M;

    private sealed record Folder(XElement Id, string Path, string Store);

    public static async Task<MailReport> Run(MailServer server, string scope, IReadOnlyList<MailBox> boxes, MailQuery q,
        Action<string>? progress, Action<IReadOnlyList<MailHit>>? found, CancellationToken ct, MailPair? pair = null)
    {
        if (q.Problem() is { } bad) throw new InvalidOperationException(bad);
        if (q.With.Trim().Length > 0 && pair is null) throw new InvalidOperationException("Поиск переписки между списками здесь не поддерживается.");
        if (pair is not null) boxes = pair.Boxes;
        var report = new MailReport { Server = new Uri(server.Url).Host, Account = server.Account, Scope = scope, Query = q, Requested = boxes.Count };
        using var ews = new EwsClient(server);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hits = new ConcurrentBag<MailHit>();
        var results = new ConcurrentBag<MailBoxResult>();
        var rest = new ConcurrentBag<MailHit>(); // переписка: письма из тех же ящиков, где адресат не виден
        var state = new MailProgress(boxes.Count);
        // ход — по часам, а не по событиям: долгий ответ Exchange не выглядит зависанием
        using var ticking = new CancellationTokenSource();
        var ticker = progress is null ? Task.CompletedTask : Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            try { while (await timer.WaitForNextTickAsync(ticking.Token)) progress(state.Text()); }
            catch (OperationCanceledException) { }
        });
        EwsException? fatal = null;
        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(boxes, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = stop.Token }, async (box, token) =>
            {
                var mine = new List<MailHit>();
                var notes = new List<string>();
                var error = "";
                state.Start(box.Address);
                try
                {
                    await Box(ews, box, q, notes, state, page =>
                    {
                        state.Found(page.Count);
                        mine.AddRange(page);
                        found?.Invoke(page);
                    }, token, pair, h => { if (boxes.Count > 1) rest.Add(h); }); // ящик один — копий в других быть не может
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { notes.Add("поиск остановлен — ящик проверен не полностью"); }
                catch (EwsException ex) when (ex.Code is "Unauthorized" or "Redirect" || ex.Code.StartsWith("Http", StringComparison.Ordinal))
                {
                    // дальше идти нет смысла; причину запоминаем — отмена соседних запросов её бы заслонила
                    Interlocked.CompareExchange(ref fatal, ex, null);
                    stop.Cancel();
                    return;
                }
                catch (Exception ex) { error = Why(ex); }
                foreach (var h in mine) hits.Add(h);
                results.Add(new MailBoxResult(box, mine.Count, mine.Sum(h => h.Size), error, string.Join("; ", notes)));
                state.Finish(box.Address);
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            ticking.Cancel();
            await ticker;
        }
        report.Cancelled = ct.IsCancellationRequested;
        // ни один ящик не проверен — это ошибка подключения, а не «писем нет»
        if (fatal is not null && !results.Any(r => r.Error.Length == 0 && r.Notes.Length == 0)) throw fatal;
        // ящики, до которых не дошла очередь, в отчёте должны быть видны как непроверенные
        var seen = results.Select(r => r.Box.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var b in boxes.Where(b => !seen.Contains(b.Address))) results.Add(new MailBoxResult(b, 0, 0, fatal is null ? "не проверялся: поиск остановлен раньше" : "не проверялся: " + fatal.Message, ""));
        IEnumerable<MailHit> all = hits;
        IEnumerable<MailBoxResult> checkedBoxes = results;
        if (pair is not null)
        {
            var doubtful = MailPair.Doubtful(hits, rest);
            var contents = await Contents(ews, doubtful, progress, ct);
            if (contents.Count < doubtful.Count) report.Notes.Add($"копии писем не сверены ({doubtful.Count - contents.Count}) — показаны отдельными строками");
            var merged = pair.Merge(hits, rest, contents.GetValueOrDefault);
            all = merged;
            var by = merged.SelectMany(h => h.Copies.Prepend(h)).ToLookup(h => h.Mailbox, StringComparer.OrdinalIgnoreCase);
            checkedBoxes = results.Select(r => r with { Found = by[r.Box.Address].Count(), Bytes = by[r.Box.Address].Sum(h => h.Size) });
            if (pair.Note.Length > 0) report.Notes.Add(pair.Note);
            report.Notes.AddRange(pair.Leftovers());
            report.Names.AddRange(pair.Names());
        }
        report.Boxes.AddRange(checkedBoxes.OrderByDescending(r => r.Found).ThenBy(r => r.Box.Address, StringComparer.OrdinalIgnoreCase));
        report.Hits.AddRange(all.OrderByDescending(h => h.Received));
        report.FinishedAt = DateTime.Now;
        return report;
    }

    public static string Why(Exception ex) => ex switch
    {
        EwsException e => e.Message,
        TaskCanceledException => "Exchange не ответил за 5 минут",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "сертификат Exchange не принят: поставьте сертификат своего ЦС или отметьте «Не проверять сертификат»",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "адрес Exchange не найден (DNS)",
        HttpRequestException => "нет связи с Exchange: " + ex.Message,
        _ => ex.Message
    };

    // ---------- один ящик ----------

    private static async Task Box(EwsClient ews, MailBox box, MailQuery q, List<string> notes, MailProgress state, Action<List<MailHit>> add, CancellationToken ct, MailPair? pair, Action<MailHit> aside)
    {
        var folders = await Folders(ews, box.Address, "msgfolderroot", StoreMail, ct);
        if (q.Archive) await Extra("archivemsgfolderroot", StoreArchive);
        if (q.Recoverable)
        {
            await Extra("recoverableitemsroot", StoreRecoverable);
            if (q.Archive) await Extra("archiverecoverableitemsroot", StoreRecoverable + ", архив");
        }
        if (q.Folder.Trim().Length > 0)
        {
            var want = MailQuery.Split(q.Folder);
            folders = folders.Where(f => want.Any(w => f.Path.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        }
        // переписка: отправителя на сервере не отбираем — у старых писем (перенос из Lotus) и у отправленных адреса в полях Exchange может не быть, и письма молча терялись бы.
        // Читаем все письма, подходящие под остальные условия, и сверяем сами. В «Отправленных» отправитель — сам ящик, что бы ни было записано
        var sentFolders = pair is null ? [] : await Under("sentitems", "Отправленные");
        // удалённое из «Отправленных» от имени отдела иначе пропадало бы: папка уже другая
        var deletedFolders = pair is null ? [] : await Under("deleteditems", "Удалённые");
        deletedFolders.UnionWith(folders.Where(f => f.Store.StartsWith(StoreRecoverable, StringComparison.Ordinal)));
        // «Искать везде»: имён вложений Exchange по условию не находит — вторым проходом смотрим письма с вложениями; найденное дважды берём один раз
        var anywhere = q.Terms(q.Anywhere);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new Dictionary<(Folder, string, bool), HashSet<string>>();
        await Pass(q, []);
        if (anywhere.Length > 0) await Pass(q with { Anywhere = "", HasAttachments = true }, anywhere);

        // какие письма папки содержат фразу внутри вложений: спрашиваем индекс, только если такая фраза есть, и один раз на папку.
        // label — только чтобы назвать найденное слово: сбой такого вопроса на полноту поиска не влияет
        async Task<HashSet<string>> InFiles(Folder folder, string phrases, bool label)
        {
            if (files.TryGetValue((folder, phrases, label), out var ids)) return ids;
            files[(folder, phrases, label)] = ids = new(StringComparer.Ordinal);
            state.Stage(box.Address, $"ищу внутри файлов, {At(folder)}");
            try
            {
                var ranges = new Stack<(DateTime? From, DateTime? To)>([(null, null)]);
                while (ranges.TryPop(out var x))
                {
                    var r = await ews.Call(new XElement(M + "FindItem", new XAttribute("Traversal", "Shallow"),
                        new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "AdditionalProperties", Field("item:DateTimeReceived"))),
                        new XElement(M + "IndexedPageItemView", new XAttribute("MaxEntriesReturned", 1000), new XAttribute("Offset", 0), new XAttribute("BasePoint", "Beginning")),
                        new XElement(M + "ParentFolderIds", new XElement(folder.Id)), new XElement(M + "QueryString", MailQuery.FilesQuery(phrases, x.From, x.To))), box.Address, ct);
                    ids.UnionWith(r.Descendants(T + "ItemId").Select(e => (string?)e.Attribute("Id") ?? ""));
                    var dates = Dates(r);
                    if (dates.Count < IndexLimit) continue;
                    if (SplitAt(dates, x.From, x.To) is not { } mid) { if (!label) notes.Add(TooDense(folder)); continue; }
                    ranges.Push((x.From, mid));
                    ranges.Push((mid, x.To));
                }
                state.Stage(box.Address, $"читаю найденные письма, {At(folder)}");
                return ids;
            }
            catch (EwsException ex) { if (!label) notes.Add($"папка «{folder.Path}»: фразы внутри вложений не проверены — {ex.Message}"); return ids; }
        }

        // папка Exchange вместе с подпапками и такой же в архиве
        async Task<HashSet<Folder>> Under(string known, string title)
        {
            try
            {
                var r = await ews.Call(new XElement(M + "GetFolder", new XElement(M + "FolderShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "AdditionalProperties", Prop("0x66B5"))),
                    new XElement(M + "FolderIds", Distinguished(known))), box.Address, ct);
                var id = (string?)r.Descendants(T + "FolderId").FirstOrDefault()?.Attribute("Id") ?? "";
                var path = PathOf(r);
                if (path.Length == 0) path = folders.FirstOrDefault(f => id.Length > 0 && (string?)f.Id.Attribute("Id") == id)?.Path ?? "";
                // в архиве папка называется так же
                return folders.Where(f => id.Length > 0 && (string?)f.Id.Attribute("Id") == id || path.Length > 0 && f.Store is StoreMail or StoreArchive
                    && (f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))).ToHashSet();
            }
            catch (EwsException ex) when (ex.Code is not ("Unauthorized" or "Redirect") && !ex.Code.StartsWith("Http", StringComparison.Ordinal))
            {
                if (ex.Code != "ErrorFolderNotFound") notes.Add($"папка «{title}» не определена — {ex.Message}; часть отправленных писем могла не найтись");
                return [];
            }
        }

        string At(Folder f) => $"папка {folders.IndexOf(f) + 1} из {folders.Count} «{f.Path}»";

        async Task Pass(MailQuery pass, string[][] names)
        {
            // длинный список отправителей Exchange в один запрос не берёт — спрашиваем частями
            var parts = SenderParts(pass);
            for (var n = 0; n < parts.Count; n++)
                foreach (var chunk in folders.Chunk(FoldersPerCall)) await Scan(chunk.ToList(), null, null, parts[n], parts.Count > 1 ? $"отправители, часть {n + 1} из {parts.Count}: " : "");

            async Task Scan(List<Folder> left, DateTime? from, DateTime? to, IReadOnlyList<string> senders, string part)
            {
                var restriction = Restriction(pass with { Sender = string.Join(';', senders) }, from, to);
                var size = pass.HasWords ? IndexLimit : PageSize;
                var dense = new List<(Folder Folder, DateTime Mid)>();
                var tooLong = new List<Folder>();
                var what = names.Length > 0 ? "имена вложений" : pass.HasWords ? "поиск по словам" : "поиск по условиям";
                for (var offset = 0; left.Count > 0; offset += size)
                {
                    state.Stage(box.Address, $"{part}{what}, {At(left[0])}, жду ответа Exchange");
                    XElement r;
                    try { r = await ews.Call(new XElement(M + "FindItem", new XAttribute("Traversal", "Shallow"), Shape,
                        new XElement(M + "IndexedPageItemView", new XAttribute("MaxEntriesReturned", size), new XAttribute("Offset", offset), new XAttribute("BasePoint", "Beginning")),
                        restriction is null ? null : new XElement(restriction),
                        new XElement(M + "SortOrder", new XElement(T + "FieldOrder", new XAttribute("Order", "Descending"), Field("item:DateTimeReceived"))),
                        new XElement(M + "ParentFolderIds", left.Select(f => new XElement(f.Id)))), box.Address, ct); }
                    // папка в запросе одна — тот же отказ приходит ошибкой всего запроса
                    catch (EwsException ex) when (senders.Count > 1 && ex.Code is "ErrorRestrictionTooLong" or "ErrorInternalServerError") { tooLong.AddRange(left); break; }
                    var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                    var next = new List<Folder>();
                    for (var i = 0; i < left.Count; i++)
                    {
                        var a = i < answers.Count ? answers[i] : null;
                        if (a is null || (string?)a.Attribute("ResponseClass") == "Error")
                        {
                            // предел условий зависит и от длины адресов: не взял столько — спрашиваем половинами
                            if (senders.Count > 1 && (string?)a?.Element(M + "ResponseCode") is "ErrorRestrictionTooLong" or "ErrorInternalServerError") { tooLong.Add(left[i]); continue; }
                            notes.Add($"папка «{left[i].Path}»: {(a is null ? "нет ответа" : EwsClient.Explain((string?)a.Element(M + "ResponseCode") ?? "", (string?)a.Element(M + "MessageText") ?? ""))}");
                            continue;
                        }
                        var root = a.Element(M + "RootFolder");
                        // ответ упёрся в предел индекса: в папке может быть больше, а Exchange об этом молчит — спрашиваем по частям
                        if (pass.HasWords && offset == 0 && root is not null && Dates(root) is { Count: >= IndexLimit } dates)
                        {
                            if (SplitAt(dates, from, to) is { } mid) { dense.Add((left[i], mid)); continue; }
                            notes.Add(TooDense(left[i]));
                        }
                        var page = root?.Element(T + "Items")?.Elements().Select(e => Hit(e, box.Address, left[i])).Where(h => !seen.Contains(h.Id)).ToList() ?? [];
                        if (page.Count > 0) state.Stage(box.Address, $"{(names.Length > 0 ? "сверяю имена вложений" : "читаю найденные письма")}, {At(left[i])}");
                        if (page.Count > 0 && (pair is not null || q.Recipient.Trim().Length > 0 || q.Attachment.Trim().Length > 0 || names.Length > 0 || pass.HasWords))
                            page = await Refine(ews, box.Address, page, pass, q, names, notes, (w, label) => InFiles(left[i], w, label), n => state.Read(box.Address, n), ct, pair, aside, sentFolders.Contains(left[i]), deletedFolders.Contains(left[i]));
                        else
                        {
                            state.Read(box.Address, page.Count);
                            if (q.ShowsFound) page = page.Select(h => h with { Found = MailMatch.Found(q, Known(h), [], false) }).ToList();
                        }
                        foreach (var h in page) seen.Add(h.Id);
                        if (page.Count > 0) add(page);
                        ct.ThrowIfCancellationRequested();
                        if ((string?)root?.Attribute("IncludesLastItemInRange") == "false") next.Add(left[i]);
                    }
                    left = next;
                }
                if (tooLong.Count > 0)
                    foreach (var half in senders.Chunk((senders.Count + 1) / 2)) await Scan(tooLong, from, to, half, part);
                foreach (var (folder, mid) in dense)
                {
                    await Scan([folder], mid, to, senders, part);
                    await Scan([folder], from, mid, senders, part);
                }
            }
        }

        async Task Extra(string root, string store)
        {
            try { folders.AddRange(await Folders(ews, box.Address, root, store, ct)); }
            // архив включён не у всех — это не ошибка
            catch (EwsException ex) when (store == StoreArchive && ex.Code is "ErrorFolderNotFound" or "ErrorNonExistentMailbox" or "ErrorArchiveMailboxNotEnabled" or "ErrorItemNotFound") { }
            catch (EwsException ex) when (root == "archiverecoverableitemsroot" && ex.Code is "ErrorFolderNotFound" or "ErrorNonExistentMailbox" or "ErrorArchiveMailboxNotEnabled" or "ErrorItemNotFound") { }
            catch (EwsException ex) { notes.Add($"{store}: {ex.Message}"); }
        }
    }

    /// <summary>По словам Exchange отдаёт из папки не больше 250 писем и пишет, что это все. Столько в ответе — делим период, пока каждая часть не станет меньше.</summary>
    internal const int IndexLimit = 250;

    private static string TooDense(Folder f) => $"папка «{f.Path}»: больше {IndexLimit} подходящих писем с одним временем получения — Exchange отдаёт не все, показаны не все";

    private static List<DateTime> Dates(XElement e) => e.Descendants(T + "DateTimeReceived")
        .Select(d => DateTime.TryParse(d.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var x) ? x : default).ToList();

    /// <summary>Где разделить период [from, to), чтобы обе части стали меньше; null — короче секунды делить некуда.</summary>
    internal static DateTime? SplitAt(IReadOnlyCollection<DateTime> dates, DateTime? from, DateTime? to)
    {
        var sorted = dates.Order().ToList();
        foreach (var mid in new[] { sorted[sorted.Count / 2], sorted[^1], (from ?? sorted[0]).AddSeconds(1) })
            if ((from is null || mid > from) && (to is null || mid < to)) return mid;
        return null;
    }

    private static XElement Field(string uri) => new(T + "FieldURI", new XAttribute("FieldURI", uri));
    private static XElement Prop(string tag) => new(T + "ExtendedFieldURI", new XAttribute("PropertyTag", tag), new XAttribute("PropertyType", "String"));
    private static XElement Distinguished(string id) => new(T + "DistinguishedFolderId", new XAttribute("Id", id));

    private static XElement Shape => new(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"),
        new XElement(T + "AdditionalProperties", new[] { "item:Subject", "item:DateTimeReceived", "item:DateTimeSent", "item:Size", "item:HasAttachments", "item:DisplayTo", "message:From", "message:InternetMessageId" }.Select(Field), Prop("0x5D02")));

    /// <summary>Заведомо не почта. Остальное проверяем: у папок, перенесённых из других программ, тип бывает любым.</summary>
    private static readonly string[] NotMail = ["IPF.Appointment", "IPF.Contact", "IPF.Task", "IPF.StickyNote", "IPF.Journal", "IPF.Configuration", "IPF.Files", "IPF.ShortcutFolder"];

    /// <summary>Папки с письмами вместе с корнем. Календарь, контакты, задачи и пустые папки пропускаются.</summary>
    private static async Task<List<Folder>> Folders(EwsClient ews, string mailbox, string root, string store, CancellationToken ct)
    {
        var list = new List<Folder> { new(Distinguished(root), "/", store) };
        for (var offset = 0; ;)
        {
            var r = await ews.Call(new XElement(M + "FindFolder", new XAttribute("Traversal", "Deep"),
                new XElement(M + "FolderShape", new XElement(T + "BaseShape", "IdOnly"),
                    new XElement(T + "AdditionalProperties", Field("folder:DisplayName"), Field("folder:TotalCount"), Field("folder:FolderClass"), Prop("0x66B5"))),
                new XElement(M + "IndexedPageFolderView", new XAttribute("MaxEntriesReturned", 500), new XAttribute("Offset", offset), new XAttribute("BasePoint", "Beginning")),
                new XElement(M + "ParentFolderIds", Distinguished(root))), mailbox, ct);
            var rf = r.Descendants(M + "RootFolder").FirstOrDefault();
            var page = rf?.Element(T + "Folders")?.Elements().ToList() ?? [];
            foreach (var f in page)
            {
                var cls = (string?)f.Element(T + "FolderClass") ?? "";
                if (NotMail.Any(c => cls.StartsWith(c, StringComparison.OrdinalIgnoreCase)) || (string?)f.Element(T + "TotalCount") == "0") continue;
                var path = PathOf(f);
                list.Add(new Folder(new XElement(f.Element(T + "FolderId")!), path.Length > 0 ? path : (string?)f.Element(T + "DisplayName") ?? "", store));
            }
            offset += page.Count;
            if (page.Count == 0 || (string?)rf?.Attribute("IncludesLastItemInRange") != "false") return list;
        }
    }

    /// <summary>Разделитель бывает «\» (список папок) и U+FFFE кодом &amp;#xFFFE; (одна папка): оба — в «/», иначе пути одной папки не совпадут.</summary>
    private static string PathOf(XElement e) => (e.Descendants(T + "Value").FirstOrDefault()?.Value ?? "").Replace('\\', '/').Replace('\uFFFE', '/').Trim('/');

    private static MailHit Hit(XElement e, string mailbox, Folder folder)
    {
        var from = e.Element(T + "From")?.Element(T + "Mailbox");
        // у своих отправителей Exchange отдаёт внутренний адрес /O=…/CN=… — берём SMTP из свойства письма
        var address = (string?)from?.Element(T + "EmailAddress") ?? "";
        if (!address.Contains('@')) address = e.Element(T + "ExtendedProperty")?.Element(T + "Value")?.Value ?? "";
        return new MailHit
        {
            Mailbox = mailbox, Store = folder.Store, Folder = folder.Path,
            Id = (string?)e.Element(T + "ItemId")?.Attribute("Id") ?? "",
            Subject = (string?)e.Element(T + "Subject") ?? "",
            SenderName = (string?)from?.Element(T + "Name") ?? "", SenderAddress = address,
            To = (string?)e.Element(T + "DisplayTo") ?? "",
            Received = DateTime.TryParse((string?)e.Element(T + "DateTimeReceived"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? d.ToLocalTime() : default,
            Sent = DateTime.TryParse((string?)e.Element(T + "DateTimeSent"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var sent) ? sent : default,
            Size = long.TryParse((string?)e.Element(T + "Size"), out var s) ? s : 0,
            HasAttachments = (string?)e.Element(T + "HasAttachments") == "true",
            MessageId = (string?)e.Element(T + "InternetMessageId") ?? ""
        };
    }

    private static MailMatch.Parts Known(MailHit h) => new(h.Subject, h.SenderText, [h.To], [], null);

    /// <summary>Отбор по адресам получателей и именам вложений: читаем их у кандидатов, прошедших остальные условия. full — условия целиком: по ним называем найденное слово.</summary>
    private static async Task<List<MailHit>> Refine(EwsClient ews, string mailbox, List<MailHit> page, MailQuery q, MailQuery full, string[][] alsoNames, List<string> notes, Func<string, bool, Task<HashSet<string>>> inFiles, Action<int> read, CancellationToken ct, MailPair? pair, Action<MailHit> aside, bool sent, bool deleted)
    {
        var rcpt = MailQuery.Split(q.Recipient);
        var att = MailQuery.Split(q.Attachment);
        var result = new List<MailHit>();
        var words = full.List(full.Anywhere).Concat(full.List(full.Text)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var bodies = q.HasWords; // текст нужен, чтобы сверить фразу и понять, в письме слово или в файле
        string[] wanted = ["message:ToRecipients", "message:CcRecipients", "message:BccRecipients", "item:Attachments", "message:From", .. bodies || pair is not null ? new[] { "message:Sender" } : [], .. bodies ? new[] { "item:Body" } : []];
        foreach (var chunk in page.Chunk(bodies ? ItemsWithBody : ItemsPerGet))
        {
            var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"),
                    bodies ? new XElement(T + "BodyType", "Text") : null, new XElement(T + "AdditionalProperties", wanted.Select(Field))),
                new XElement(M + "ItemIds", chunk.Select(h => new XElement(T + "ItemId", new XAttribute("Id", h.Id))))), mailbox, ct);
            read(chunk.Length);
            var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
            for (var i = 0; i < chunk.Length; i++)
            {
                var item = i < answers.Count ? answers[i].Element(M + "Items")?.Elements().FirstOrDefault() : null;
                if (item is null && pair is null && rcpt.Length + att.Length + alsoNames.Length == 0 && !q.ChecksPhrases && !chunk[i].HasAttachments)
                {
                    // Exchange условие уже проверил, текст нужен был только для «Найдено»
                    result.Add(chunk[i] with { Found = MailMatch.Found(full, Known(chunk[i]), [], false) });
                    continue;
                }
                if (item is null) { notes.Add($"письмо «{chunk[i].SubjectText}» от {chunk[i].ReceivedText} не прочитано — условия не сверены, в результат не попало"); continue; }
                var people = People(item, "ToRecipients").Concat(People(item, "CcRecipients")).Concat(People(item, "BccRecipients")).ToList();
                var names = AttachmentNames(item);
                var direction = "";
                if (pair is not null)
                {
                    var from = Mailboxes(item, "From").Append(new MailBox(chunk[i].SenderAddress, chunk[i].SenderName)).Concat(Mailboxes(item, "Sender")).ToList();
                    // пустая запись ничего не говорит об отправителе
                    from.RemoveAll(m => m.Address.Length + m.Name.Length == 0);
                    var to = Mailboxes(item, "ToRecipients").Concat(Mailboxes(item, "CcRecipients")).Concat(Mailboxes(item, "BccRecipients")).ToList();
                    direction = pair.Match(mailbox, from, to, sent, deleted);
                    if (direction.Length == 0 && alsoNames.Length == 0) pair.Skipped(from, to);
                    if (direction.Length == 0) { aside(chunk[i] with { To = string.Join("; ", people) }); continue; }
                }
                // у отправленных писем поиск отдаёт отправителя без SMTP-адреса — берём из самого письма
                if (chunk[i].SenderAddress.Length == 0 && Addresses(item, "From").FirstOrDefault(a => a.Contains('@')) is { } smtp) chunk[i] = chunk[i] with { SenderAddress = smtp };
                if (rcpt.Length > 0 && !rcpt.Any(w => people.Any(p => p.Contains(w, StringComparison.OrdinalIgnoreCase)))) continue;
                if (att.Length > 0 && !att.Any(w => names.Any(n => MailQuery.NameMatches(n, w)))) continue;
                var inFile = false;
                var body = bodies ? (string?)item.Element(T + "Body") ?? "" : null;
                if (body is not null)
                {
                    var around = string.Join("\n", people.Concat(names).Append(chunk[i].Subject).Append(chunk[i].SenderText).Concat(People(item, "Sender")));
                    var fits = true;
                    foreach (var (field, fields) in new[] { (q.Text, ""), (q.Anywhere, around) })
                    {
                        if (q.Visible(field, fields, body)) continue;
                        inFile |= chunk[i].HasAttachments;
                        // отдельным словам Exchange верим, порядок слов фразы подтверждает индекс вложений
                        if (q.IsPhrase(field) && !(chunk[i].HasAttachments && (await inFiles(field, false)).Contains(chunk[i].Id))) { fits = false; break; }
                    }
                    if (!fits) continue;
                }
                if (alsoNames.Length > 0 && !alsoNames.Any(set => set.All(w => names.Any(n => MailQuery.NameMatches(n, w))))) continue;
                var parts = new MailMatch.Parts(chunk[i].Subject, string.Join("\n", People(item, "Sender").Prepend(chunk[i].SenderText)), people, names, body);
                var inside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (body is not null && chunk[i].HasAttachments && (inFile || words.Count > 1))
                    foreach (var w in MailMatch.Hidden(full, parts))
                        if (words.Count == 1 || w.Any(char.IsLetterOrDigit) && (await inFiles(w, true)).Contains(chunk[i].Id)) inside.Add(w);
                result.Add(chunk[i] with { Direction = direction, SentBy = SentBy(item, pair), InFile = inFile, Found = MailMatch.Found(full, parts, inside, inFile && inside.Count == 0), Attachments = string.Join("; ", names), To = people.Count > 0 ? string.Join("; ", people) : chunk[i].To });
            }
        }
        return result;
    }

    /// <summary>Фактический отправитель, если это не тот, кто в «От». Внутренний /o=… без SMTP сверяем по имени: это может быть тот же человек.</summary>
    private static string SentBy(XElement item, MailPair? pair)
    {
        if (Mailboxes(item, "From").FirstOrDefault() is not { } from || Mailboxes(item, "Sender").FirstOrDefault() is not { } by || from.Address.Length + from.Name.Length == 0 || by.Address.Length + by.Name.Length == 0) return "";
        if (by.Address.Length > 0 && by.Address.Equals(from.Address, StringComparison.OrdinalIgnoreCase) || pair?.Same(from, by) == true) return "";
        if (!(MailPair.IsSmtp(from.Address) && MailPair.IsSmtp(by.Address)) && by.Name.Equals(from.Name, StringComparison.OrdinalIgnoreCase)) return "";
        return by.Name.Length > 0 && !MailPair.IsSmtp(by.Address) ? by.Name : by.Display;
    }

    private static IEnumerable<MailBox> Mailboxes(XElement item, string field) => item.Element(T + field)?.Elements(T + "Mailbox")
        .Select(m => new MailBox((string?)m.Element(T + "EmailAddress") ?? "", (string?)m.Element(T + "Name") ?? "")) ?? [];

    private static IEnumerable<string> People(XElement item, string field) => Mailboxes(item, field).Select(m => m.Display);

    private static IEnumerable<string> Addresses(XElement item, string field) => Mailboxes(item, field).Select(m => m.Address).Where(a => a.Length > 0);

    private static List<string> AttachmentNames(XElement item) => item.Element(T + "Attachments")?.Elements()
        .Select(a => (string?)a.Element(T + "Name") ?? "").Where(n => n.Length > 0).ToList() ?? [];

    // ---------- просмотр и проверка связи ----------

    /// <summary>Текст письма и вложения. Письмо не помечается прочитанным.</summary>
    public static async Task<MailContent> Open(MailServer server, MailHit hit, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "BodyType", "Text"),
                new XElement(T + "AdditionalProperties", new[] { "item:Subject", "item:Body", "item:Attachments", "message:From", "message:ToRecipients", "message:CcRecipients", "message:BccRecipients" }.Select(Field))),
            new XElement(M + "ItemIds", new XElement(T + "ItemId", new XAttribute("Id", hit.Id)))), hit.Mailbox, ct);
        var item = r.Descendants(M + "Items").Elements().FirstOrDefault() ?? throw new EwsException("ErrorItemNotFound", "письма уже нет");
        return new MailContent(hit.SenderText, string.Join("; ", People(item, "ToRecipients")), string.Join("; ", People(item, "CcRecipients")),
            (string?)item.Element(T + "Subject") ?? "", Tidy((string?)item.Element(T + "Body") ?? ""), AttachmentNames(item), string.Join("; ", People(item, "BccRecipients")));
    }

    /// <summary>Письма из HTML приходят с десятками пустых строк подряд — оставляем одну.</summary>
    internal static string Tidy(string body) => System.Text.RegularExpressions.Regex.Replace(body.Replace("\r\n", "\n"), @"\n([ \t\u00A0]*\n){2,}", "\n\n").Trim();

    /// <summary>Проверка связи: вход и права на указанный ящик.</summary>
    public static async Task<string> Probe(MailServer server, string mailbox, CancellationToken ct)
    {
        try
        {
            using var ews = new EwsClient(server);
            var r = await ews.Call(new XElement(M + "GetFolder", new XElement(M + "FolderShape", new XElement(T + "BaseShape", "Default")),
                new XElement(M + "FolderIds", Distinguished("inbox"))), mailbox, ct);
            return $"Exchange — OK, ящик {mailbox} доступен (во входящих писем: {r.Descendants(T + "TotalCount").FirstOrDefault()?.Value ?? "?"})";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return "Exchange — " + Why(ex); }
    }
}