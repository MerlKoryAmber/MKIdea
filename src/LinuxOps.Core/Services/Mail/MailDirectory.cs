using System.DirectoryServices.Protocols;
using System.Net;
using System.Text;

namespace LinuxOps.Services.Mail;

/// <summary>Список ящиков из Active Directory (только чтение): все, участники группы, подразделение, база.</summary>
public static class MailDirectory
{
    public const string All = "all", Group = "group", Ou = "ou", Database = "db", List = "list";

    /// <summary>Пользовательские, связанные, общие, комнаты и оборудование; служебные ящики Exchange не берём.</summary>
    private const string Boxes = "(objectCategory=person)(mail=*)(msExchMailboxGuid=*)(|(msExchRecipientTypeDetails=1)(msExchRecipientTypeDetails=2)(msExchRecipientTypeDetails=4)(msExchRecipientTypeDetails=16)(msExchRecipientTypeDetails=32))";

    /// <summary>LDAP-вызовы Windows не прерываются: молчащий контроллер держал бы поиск вечно — ждём отдельно, с отменой и пределом.</summary>
    public static Task<List<MailBox>> Find(MailServer server, string kind, string value, CancellationToken ct) =>
        Find(!server.Current && server.Directory.Length == 0 ? null : () => Connect(server), server.Current ? "" : server.Directory, kind, value, ct);

