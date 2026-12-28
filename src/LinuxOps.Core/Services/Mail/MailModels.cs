using System.Text.RegularExpressions;

namespace LinuxOps.Services.Mail;

/// <summary>Как понимать несколько слов в «Искать везде» и «Текст письма».</summary>
public enum MailWords { Phrase, All, Any }

/// <summary>Что искать. Условия складываются через «и»; несколько значений в одном поле через «;» — «или».</summary>
public sealed record MailQuery
{
    /// <summary>Дни включительно, по местному времени.</summary>
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    /// <summary>Слово или фраза где угодно: тема, текст, отправитель, получатели, имя вложения — достаточно одного совпадения.</summary>
    public string Anywhere { get; init; } = "";
    public MailWords Words { get; init; }
    /// <summary>Второй список: искать переписку между ним и ящиками из «Где искать». Пусто — обычный поиск. Адреса, имена и их части — как из MailPair.Parse, через «;».</summary>
    public string With { get; init; } = "";
    /// <summary>Считать адресатами и тех, кому письмо пришло через группу рассылки (по сегодняшнему составу).</summary>
    public bool WithGroups { get; init; }
    public string Sender { get; init; } = "";
    public string Recipient { get; init; } = "";
    public string Subject { get; init; } = "";
    /// <summary>Текст в теле письма: слово или фраза с начала слова, без учёта регистра (так ищет Exchange).</summary>
    public string Text { get; init; } = "";
    /// <summary>Имя вложения: часть имени или маска «*.docm».</summary>
    public string Attachment { get; init; } = "";
    public bool HasAttachments { get; init; }
    public int MinSizeKb { get; init; }
    public string MessageId { get; init; } = "";
    /// <summary>Часть пути папки, например «Входящие».</summary>
    public string Folder { get; init; } = "";
    public bool Archive { get; init; }
    public bool Recoverable { get; init; }

    /// <summary>Наборы слов: письмо подходит, если в нём есть все слова хотя бы одного набора. «;» — всегда «или».</summary>
    internal string[][] Terms(string s) => Words == MailWords.Phrase ? Split(s).Select(p => new[] { p }).ToArray()
        : Split(s).Select(p => p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).SelectMany(w => Words == MailWords.All ? [w] : w.Select(x => new[] { x })).ToArray();

    /// <summary>Искомые слова и фразы поля по одному — для столбца «Найдено» и подсветки.</summary>
    public IReadOnlyList<string> List(string s) => Terms(s).SelectMany(x => x).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    /// <summary>В условиях есть слова — есть что показать в «Найдено».</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShowsFound => new[] { Anywhere, Text, Subject, Sender, Recipient, Attachment }.Any(s => Split(s).Length > 0);

    /// <summary>Exchange находит все слова фразы, но порядок в тексте письма не соблюдает — фразы из нескольких слов сверяем сами.</summary>
    internal bool IsPhrase(string s) => Words == MailWords.Phrase && Split(s).Any(p => MailMatch.Flat(p).Trim().Contains(' '));
    internal bool ChecksPhrases => IsPhrase(Anywhere) || IsPhrase(Text);
    internal bool HasWords => Split(Anywhere).Length + Split(Text).Length > 0;

    /// <summary>Слова видны в самом письме: body — с начала слова; fields (тема, адреса, имена вложений) — любая часть, для «Искать везде». Нет — значит, нашлись внутри вложения.</summary>
    internal bool Visible(string words, string fields, string body)
    {
        var (f, b) = (MailMatch.Flat(fields), MailMatch.Flat(body));
        bool In(string s) => MailMatch.Flat(s).TrimEnd() is var p && (b.Contains(p, StringComparison.Ordinal) || f.Contains(p.TrimStart(), StringComparison.Ordinal));
        return Terms(words) is not { Length: > 0 } sets || sets.Any(set => set.All(In));
    }

