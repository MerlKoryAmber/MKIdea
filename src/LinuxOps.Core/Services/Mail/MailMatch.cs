namespace LinuxOps.Services.Mail;

/// <summary>Кусок текста для показа; Mark — искомое слово.</summary>
public readonly record struct MailSpan(string Text, bool Mark);

/// <summary>Какое из искомых слов нашлось и где — для столбца «Найдено» и подсветки в тексте письма.</summary>
public static class MailMatch
{
    public const string InFile = "в файле", FileUnknown = "в файле, слово не уточнено";

    /// <summary>Поля письма, по которым ищем. Body = null — текст не читали.</summary>
    internal sealed record Parts(string Subject, string Sender, IReadOnlyCollection<string> People, IReadOnlyCollection<string> Files, string? Body);

    /// <summary>Для сравнения: строчные буквы, «ё» как «е», знаки и переносы — один пробел, пробел в начале. map — место каждого символа в исходной строке.</summary>
    internal static string Flat(string s, List<int>? map = null)
    {
        var sb = new System.Text.StringBuilder(" ", s.Length + 2);
        map?.Add(0);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c) is 'ё' ? 'е' : char.ToLowerInvariant(c));
            else if (sb[^1] != ' ') sb.Append(' ');
            else continue;
            map?.Add(i);
        }
        return sb.ToString();
    }

    /// <summary>fromStart — только с начала слова: так Exchange ищет в тексте письма.</summary>
    internal static bool Has(string text, string term, bool fromStart = false) => Flat(term).Trim() is { Length: > 0 } t
        ? Flat(text).Contains(fromStart ? " " + t : t, StringComparison.Ordinal)
        : term.Length > 0 && text.Contains(term, StringComparison.OrdinalIgnoreCase);

    /// <summary>Слова «Искать везде» и «Текст письма», которых не видно в самом письме.</summary>
    internal static List<string> Hidden(MailQuery q, Parts p) =>
        q.List(q.Anywhere).Where(t => Places(p, t).Count == 0).Concat(q.List(q.Text).Where(t => !Has(p.Body ?? "", t, true))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> Places(Parts p, string t)
    {
        var where = new List<string>();
        if (Has(p.Subject, t)) where.Add("тема");
        if (p.Body is not null && Has(p.Body, t, true)) where.Add("текст");
        if (Has(p.Sender, t)) where.Add("отправитель");
        if (p.People.Any(x => Has(x, t))) where.Add("получатель");
        if (p.Files.Any(x => Has(x, t) || MailQuery.NameMatches(x, t))) where.Add("имя вложения");
        return where;
    }

    /// <summary>«Moose — в файле; Jely Fish — тема, текст». inFiles — слова, найденные внутри вложений; unknown — в файле что-то нашлось, но что именно, Exchange не сказал.</summary>
    internal static string Found(MailQuery q, Parts p, IReadOnlyCollection<string> inFiles, bool unknown)
    {
        var order = new List<string>();
        var places = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string term, params string[] where)
        {
            if (!places.TryGetValue(term, out var list)) { places[term] = list = []; order.Add(term); }
            foreach (var w in where) if (!list.Contains(w)) list.Add(w);
        }
        var words = q.List(q.Anywhere).Concat(q.List(q.Text)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var t in q.List(q.Anywhere)) if (Places(p, t) is { Count: > 0 } w) Add(t, w.ToArray());
        foreach (var t in q.List(q.Text)) if (p.Body is not null && Has(p.Body, t, true)) Add(t, "текст");
        foreach (var t in words.Where(inFiles.Contains)) Add(t, InFile);
        // слово одно — письмо найдено по нему, даже если место показать не можем
        if (words.Count == 1 && !places.ContainsKey(words[0])) Add(words[0]);
        void Own(string field, string place, Func<string, bool> has)
        {
            var list = MailQuery.Split(field);
            foreach (var t in list) if (list.Length == 1 || has(t)) Add(t, place);
        }
        Own(q.Subject, "тема", t => Has(p.Subject, t));
        Own(q.Sender, "отправитель", t => Has(p.Sender, t));
        Own(q.Recipient, "получатель", t => p.People.Any(x => x.Contains(t, StringComparison.OrdinalIgnoreCase)));
        Own(q.Attachment, "имя вложения", t => p.Files.Any(x => MailQuery.NameMatches(x, t)));
        // слова — в том порядке, в каком их ввели
        var parts = words.Where(places.ContainsKey).Concat(order.Where(t => !words.Contains(t, StringComparer.OrdinalIgnoreCase))).Select(t => places[t].Count > 0 ? $"{t} — {string.Join(", ", places[t])}" : t).ToList();
        if (unknown) parts.Add(FileUnknown);
        return string.Join("; ", parts);
    }

    /// <summary>Текст кусками: искомые слова отмечены.</summary>
    public static List<MailSpan> Mark(string text, IEnumerable<string> terms, bool fromStart = false)
    {
        var hits = new List<(int From, int To)>();
        var map = new List<int>(text.Length + 1);
        var flat = Flat(text, map);
        foreach (var term in terms)
        {
            if (Flat(term).Trim() is not { Length: > 0 } t)
            {
                if (term.Length > 0) for (var i = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(term, i + term.Length, StringComparison.OrdinalIgnoreCase)) hits.Add((i, i + term.Length));
                continue;
            }
            var (find, skip) = fromStart ? (" " + t, 1) : (t, 0);
            for (var i = flat.IndexOf(find, StringComparison.Ordinal); i >= 0; i = flat.IndexOf(find, i + find.Length, StringComparison.Ordinal))
                hits.Add((map[i + skip], map[i + find.Length - 1] + 1));
        }
        var spans = new List<MailSpan>();
        var at = 0;
        foreach (var (from, to) in hits.OrderBy(h => h.From).ThenByDescending(h => h.To))
        {
            if (to <= at) continue;
            var start = Math.Max(from, at);
            if (start > at) spans.Add(new(text[at..start], false));
            spans.Add(new(text[start..to], true));
            at = to;
        }
        if (at < text.Length) spans.Add(new(text[at..], false));
        return spans;
    }
}