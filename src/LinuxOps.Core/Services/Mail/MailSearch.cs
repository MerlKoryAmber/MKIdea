using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Поиск писем по ящикам Exchange. Только чтение: письма не меняются и не помечаются прочитанными.
/// Условия проверяет сам Exchange (точно, частью слова); имя вложения и адрес получателя он по условию не находит — их сверяем здесь.
/// </summary>
public static class MailSearch
{
    public const string StoreMail = "Почта", StoreArchive = "Архив", StoreRecoverable = "Удалённые (восстановимые)";
    private const int Parallel = 4, FoldersPerCall = 10, PageSize = 100, ItemsPerGet = 50, ItemsWithBody = 10;
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M;

    private sealed record Folder(XElement Id, string Path, string Store);

    public static async Task<MailReport> Run(MailServer server, string scope, IReadOnlyList<MailBox> boxes, MailQuery q,
        Action<string>? progress, Action<IReadOnlyList<MailHit>>? found, CancellationToken ct)
    {
        if (q.Problem() is { } bad) throw new InvalidOperationException(bad);
        var report = new MailReport { Server = new Uri(server.Url).Host, Account = server.Account, Scope = scope, Query = q, Requested = boxes.Count };
        using var ews = new EwsClient(server);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hits = new ConcurrentBag<MailHit>();
        var results = new ConcurrentBag<MailBoxResult>();
        var total = 0;
        var state = new MailProgress(boxes.Count);
        // ход — по часам, а не по событиям: долгий ответ Exchange не выглядит зависанием
        using var ticking = new CancellationTokenSource();
        var ticker = progress is null ? Task.CompletedTask : Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            try { while (await timer.WaitForNextTickAsync(ticking.Token)) progress(state.Text(q.Limit)); }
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
                        // предел общий на все ящики: лишнее не берём, остальные запросы останавливаем
                        var take = Math.Min(page.Count, q.Limit - (Interlocked.Add(ref total, page.Count) - page.Count));
                        if (take > 0)
                        {
                            var part = page.Take(take).ToList();
                            mine.AddRange(part);
                            found?.Invoke(part);
                        }
                        if (take < page.Count) { report.Truncated = true; stop.Cancel(); }
                    }, token);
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
        report.Boxes.AddRange(results.OrderByDescending(r => r.Found).ThenBy(r => r.Box.Address, StringComparer.OrdinalIgnoreCase));
        report.Hits.AddRange(hits.OrderByDescending(h => h.Received));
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

    private static async Task Box(EwsClient ews, MailBox box, MailQuery q, List<string> notes, MailProgress state, Action<List<MailHit>> add, CancellationToken ct)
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

        string At(Folder f) => $"папка {folders.IndexOf(f) + 1} из {folders.Count} «{f.Path}»";

        async Task Pass(MailQuery pass, string[][] names)
        {
            foreach (var chunk in folders.Chunk(FoldersPerCall)) await Scan(chunk.ToList(), null, null);

            async Task Scan(List<Folder> left, DateTime? from, DateTime? to)
            {
                var restriction = Restriction(pass, from, to);
                var size = pass.HasWords ? IndexLimit : PageSize;
                var dense = new List<(Folder Folder, DateTime Mid)>();
                var what = names.Length > 0 ? "имена вложений" : pass.HasWords ? "поиск по словам" : "поиск по условиям";
                for (var offset = 0; left.Count > 0; offset += size)
                {
                    state.Stage(box.Address, $"{what}, {At(left[0])}, жду ответа Exchange");
                    var r = await ews.Call(new XElement(M + "FindItem", new XAttribute("Traversal", "Shallow"), Shape,
                        new XElement(M + "IndexedPageItemView", new XAttribute("MaxEntriesReturned", size), new XAttribute("Offset", offset), new XAttribute("BasePoint", "Beginning")),
                        restriction is null ? null : new XElement(restriction),
                        new XElement(M + "SortOrder", new XElement(T + "FieldOrder", new XAttribute("Order", "Descending"), Field("item:DateTimeReceived"))),
                        new XElement(M + "ParentFolderIds", left.Select(f => new XElement(f.Id)))), box.Address, ct);
                    var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                    var next = new List<Folder>();
                    for (var i = 0; i < left.Count; i++)
                    {
                        var a = i < answers.Count ? answers[i] : null;
                        if (a is null || (string?)a.Attribute("ResponseClass") == "Error")
                        {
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
                        if (page.Count > 0 && (q.Recipient.Trim().Length > 0 || q.Attachment.Trim().Length > 0 || names.Length > 0 || pass.HasWords))
                            page = await Refine(ews, box.Address, page, pass, q, names, notes, (w, label) => InFiles(left[i], w, label), n => state.Read(box.Address, n), ct);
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
                foreach (var (folder, mid) in dense)
                {
                    await Scan([folder], mid, to);
                    await Scan([folder], from, mid);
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
        new XElement(T + "AdditionalProperties", new[] { "item:Subject", "item:DateTimeReceived", "item:Size", "item:HasAttachments", "item:DisplayTo", "message:From", "message:InternetMessageId" }.Select(Field), Prop("0x5D02")));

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
                if (cls.Length > 0 && !cls.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase) || (string?)f.Element(T + "TotalCount") == "0") continue;
                var path = (f.Descendants(T + "Value").FirstOrDefault()?.Value ?? "").Replace('\\', '/').Trim('/');
                list.Add(new Folder(new XElement(f.Element(T + "FolderId")!), path.Length > 0 ? path : (string?)f.Element(T + "DisplayName") ?? "", store));
            }
            offset += page.Count;
            if (page.Count == 0 || (string?)rf?.Attribute("IncludesLastItemInRange") != "false") return list;
        }
    }

    // ---------- условия ----------

    private static readonly string[] SenderProps = ["0x5D02", "0x5D01", "0x0042", "0x0C1A", "0x0065", "0x0C1F"];

    /// <summary>null — серверных условий нет (только получатель): сверяем все письма сами.</summary>
    internal static XElement? Restriction(MailQuery q, DateTime? partFrom = null, DateTime? partTo = null)
    {
        var all = new List<XElement>();
        XElement Cmp(string op, string field, string value) => new(T + op, Field(field), new XElement(T + "FieldURIOrConstant", new XElement(T + "Constant", new XAttribute("Value", value))));
        XElement Has(XElement field, string v) => new(T + "Contains", new XAttribute("ContainmentMode", "Substring"), new XAttribute("ContainmentComparison", "IgnoreCase"),
            field, new XElement(T + "Constant", new XAttribute("Value", v)));
        XElement Any(IEnumerable<XElement> parts) => parts.ToList() is var l && l.Count == 1 ? l[0] : new XElement(T + "Or", l);
        XElement Every(IEnumerable<XElement> parts) => parts.ToList() is var l && l.Count == 1 ? l[0] : new XElement(T + "And", l);
        static string Utc(DateTime d) => MailQuery.Iso(DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime());

        if (q.From is { } f) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:DateTimeReceived", Utc(f.Date)));
        if (q.To is { } t) all.Add(Cmp("IsLessThan", "item:DateTimeReceived", Utc(t.Date.AddDays(1))));
        if (partFrom is { } pf) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:DateTimeReceived", MailQuery.Iso(pf)));
        if (partTo is { } pt) all.Add(Cmp("IsLessThan", "item:DateTimeReceived", MailQuery.Iso(pt)));
        if (q.MinSizeKb > 0) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:Size", (q.MinSizeKb * 1024L).ToString(CultureInfo.InvariantCulture)));
        if (q.HasAttachments || MailQuery.Split(q.Attachment).Length > 0) all.Add(Cmp("IsEqualTo", "item:HasAttachments", "true"));
        // везде: 0x0E04 / 0x0E03 — «Кому» и «Копия», как их видно в письме
        if (q.Terms(q.Anywhere) is { Length: > 0 } words)
            all.Add(Any(words.Select(set => Every(set.Select(s => Any(SenderProps.Concat(["0x0E04", "0x0E03"]).Select(p => Has(Prop(p), s)).Append(Has(Field("item:Subject"), s)).Append(Has(Field("item:Body"), s))))))));
        // отправитель: адрес и имя, «от имени» и фактический (0x5D02/0x5D01 — SMTP, 0x0042/0x0C1A — имена, 0x0065/0x0C1F — адрес внешних)
        if (MailQuery.Split(q.Sender) is { Length: > 0 } senders)
            all.Add(Any(senders.SelectMany(s => SenderProps.Select(p => Has(Prop(p), s)))));
        if (MailQuery.Split(q.Subject) is { Length: > 0 } subjects) all.Add(Any(subjects.Select(s => Has(Field("item:Subject"), s))));
        if (MailQuery.Split(q.MessageId) is { Length: > 0 } ids) all.Add(Any(ids.Select(s => Cmp("IsEqualTo", "message:InternetMessageId", "<" + s.Trim('<', '>') + ">"))));
        // текст — последним: остальные условия дешевле и сужают выборку
        if (q.Terms(q.Text) is { Length: > 0 } texts) all.Add(Any(texts.Select(set => Every(set.Select(s => Has(Field("item:Body"), s))))));
        return all.Count == 0 ? null : new XElement(M + "Restriction", all.Count == 1 ? all[0] : new XElement(T + "And", all));
    }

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
            Size = long.TryParse((string?)e.Element(T + "Size"), out var s) ? s : 0,
            HasAttachments = (string?)e.Element(T + "HasAttachments") == "true",
            MessageId = (string?)e.Element(T + "InternetMessageId") ?? ""
        };
    }

    private static MailMatch.Parts Known(MailHit h) => new(h.Subject, h.SenderText, [h.To], [], null);

    /// <summary>Отбор по адресам получателей и именам вложений: читаем их у кандидатов, прошедших остальные условия. full — условия целиком: по ним называем найденное слово.</summary>
    private static async Task<List<MailHit>> Refine(EwsClient ews, string mailbox, List<MailHit> page, MailQuery q, MailQuery full, string[][] alsoNames, List<string> notes, Func<string, bool, Task<HashSet<string>>> inFiles, Action<int> read, CancellationToken ct)
    {
        var rcpt = MailQuery.Split(q.Recipient);
        var att = MailQuery.Split(q.Attachment);
        var result = new List<MailHit>();
        var words = full.List(full.Anywhere).Concat(full.List(full.Text)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var bodies = q.HasWords; // текст нужен, чтобы сверить фразу и понять, в письме слово или в файле
        string[] wanted = ["message:ToRecipients", "message:CcRecipients", "message:BccRecipients", "item:Attachments", .. bodies ? new[] { "message:Sender", "item:Body" } : []];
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
                if (item is null && rcpt.Length + att.Length + alsoNames.Length == 0 && !q.ChecksPhrases && !chunk[i].HasAttachments)
                {
                    // Exchange условие уже проверил, текст нужен был только для «Найдено»
                    result.Add(chunk[i] with { Found = MailMatch.Found(full, Known(chunk[i]), [], false) });
                    continue;
                }
                if (item is null) { notes.Add($"письмо «{chunk[i].SubjectText}» от {chunk[i].ReceivedText} не прочитано — условия не сверены, в результат не попало"); continue; }
                var people = People(item, "ToRecipients").Concat(People(item, "CcRecipients")).Concat(People(item, "BccRecipients")).ToList();
                var names = AttachmentNames(item);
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
                result.Add(chunk[i] with { InFile = inFile, Found = MailMatch.Found(full, parts, inside, inFile && inside.Count == 0), Attachments = string.Join("; ", names), To = people.Count > 0 ? string.Join("; ", people) : chunk[i].To });
            }
        }
        return result;
    }

    private static IEnumerable<string> People(XElement item, string field) => item.Element(T + field)?.Elements(T + "Mailbox")
        .Select(m => new MailBox((string?)m.Element(T + "EmailAddress") ?? "", (string?)m.Element(T + "Name") ?? "").Display) ?? [];

    private static List<string> AttachmentNames(XElement item) => item.Element(T + "Attachments")?.Elements()
        .Select(a => (string?)a.Element(T + "Name") ?? "").Where(n => n.Length > 0).ToList() ?? [];

    // ---------- просмотр и проверка связи ----------

    /// <summary>Текст письма и вложения. Письмо не помечается прочитанным.</summary>
    public static async Task<MailContent> Open(MailServer server, MailHit hit, CancellationToken ct)
    {
        using var ews = new EwsClient(server);
        var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "BodyType", "Text"),
                new XElement(T + "AdditionalProperties", new[] { "item:Subject", "item:Body", "item:Attachments", "message:From", "message:ToRecipients", "message:CcRecipients" }.Select(Field))),
            new XElement(M + "ItemIds", new XElement(T + "ItemId", new XAttribute("Id", hit.Id)))), hit.Mailbox, ct);
        var item = r.Descendants(M + "Items").Elements().FirstOrDefault() ?? throw new EwsException("ErrorItemNotFound", "письма уже нет");
        return new MailContent(hit.SenderText, string.Join("; ", People(item, "ToRecipients")), string.Join("; ", People(item, "CcRecipients")),
            (string?)item.Element(T + "Subject") ?? "", Tidy((string?)item.Element(T + "Body") ?? ""), AttachmentNames(item));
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