    /// <summary>Запрос к индексу Exchange: фраза подряд внутри вложений, последнее слово — по началу («*»), как в тексте письма. Только буквы, цифры и пробелы — оператором запроса введённое не станет.</summary>
    internal static string FilesQuery(string phrases, DateTime? from = null, DateTime? to = null) => "attachment:(" + string.Join(" OR ", Split(phrases).Select(p =>
        "\"" + string.Join(' ', new string(p.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + "*\"").Where(p => p.Length > 3)) + ")"
        + (from is { } f ? " AND received:>=" + Iso(f) : "") + (to is { } t ? " AND received:<" + Iso(t) : "");
    /// <summary>Время UTC для запросов: другую запись даты индекс Exchange молча не понимает.</summary>
    internal static string Iso(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    public static string[] Split(string s) => s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Поиск без условий вернул бы всю почту — не выполняем.</summary>
    public string? Problem()
    {
        if (From is { } f && To is { } t && f.Date > t.Date) return "Дата «с» позже даты «по».";
        if (From is null && To is null && MinSizeKb <= 0 && !HasAttachments
            && new[] { With, Anywhere, Sender, Recipient, Subject, Text, Attachment, MessageId }.All(s => Split(s).Length == 0))
            return "Задайте хотя бы одно условие: слово, период, отправителя, получателя, тему, текст, вложение или размер.";
        return null;
    }

    /// <summary>Условия словами — в отчёт и History.</summary>
    public string Describe()
    {
        var p = new List<string>();
        if (From is not null || To is not null) p.Add("период: " + (From is { } f ? $"с {f:dd.MM.yyyy}" : "") + (To is { } t ? $" по {t:dd.MM.yyyy}" : ""));
        void Add(string name, string v) { if (v.Trim().Length > 0) p.Add($"{name}: {v.Trim()}"); }
        var how = (Split(Anywhere).Concat(Split(Text)).Any(x => x.Contains(' ')) ? Words : MailWords.Phrase) switch
        {
            MailWords.All => " (все слова)", MailWords.Any => " (любое из слов)", _ => ""
        };
        Add("везде" + how, Anywhere);
        if (With.Trim().Length > 0)
        {
            var list = Split(With);
            p.Add($"переписка в обе стороны со списком ({list.Length}): {string.Join(", ", list.Take(20))}{(list.Length > 20 ? $" и ещё {list.Length - 20}" : "")}{(WithGroups ? ", включая группы рассылки" : "")}");
        }
        Add("отправитель", Sender);
        Add("получатель", Recipient);
        Add("тема", Subject);
        Add("текст" + how, Text);
        Add("вложение", Attachment);
        if (HasAttachments) p.Add("только с вложениями");
        if (MinSizeKb > 0) p.Add($"от {MinSizeKb} КБ");
        Add("Message-ID", MessageId);
        Add("папка", Folder);
        if (Archive) p.Add("и в архиве");
        if (Recoverable) p.Add("и в удалённых, доступных к восстановлению");
        return string.Join("; ", p);
    }

    internal static bool NameMatches(string name, string pattern) => pattern.IndexOfAny(['*', '?']) < 0
        ? name.Contains(pattern, StringComparison.OrdinalIgnoreCase)
        : Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
}

public sealed record MailBox(string Address, string Name)
{
    public string Display => Name.Length > 0 && !Name.Equals(Address, StringComparison.OrdinalIgnoreCase) ? $"{Name} <{Address}>" : Address;
}

/// <summary>Найденное письмо.</summary>
public sealed record MailHit
{
    public string Mailbox { get; init; } = "";
    /// <summary>«Почта», «Архив», «Удалённые (восстановимые)».</summary>
    public string Store { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Id { get; init; } = "";
    public string Subject { get; init; } = "";
    public string SenderName { get; init; } = "";
    public string SenderAddress { get; init; } = "";
    public string To { get; init; } = "";
    public DateTime Received { get; init; }
    /// <summary>Когда отправлено (UTC): у копий одного письма совпадает.</summary>
    public DateTime Sent { get; init; }
    public long Size { get; init; }
    public bool HasAttachments { get; set; }
    /// <summary>Имена вложений — читаются, только когда нужны для отбора.</summary>
    public string Attachments { get; set; } = "";
    public string MessageId { get; init; } = "";
    /// <summary>Искомые слова — внутри вложения, в самом письме их нет.</summary>
    public bool InFile { get; init; }
    /// <summary>Какое слово нашлось и где: «Moose — в файле; Jely Fish — тема, текст».</summary>
    public string Found { get; init; } = "";

    /// <summary>Переписка между списками: «1 → 2», «2 → 1», «1 ↔ 2», «? → 2» — отправитель старого или удалённого письма не определён; при группе — «1 → 2, через sales@…».</summary>
    public string Direction { get; init; } = "";
    /// <summary>Это же письмо в других ящиках (только в переписке между списками).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<MailHit> Copies { get; set; } = [];
    public string MailboxText => Copies.Count == 0 ? Mailbox : string.Join("; ", Copies.Select(c => c.Mailbox).Prepend(Mailbox).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>Что с письмом сделали из LinuxOps — в список и отчёт.</summary>
    public string State { get; set; } = "";
    public bool InRecoverable => Store.StartsWith(MailSearch.StoreRecoverable, StringComparison.Ordinal);

    public string SubjectText => Subject.Length > 0 ? Subject : "(без темы)";
    /// <summary>Кто отправил на самом деле, если в «От» другой: письмо от чужого имени или пересланное приглашение на встречу (в «От» остаётся организатор).</summary>
    public string SentBy { get; init; } = "";
    public string SenderText => SentBy.Length > 0 ? $"{SentBy} от имени {FromText}" : FromText;
    private string FromText => SenderAddress.Length == 0 ? SenderName : SenderName.Length > 0 && !SenderName.Equals(SenderAddress, StringComparison.OrdinalIgnoreCase) ? $"{SenderName} <{SenderAddress}>" : SenderAddress;
    public string ReceivedText => Received == default ? "" : Received.ToString("dd.MM.yyyy HH:mm");
    public string SizeText => Size >= 1 << 20 ? $"{Size / 1048576.0:0.0} МБ" : $"{Math.Max(1, Size / 1024)} КБ";
    public string Place => Store == MailSearch.StoreMail ? Folder : $"{Store}: {Folder}";
    public string AttachText => InFile ? "в файле" : HasAttachments ? "есть" : "";
}

/// <summary>Итог по ящику. Error — ящик не проверен; Notes — проверен не полностью.</summary>
public sealed record MailBoxResult(MailBox Box, int Found, long Bytes, string Error, string Notes)
{
    public bool Complete => Error.Length == 0 && Notes.Length == 0;
}

public sealed class MailReport
{
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public DateTime FinishedAt { get; set; }
    public string Server { get; init; } = "";
    public string Account { get; init; } = "";
    public string Scope { get; init; } = "";
    public MailQuery Query { get; init; } = new();
    public List<MailHit> Hits { get; init; } = [];
    public List<MailBoxResult> Boxes { get; init; } = [];
    public int Requested { get; set; }
    /// <summary>Оговорки ко всему поиску, а не к одному ящику.</summary>
    public List<string> Notes { get; init; } = [];
    /// <summary>Переписка: имена без почтового адреса и посторонние из писем, не попавших в результат.</summary>
    public List<MailSeenName> Names { get; init; } = [];
    public bool Cancelled { get; set; }

    public string Summary
    {
        get
        {
            var with = Boxes.Count(b => b.Found > 0);
            var failed = Boxes.Count(b => b.Error.Length > 0);
            var partial = Boxes.Count(b => b.Error.Length == 0 && b.Notes.Length > 0);
            var copies = Hits.Sum(h => h.Copies.Count);
            return $"Найдено писем: {Hits.Count}{(copies > 0 ? $" (с копиями в других ящиках: {Hits.Count + copies})" : "")}, ящиков с ними: {with} из {Requested}"
                + (failed > 0 ? $" · не проверены: {failed}" : "") + (partial > 0 ? $" · проверены частично: {partial}" : "")
                + (Cancelled ? " · остановлено, результат неполный" : "");
        }
    }

    /// <summary>Что не проверено — чтобы «ничего не найдено» не читалось как «писем нет».</summary>
    public string ProblemsText => string.Join("\n", Notes.Concat(Boxes.Where(b => !b.Complete).Take(20).Select(b => $"{b.Box.Address}: {(b.Error.Length > 0 ? b.Error : b.Notes)}")))
        + (Boxes.Count(b => !b.Complete) is > 20 and var n ? $"\n… и ещё {n - 20} — полностью в отчёте" : "");
}

/// <summary>Содержимое письма для просмотра.</summary>
public sealed record MailContent(string From, string To, string Cc, string Subject, string Body, List<string> Attachments, string Bcc = "");