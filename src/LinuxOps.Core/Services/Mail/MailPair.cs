using System.Collections.Concurrent;
using System.DirectoryServices.Protocols;
using System.Text.RegularExpressions;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Переписка ящиков (первый список) с адресами (второй). Ищем только в ящиках первого; второй — это то, что написано в «От» и «Кому»:
/// адрес целиком либо кусок имени или адреса. Человек может быть в обоих. Письмо подходит, если отправитель из одного списка, а получатель — из другого.
/// </summary>
public sealed class MailPair
{
    public const string There = "1 → 2", Back = "2 → 1", Both = "1 ↔ 2", Unsure = "? → 2";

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
    /// <summary>Имя из AD → человек; null — тёзки.</summary>
    private readonly Dictionary<string, Person?> _byTitle = new(StringComparer.Ordinal);
    /// <summary>Второй список: куски имён и адресов.</summary>
    private readonly List<string> _parts = [];

    /// <summary>Что в сверке неполно — в итог поиска.</summary>
    public string Note { get; internal set; } = "";
    internal IReadOnlyList<Person> People => _people;
    /// <summary>Где искать: ящики первого списка, каждый человек один раз.</summary>
    public IReadOnlyList<MailBox> Boxes => _people.Where(p => p.First).Select(p => p.Box).ToList();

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
            if (!s.Contains('@') || IsNotes(s)) { list.Add(s.Trim(' ', ',')); return; }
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

    /// <summary>Запись Lotus целиком: «Ivan Ivanov/HQ/Company@Company», «Ivan Ivanov@Company». Домен Notes — без точки, этим она отличается от имени рядом с почтовым адресом.</summary>
    private static bool IsNotes(string s)
    {
        var at = s.IndexOf('@');
        if (at <= 0 || at != s.LastIndexOf('@') || s.AsSpan(at).IndexOfAny('.', ',') >= 0) return false;
        return s.AsSpan(0, at).Contains('/') || !s.Contains(',') && !s.AsSpan(at).Contains(' ');
    }