    /// <summary>connect — чем подключиться к AD (веб входит через LDAPS из своих настроек); null — контроллер не задан.</summary>
    public static async Task<List<MailBox>> Find(Func<LdapConnection>? connect, string dc, string kind, string value, CancellationToken ct)
    {
        if (kind == List) return Parse(value);
        var work = Task.Factory.StartNew(() => Load(connect, kind, value, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { return await work.WaitAsync(TimeSpan.FromMinutes(2), ct); }
        catch (TimeoutException) { throw new InvalidOperationException($"Контроллер домена {(dc.Length > 0 ? dc + " " : "")}не ответил за 2 минуты."); }
    }

    private static List<MailBox> Load(Func<LdapConnection>? connect, string kind, string value, CancellationToken ct)
    {
        value = value.Trim();
        if (kind != All && value.Length == 0) throw new InvalidOperationException(kind switch
        {
            Group => "Укажите группу AD.", Ou => "Укажите подразделение (OU).", _ => "Укажите базу Exchange."
        });
        if (connect is null) throw new InvalidOperationException("Укажите контроллер домена в «Подключение…» — список ящиков берётся из AD.");
        using var ldap = connect();
        var naming = Read(ldap, "", "(objectClass=*)", SearchScope.Base, ["defaultNamingContext", "configurationNamingContext"], ct).FirstOrDefault()
            ?? throw new InvalidOperationException("Контроллер домена не ответил на запрос.");
        var root = Value(naming, "defaultNamingContext");
        var (start, extra) = kind switch
        {
            Group => (root, $"(memberOf:1.2.840.113556.1.4.1941:={Escape(One(ldap, root, $"(&(objectCategory=group)(|(sAMAccountName={Escape(value)})(cn={Escape(value)})(mail={Escape(value)})(distinguishedName={Escape(value)})))", "Группа", value, ct))})"),
            Ou => (One(ldap, root, $"(&(|(objectCategory=organizationalUnit)(objectCategory=container))(|(ou={Escape(value)})(cn={Escape(value)})(distinguishedName={Escape(value)})))", "Подразделение", value, ct), ""),
            Database => (root, $"(homeMDB={Escape(One(ldap, Value(naming, "configurationNamingContext"), $"(&(objectClass=msExchPrivateMDB)(cn={Escape(value)}))", "База", value, ct))})"),
            _ => (root, "")
        };
        return Read(ldap, start, $"(&{Boxes}{extra})", SearchScope.Subtree, ["mail", "displayName"], ct)
            .Select(e => new MailBox(Value(e, "mail"), Value(e, "displayName"))).Where(b => b.Address.Length > 0)
            .DistinctBy(b => b.Address, StringComparer.OrdinalIgnoreCase).OrderBy(b => b.Address, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Адреса, введённые вручную: по одному в строке, через «;», «,» или пробел.</summary>
    public static List<MailBox> Parse(string text)
    {
        var list = text.Split([';', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.Trim('<', '>', '"')).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) throw new InvalidOperationException("Укажите адреса ящиков.");
        if (list.FirstOrDefault(s => s.IndexOf('@') <= 0 || s.EndsWith('@')) is { } bad) throw new InvalidOperationException($"Это не адрес ящика: {bad}");
        return list.Select(s => new MailBox(s, "")).ToList();
    }

    public static async Task<string> Probe(MailServer server, CancellationToken ct)
    {
        if (!server.Current && server.Directory.Length == 0) return "AD — контроллер не указан, доступен только поиск по списку адресов";
        try { return $"AD — OK, ящиков: {(await Find(server, All, "", ct)).Count}"; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return "AD — " + Why(ex); }
    }

    public static string Why(Exception ex) => ex is LdapException l
        ? l.ErrorCode switch { 49 => "учётка не принята", 81 => "контроллер домена недоступен", _ => l.Message } : ex.Message;

    internal static LdapConnection Connect(MailServer s)
    {
        // под текущей учёткой имя не задаём: контроллер своего домена Windows находит сама
        if (s.Current && MailServer.LocalLogon) throw new InvalidOperationException("вы вошли в Windows локальной учёткой, домен не определить. Ищите по списку адресов или укажите учётку и контроллер в «Подключение…».");
        // «точное имя сервера»: иначе Windows ищет такой домен через DNS, и вход при недоступном DNS длится около минуты
        var c = new LdapConnection(new LdapDirectoryIdentifier(s.Current ? null : s.Directory, 389, fullyQualifiedDnsHostName: !s.Current, connectionless: false), s.Current ? null : s.Credential(), AuthType.Negotiate) { Timeout = TimeSpan.FromSeconds(60) };
        c.SessionOptions.ProtocolVersion = 3;
        c.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        if (OperatingSystem.IsWindows())
        {
            c.SessionOptions.Signing = true;
            c.SessionOptions.Sealing = true;
        }
        c.Bind();
        return c;
    }

    private static string One(LdapConnection c, string root, string filter, string what, string value, CancellationToken ct)
    {
        var found = Read(c, root, filter, SearchScope.Subtree, ["distinguishedName"], ct);
        return found.Count switch
        {
            1 => found[0].DistinguishedName,
            0 => throw new InvalidOperationException($"{what}: «{value}» — такого имени в AD нет."),
            _ => throw new InvalidOperationException($"«{value}» — найдено несколько, укажите полное имя (DN):\n" + string.Join("\n", found.Take(5).Select(e => e.DistinguishedName)))
        };
    }

    internal static List<SearchResultEntry> Read(LdapConnection c, string root, string filter, SearchScope scope, string[] attrs, CancellationToken ct)
    {
        var list = new List<SearchResultEntry>();
        var page = new PageResultRequestControl(1000);
        var req = new SearchRequest(root, filter, scope, attrs);
        if (scope != SearchScope.Base) req.Controls.Add(page);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var resp = (SearchResponse)c.SendRequest(req);
            list.AddRange(resp.Entries.Cast<SearchResultEntry>());
            var cookie = resp.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
            if (cookie is not { Length: > 0 }) return list;
            page.Cookie = cookie;
        }
    }

    internal static string Value(SearchResultEntry e, string name) => e.Attributes[name] is { Count: > 0 } a ? a[0] as string ?? "" : "";

    /// <summary>RFC 4515: введённое значение не должно менять фильтр.</summary>
    internal static string Escape(string v)
    {
        var sb = new StringBuilder();
        foreach (var ch in v) sb.Append(ch is '\\' or '*' or '(' or ')' or '\0' ? $"\\{(int)ch:x2}" : ch.ToString());
        return sb.ToString();
    }
}