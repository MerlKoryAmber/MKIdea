using System.DirectoryServices.Protocols;
using System.Text.RegularExpressions;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Переписка ящиков (первый список) с адресами (второй). Ищем только в ящиках первого; второй — это то, что написано в «От» и «Кому»:
/// адрес целиком либо кусок имени или адреса. Человек может быть в обоих. Письмо подходит, если отправитель из одного списка, а получатель — из другого.
/// </summary>
public sealed class MailPair
{
    public const string There = "1 → 2", Back = "2 → 1", Both = "1 ↔ 2";

    internal sealed class Person(MailBox box)
    {
        public MailBox Box { get; } = box;
        public bool First, Second;
        /// <summary>Все его адреса: SMTP и внутренний /o=…</summary>
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase) { box.Address };
    }

    private readonly Dictionary<string, Person> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<Person>> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Person> _people = [];
    /// <summary>Второй список: куски имён и адресов.</summary>
    private readonly List<string> _parts = [];

    /// <summary>Что в сверке неполно — в итог поиска.</summary>
    public string Note { get; internal set; } = "";
    internal IReadOnlyList<Person> People => _people;
    /// <summary>Где искать: ящики первого списка, каждый человек один раз.</summary>
    public IReadOnlyList<MailBox> Boxes => _people.Where(p => p.First).Select(p => p.Box).ToList();
    /// <summary>Кого спрашивать у Exchange в отправителях.</summary>
    internal IEnumerable<string> Senders => _people.SelectMany(p => p.Names).Concat(_parts);

    /// <summary>second — как из <see cref="Parse"/>.</summary>
    public MailPair(IEnumerable<MailBox> first, IEnumerable<string> second)
    {
        foreach (var b in first) Add(b).First = true;
        foreach (var s in second)
            if (IsWhole(s)) Add(new MailBox(s, "")).Second = true; else _parts.Add(s);
        Person Add(MailBox b)
        {
            if (_byName.TryGetValue(b.Address, out var p)) return p;
            _people.Add(p = new Person(b));
            return _byName[b.Address] = p;
        }
    }

    /// <summary>Адрес целиком (SMTP или внутренний /o=…) сверяется полностью, иначе ivan@x.ru нашёл бы и aivan@x.ru; остальное — как часть имени или адреса.</summary>
    internal static bool IsWhole(string s) => s.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(s, @"^[^\s@]+@[^\s@]+\.[^\s@.]+$");

    /// <summary>
    /// Второй список, введённый вручную: по одному в строке или через «;». Имена бывают из нескольких слов и с запятой, поэтому пробел и запятая делят только адреса.
    /// Из «Иванов Иван &lt;ivan@x.ru&gt;» берётся адрес.
    /// </summary>
    public static List<string> Parse(string text)
    {
        var list = new List<string>();
        foreach (var line in text.Split([';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = 0;
            foreach (Match m in Regex.Matches(line, @"<\s*([^<>\s]+@[^<>\s]+)\s*>"))
            {
                // перед <адресом> — его имя; но там могли остаться и другие адреса через запятую
                foreach (var part in line[at..m.Index].Split(',')) if (part.Contains('@')) Plain(part);
                list.Add(m.Groups[1].Value);
                at = m.Index + m.Length;
            }
            Plain(line[at..]);
        }
        void Plain(string s)
        {
            if (!s.Contains('@')) { list.Add(s.Trim(' ', ',')); return; }
            foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!part.Contains('@')) list.Add(part);
                else if (words.All(w => w.Contains('@'))) list.AddRange(words);
                else throw new InvalidOperationException($"Второй список: «{part}» — имя и адрес вместе. Разделите их через «;» или оставьте одно.");
            }
        }
        list = list.Select(s => s.Trim(' ', '<', '>', '"', '\'', '*')).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) throw new InvalidOperationException("Укажите второй список: адреса, имена или их части.");
        if (list.FirstOrDefault(s => s.Contains('*')) is { } star) throw new InvalidOperationException($"Второй список: «*» внутри не поддерживается ({star}). Напишите просто часть имени или адреса.");
        if (list.FirstOrDefault(s => s.Length < 2 || !s.Any(char.IsLetterOrDigit)) is { } tiny) throw new InvalidOperationException($"Второй список: «{tiny}» — слишком коротко, подойдёт почти любое письмо.");
        return list;
    }

    /// <summary>Другие адреса того же человека. Если под другим адресом он уже записан отдельно — это один человек.</summary>
    internal void Alias(Person p, IEnumerable<string> names)
    {
        foreach (var n in names)
        {
            if (_byName.TryGetValue(n, out var other) && !ReferenceEquals(other, p))
            {
                (p.First, p.Second) = (p.First || other.First, p.Second || other.Second);
                foreach (var x in other.Names) { p.Names.Add(x); _byName[x] = p; }
                _people.Remove(other);
            }
            p.Names.Add(n);
            _byName[n] = p;
        }
    }

    internal void Group(IEnumerable<string> names, Person member)
    {
        foreach (var n in names)
            if (_groups.TryGetValue(n, out var set)) set.Add(member); else _groups[n] = [member];
    }

    /// <summary>
    /// Направление или пусто. mailbox — ящик, где лежит письмо: пришло от человека из второго списка — это «2 → 1», даже если ящика нет среди получателей
    /// (скрытая копия, рассылка). sent — письмо из «Отправленных»: отправил ящик, даже если в «От» другой адрес (от имени отдела, внутренний /o=…).
    /// Группа рассылки — только если лично никто не указан.
    /// </summary>
    internal string Match(string mailbox, IEnumerable<MailBox> from, IReadOnlyCollection<MailBox> to, bool sent = false)
    {
        var senders = from.ToList();
        var received = !sent && Known(mailbox) is { First: true } owner && !senders.Any(s => ReferenceEquals(Known(s), owner));
        // первым — «От»; фактический отправитель (письмо от имени другого) — только если «От» не из списков
        foreach (var s in senders)
        {
            var p = sent ? Known(mailbox) : Known(s);
            var others = to.Where(r => !Same(s, r) && !(sent && ReferenceEquals(Known(r), p))).ToList(); // письма самому себе не показываем
            var there = p is { First: true } && others.Any(InSecond);
            var back = InSecond(s) && (received || others.Any(r => Known(r) is { First: true }));
            if (there || back) return there && back ? Both : there ? There : Back;
            if (p is not { First: true }) continue;
            var via = to.Select(t => t.Address).Where(t => _groups.TryGetValue(t, out var g) && g.Any(m => !ReferenceEquals(m, p))).ToList();
            if (via.Count > 0) return $"{There}, через {string.Join(", ", via)}";
        }
        return "";
    }

    private Person? Known(string name) => _byName.GetValueOrDefault(name);
    /// <summary>У внешних вместо имени бывает сам адрес, иногда в кавычках.</summary>
    private Person? Known(MailBox m) => Known(m.Address) ?? Known(m.Name.Trim(' ', '\'', '"'));

    private bool Same(MailBox a, MailBox b) => a.Address.Length > 0 && a.Address.Equals(b.Address, StringComparison.OrdinalIgnoreCase) || Known(a) is { } p && ReferenceEquals(p, Known(b));

    /// <summary>Куски сверяем с именем и SMTP-адресом; во внутреннем /o=… — служебные слова, общие для всех.</summary>
    private bool InSecond(MailBox m) => Known(m) is { Second: true }
        || _parts.Any(f => m.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || m.Address.Contains('@') && m.Address.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>Похоже на одно письмо: совпали Message-ID, тема и время отправки. Этого мало — бывают программы, у которых всё это одинаково у разных писем.</summary>
    private static string Key(MailHit h) => h.MessageId.Length > 0 && h.Sent != default ? $"{h.MessageId}\n{h.Subject}\n{h.Sent:O}" : $"id\n{h.Mailbox}\n{h.Id}";

    /// <summary>Письма, у которых перед склейкой надо сверить содержимое.</summary>
    internal static List<MailHit> Doubtful(IEnumerable<MailHit> hits, IEnumerable<MailHit> rest)
    {
        var more = rest.ToLookup(Key);
        return hits.GroupBy(Key).Select(g => g.Concat(more[g.Key]).ToList()).Where(g => g.Count > 1).SelectMany(g => g).ToList();
    }

    /// <summary>
    /// Одно письмо из разных ящиков — одной строкой. rest — копии, не подошедшие сами: в ящике получателя скрытой копии его имени в письме нет.
    /// Строка удаляется вместе с копиями, поэтому склеиваем только при одинаковом содержимом (content); не прочитано (null) или другое — отдельной строкой.
    /// Главной берём копию из почты отправителя: только в ней видна скрытая копия.
    /// </summary>
    internal List<MailHit> Merge(IEnumerable<MailHit> hits, IEnumerable<MailHit> rest, Func<MailHit, string?> content)
    {
        var more = rest.ToLookup(Key);
        var rows = new List<MailHit>();
        foreach (var g in hits.GroupBy(Key))
        {
            foreach (var same in g.Concat(more[g.Key]).DistinctBy(h => (h.Mailbox, h.Id)).GroupBy(h => content(h) ?? $"id\n{h.Mailbox}\n{h.Id}"))
            {
                var all = same.OrderBy(h => h.Direction.Length == 0).ThenBy(h => h.Store == MailSearch.StoreMail ? 0 : h.InRecoverable ? 2 : 1)
                    .ThenBy(h => _byName.TryGetValue(h.SenderAddress, out var s) && _byName.GetValueOrDefault(h.Mailbox) == s ? 0 : 1).ThenBy(h => h.Mailbox, StringComparer.OrdinalIgnoreCase).ToList();
                // похожее письмо с другим содержимым не прячем: направление — как у найденного
                var main = all[0].Direction.Length > 0 ? all[0] : all[0] with { Direction = g.First().Direction };
                main.Copies = all.Skip(1).ToList();
                rows.Add(main);
            }
        }
        return rows;
    }

    // ---------- Active Directory: другие адреса и группы ----------

    private const int Batch = 40;
    private const string OnlyGiven = "другие адреса тех же людей не учтены, сверялись только указанные; письма, отправленные из ящика, надёжно находятся лишь в «Отправленных»";

    /// <summary>
    /// Дополняет списки из AD (только чтение): остальные адреса людей и, если нужны группы, — почтовые группы, где состоят люди с полным адресом из второго списка, со вложенными.
    /// Без контроллера домена сверяются адреса как введены; для групп он обязателен.
    /// </summary>
    public static async Task<MailPair> Resolve(MailServer server, IReadOnlyList<MailBox> first, IReadOnlyList<string> second, bool groups, Action<string>? progress, CancellationToken ct)
    {
        if (server.Current || server.Directory.Length > 0) return await Resolve(() => MailDirectory.Connect(server), first, second, groups, progress, ct);
        return groups ? throw new InvalidOperationException("Для групп рассылки нужен контроллер домена: укажите его в «Подключение…» или снимите галку.")
            : new MailPair(first, second) { Note = "контроллер домена не задан: " + OnlyGiven };
    }

    /// <summary>connect — чем подключиться к AD: веб входит через LDAPS из своих настроек.</summary>
    public static async Task<MailPair> Resolve(Func<LdapConnection> connect, IReadOnlyList<MailBox> first, IReadOnlyList<string> second, bool groups, Action<string>? progress, CancellationToken ct)
    {
        var pair = new MailPair(first, second);
        // при сбое на полпути списки остались бы дополнены частично — работаем с отдельным экземпляром
        var full = new MailPair(first, second);
        var work = Task.Factory.StartNew(() => full.Load(connect, groups, progress, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await work.WaitAsync(TimeSpan.FromMinutes(groups ? 15 : 2), ct);
            if (groups && full._parts.Count > 0) full.Note = "группы рассылки учтены только для полных адресов второго списка, для частей имён и адресов — нет";
            return full;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var why = ex is TimeoutException ? "контроллер домена не ответил вовремя" : MailDirectory.Why(ex);
            if (groups) throw new InvalidOperationException("Состав групп рассылки не прочитан, поиск не начат: " + why);
            pair.Note = $"Active Directory — {why}: " + OnlyGiven;
            return pair;
        }
    }

    private void Load(Func<LdapConnection> connect, bool groups, Action<string>? progress, CancellationToken ct)
    {
        using var ldap = connect();
        var root = MailDirectory.Value(MailDirectory.Read(ldap, "", "(objectClass=*)", SearchScope.Base, ["defaultNamingContext"], ct).FirstOrDefault()
            ?? throw new InvalidOperationException("контроллер домена не ответил на запрос"), "defaultNamingContext");
        string[] attrs = ["mail", "proxyAddresses", "legacyExchangeDN"];
        var members = new List<(Person Person, string Dn)>();
        foreach (var chunk in _people.ToList().Chunk(Batch))
        {
            progress?.Invoke("Адреса людей из AD…");
            var filter = "(|" + string.Concat(chunk.Select(p => MailDirectory.Escape(p.Box.Address)).Select(a => a.StartsWith('/') ? $"(legacyExchangeDN={a})(proxyAddresses=x500:{a})" : $"(mail={a})(proxyAddresses=smtp:{a})")) + ")";
            foreach (var e in MailDirectory.Read(ldap, root, filter, SearchScope.Subtree, attrs, ct))
            {
                var names = Names(e);
                if (names.Select(n => _byName.GetValueOrDefault(n)).FirstOrDefault(p => p is not null) is not { } person) continue;
                Alias(person, names);
                if (person.Second) members.Add((person, e.DistinguishedName));
            }
        }
        if (!groups) return;
        for (var i = 0; i < members.Count; i++)
        {
            progress?.Invoke($"Группы рассылки: {i + 1} из {members.Count}…");
            foreach (var e in MailDirectory.Read(ldap, root, $"(&(objectCategory=group)(mail=*)(member:1.2.840.113556.1.4.1941:={MailDirectory.Escape(members[i].Dn)}))", SearchScope.Subtree, attrs, ct))
                Group(Names(e), members[i].Person);
        }
    }

    private static List<string> Names(SearchResultEntry e)
    {
        var proxies = e.Attributes["proxyAddresses"] is { Count: > 0 } a ? a.GetValues(typeof(string)).OfType<string>() : [];
        return Names(MailDirectory.Value(e, "mail"), MailDirectory.Value(e, "legacyExchangeDN"), proxies);
    }

    internal static List<string> Names(string mail, string legacy, IEnumerable<string> proxies) => proxies
        .Select(p => p.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase) || p.StartsWith("x500:", StringComparison.OrdinalIgnoreCase) ? p[5..] : "")
        .Prepend(legacy).Prepend(mail).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