    /// <summary>Имя можно вставить во второй список, и оно останется одной записью.</summary>
    internal static bool Fits(string name)
    {
        try { return Parse(name) is [var one] && one == name; }
        catch (InvalidOperationException) { return false; }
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
    /// deleted — письмо среди удалённых: было ли оно в «Отправленных», уже не узнать.
    /// </summary>
    internal string Match(string mailbox, IEnumerable<MailBox> from, IReadOnlyCollection<MailBox> to, bool sent = false, bool deleted = false)
    {
        var senders = from.ToList();
        if (sent && senders.Count == 0) senders.Add(new MailBox(mailbox, "")); // у старых отправленных «От» бывает пустым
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
        // ящик отправил письмо от имени человека из второго списка (переслал его приглашение): получатели посторонние, но «От» — он
        if (senders.Count > 0 && Known(mailbox) is { First: true } box && !ReferenceEquals(Known(senders[0]), box) && IsAuthor(senders[0], mailbox)) return Back;
        // кто отправил, не понять, но письмо человеку из второго списка — показываем с пометкой, а не прячем: старые письма без почтового адреса
        // и удалённые, где ящика нет среди получателей (могло лежать в «Отправленных» от имени отдела)
        var unclear = senders.All(s => !IsSmtp(s.Address) && Known(s) is null) || deleted && !to.Any(r => Known(r) is { } p && ReferenceEquals(p, Known(mailbox)));
        return !sent && unclear && to.Any(r => InSecond(r) && Known(r) is not { First: true }) ? Unsure : "";
    }

    private Person? Known(string name) => _byName.GetValueOrDefault(name);

    /// <summary>
    /// По адресу; у внешних вместо имени бывает сам адрес. В письмах, перенесённых из Lotus Notes, почтового адреса часто нет:
    /// «CN=Ivan Ivanov/OU=HQ/O=Company», «Ivan Ivanov/HQ/Company@Company», «"Иванов" &lt;ivanov@x.ru&gt;» — ищем адрес внутри записи, затем имя из AD.
    /// Есть обычный адрес — имени не верим: бывают тёзки.
    /// </summary>
    private Person? Known(MailBox m)
    {
        if ((Known(m.Address) ?? Known(m.Name.Trim(' ', '\'', '"'))) is { } p) return p;
        if (IsSmtp(m.Address)) return null;
        foreach (Match x in Regex.Matches(m.Address + " " + m.Name, @"[^\s<>""'();,@]+@[^\s<>""'();,@]+"))
            if (Known(x.Value) is { } inside) return inside;
        return _byTitle.GetValueOrDefault(Title(m.Name)) ?? _byTitle.GetValueOrDefault(Title(m.Address));
    }

    /// <summary>Обычный почтовый адрес, а не запись Lotus или Exchange.</summary>
    internal static bool IsSmtp(string s) => IsWhole(s) && s.IndexOfAny(['/', '<', '"']) < 0 && !s.StartsWith("CN=", StringComparison.OrdinalIgnoreCase);

    /// <summary>Имя без иерархии Lotus: «CN=Ivan Ivanov/OU=HQ/O=Company@Company» → «ivan ivanov».</summary>
    internal static string Title(string s)
    {
        s = s.Trim(' ', '\'', '"');
        if (s.StartsWith("/o=", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) s = s[3..];
        s = s.Split('/', '@')[0];
        return string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    /// <summary>Имена человека из AD. Одно имя у двоих — не сверяем по нему вовсе.</summary>
    internal void Titles(Person p, IEnumerable<string> titles)
    {
        foreach (var t in titles.Select(Title).Where(t => t.Contains(' ')).Distinct())
            _byTitle[t] = _byTitle.TryGetValue(t, out var other) && !ReferenceEquals(other, p) ? null : p;
    }

    internal bool Same(MailBox a, MailBox b) => a.Address.Length > 0 && a.Address.Equals(b.Address, StringComparison.OrdinalIgnoreCase) || Known(a) is { } p && ReferenceEquals(p, Known(b));

    /// <summary>Куски сверяем с именем и адресом, в том числе записанным по-лотусовски; во внутреннем /o=… — служебные слова, общие для всех.</summary>
    private bool InSecond(MailBox m) => Known(m) is { Second: true }
        || _parts.Any(f => m.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || !m.Address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) && m.Address.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>Автор — из второго списка. Кусок, который подходит и самому ящику («@x.ru» — свой домен), не считается: иначе это вся почта от имени отделов.</summary>
    private bool IsAuthor(MailBox m, string mailbox) => Known(m) is { Second: true }
        || InSecond(m) && !_parts.Any(f => mailbox.Contains(f, StringComparison.OrdinalIgnoreCase));

    // ---------- что осталось за кадром — в итог поиска ----------

    private readonly ConcurrentDictionary<string, int> _strangers = new(StringComparer.OrdinalIgnoreCase), _oldNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Письмо не подошло: запоминаем посторонних, писавших людям из второго списка, и имена без почтового адреса — среди них могут быть нужные люди.</summary>
    internal void Skipped(IEnumerable<MailBox> from, IReadOnlyCollection<MailBox> to)
    {
        var senders = from.ToList();
        void Count(ConcurrentDictionary<string, int> d, string name) { if (name.Length > 0) d.AddOrUpdate(name, 1, (_, n) => n + 1); }
        if (senders.FirstOrDefault(s => IsSmtp(s.Address)) is { } who && Known(who) is not { First: true } && to.Any(InSecond)) Count(_strangers, who.Address);
        foreach (var name in senders.Concat(to).Where(m => !IsSmtp(m.Address) && !m.Address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) && Known(m) is null)
            .Select(m => m.Address.Length > 0 ? m.Address : m.Name).Distinct(StringComparer.OrdinalIgnoreCase)) Count(_oldNames, name);
    }

    /// <summary>Все такие имена, частые первыми.</summary>
    internal IEnumerable<MailSeenName> Names() => _oldNames.Select(x => new MailSeenName(x.Key, x.Value, false)).Concat(_strangers.Select(x => new MailSeenName(x.Key, x.Value, true)))
        .OrderBy(x => x.Stranger).ThenByDescending(x => x.Letters).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase);

    internal IEnumerable<string> Leftovers()
    {
        static string Top(ConcurrentDictionary<string, int> d) => string.Join("; ", d.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Take(8).Select(x => $"{x.Key} ({x.Value})")) + (d.Count > 8 ? $"; … всего {d.Count}, полный список — в отчёте HTML" : "");
        if (!_oldNames.IsEmpty) yield return "в непоказанных письмах есть люди, записанные без почтового адреса (так бывает после Lotus): " + Top(_oldNames) + ". Если среди них нужный человек — добавьте во второй список часть имени в таком виде";
        if (!_strangers.IsEmpty) yield return "не показаны письма людям из второго списка от посторонних: " + Top(_strangers) + ". Если это старый адрес ящика — добавьте его владельцу в AD (proxyAddresses)";
    }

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
    private const string OnlyGiven = "другие адреса тех же людей не учтены, сверялись только указанные, а старые письма, где вместо адреса записано имя, — только по частям имён из второго списка";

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
        string[] attrs = ["mail", "proxyAddresses", "legacyExchangeDN", "displayName", "cn", "givenName", "sn"];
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
                var (given, last) = (MailDirectory.Value(e, "givenName"), MailDirectory.Value(e, "sn"));
                Titles(person, [MailDirectory.Value(e, "displayName"), MailDirectory.Value(e, "cn"), given.Length > 0 && last.Length > 0 ? $"{given} {last}" : "", given.Length > 0 && last.Length > 0 ? $"{last} {given}" : ""]);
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
        .Select(p => p.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase) || p.StartsWith("x500:", StringComparison.OrdinalIgnoreCase) ? p[5..]
            : p.StartsWith("notes:", StringComparison.OrdinalIgnoreCase) ? p[6..] : "")
        .Prepend(legacy).Prepend(mail).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
