using LinuxOps.Services.Mail;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Переписка между двумя списками (настольная 0.3.75): кто кому писал, свёртка копий, деление длинных списков.</summary>
public class MailPairTests
{
    private static MailBox[] Boxes(params string[] a) => a.Select(x => new MailBox(x, "")).ToArray();
    // b — в обоих списках
    private static MailPair Pair() => new(Boxes("a@x.ru", "b@x.ru"), ["B@x.ru", "c@ext.ru"]);
    /// <summary>Письмо лежит у отправителя, поэтому «получено ящиком» не срабатывает: проверяем только адреса.</summary>
    private static string Match(MailPair p, string from, params string[] to) => p.Match(from, Boxes(from), Boxes(to));

    [Theory]
    [InlineData("a@x.ru", "c@ext.ru", MailPair.There)]
    [InlineData("C@ext.ru", "z@x.ru;A@x.ru", MailPair.Back)]
    [InlineData("b@x.ru", "a@x.ru;c@ext.ru", MailPair.Both)]
    [InlineData("a@x.ru", "b@x.ru", MailPair.There)]
    [InlineData("b@x.ru", "b@x.ru", "")]
    [InlineData("a@x.ru", "a@x.ru", "")]
    [InlineData("a@x.ru", "xc@ext.ru", "")]
    [InlineData("za@x.ru", "c@ext.ru", "")]
    [InlineData("a@x.ru", "", "")]
    public void Direction(string from, string to, string expected) => Assert.Equal(expected, Match(Pair(), from, to.Split(';')));

    [Fact]
    public void SameSide_IsNotCorrespondence() => Assert.Equal("", Match(new MailPair(Boxes("a@x.ru", "a2@x.ru"), ["c@x.ru"]), "a@x.ru", "a2@x.ru"));

    [Fact]
    public void OtherAddresses_BelongToSamePerson()
    {
        var p = new MailPair(Boxes("a@x.ru", "a.old@x.ru"), ["c@x.ru"]);
        p.Alias(p.People[0], ["a.old@x.ru", "/o=x/cn=a"]);
        Assert.Equal(["a@x.ru"], p.Boxes.Select(b => b.Address));
        Assert.Equal(MailPair.There, Match(p, "/O=X/CN=A", "c@x.ru"));
        Assert.Equal("", Match(p, "a@x.ru", "a.old@x.ru"));
    }

    [Fact]
    public void Parts_MatchNameOrAddress_NotInternalPath()
    {
        var p = new MailPair(Boxes("a@x.ru", "b@x.ru"), ["recip", "Иванов", "@x.ru"]);
        MailBox a = new("a@x.ru", "Анна"), b = new("b@x.ru", "Борис"), c = new("c@ext.ru", "ИВАНОВ И."), z = new("z@ext.ru", "Зед");
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [a], [z, c]));
        Assert.Equal(MailPair.Back, p.Match("a@x.ru", [c], [z]));
        Assert.Equal("", p.Match("a@x.ru", [z], [a, c]));
        Assert.Equal("", p.Match("a@x.ru", [new("/o=X/cn=Recipients/cn=z", "Зед")], [a]));
        // «@x.ru» подходит и самому ящику: своё письмо постороннему или себе — не переписка
        Assert.Equal("", p.Match("a@x.ru", [a], [z]));
        Assert.Equal("", p.Match("a@x.ru", [a], [a]));
        Assert.Equal(MailPair.Both, p.Match("a@x.ru", [a], [b]));
        // отправлено помощником от имени ящика — это не входящее от помощника
        Assert.Equal("", p.Match("a@x.ru", [a, new("help@x.ru", "Помощник")], [z]));
        // «Отправленные»: отправитель — ящик, что бы ни стояло в «От»
        MailBox boss = new("boss@x.ru", "Шеф"), inner = new("/o=X/cn=Recipients/cn=a", "Анна");
        Assert.Equal("", p.Match("a@x.ru", [boss], [z], true));
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [inner], [c], true));
        Assert.Equal("", p.Match("a@x.ru", [inner], [a], true));
    }

    [Theory]
    [InlineData("a@x.ru; b@x.ru\r\nc@x.ru", "a@x.ru|b@x.ru|c@x.ru")]
    [InlineData("a@x.ru, b@x.ru c@x.ru", "a@x.ru|b@x.ru|c@x.ru")]
    [InlineData("Иванов Иван; Petrov, Petr\n*@corp.com", "Иванов Иван|Petrov, Petr|@corp.com")]
    [InlineData("Иванов Иван <i@x.ru>; \"Petrov, Petr\" <p@x.ru>, <s@x.ru>", "i@x.ru|p@x.ru|s@x.ru")]
    [InlineData("a@x.ru, Петров", "a@x.ru|Петров")]
    [InlineData("a@x.ru, Иванов <i@x.ru>, Петров", "a@x.ru|i@x.ru|Петров")]
    [InlineData("A@x.ru;a@x.ru", "A@x.ru")]
    [InlineData("Ivan Ivanov@Company\nIvanov, Ivan/HQ/My Company@Company", "Ivan Ivanov@Company|Ivanov, Ivan/HQ/My Company@Company")]
    [InlineData("a@x.ru it/help@x.ru", "a@x.ru|it/help@x.ru")]
    [InlineData("Ivan Ivanov/HQ/Company@Company\nCN=Petr Petrov/O=Company", "Ivan Ivanov/HQ/Company@Company|CN=Petr Petrov/O=Company")]
    public void Parse_SecondList(string text, string expected)
    {
        var list = MailPair.Parse(text);
        Assert.Equal(expected.Split('|'), list);
        Assert.Equal(list, MailPair.Parse(string.Join("; ", list))); // сохранённый запрос читается так же
    }

    [Theory]
    [InlineData(" ; ")]
    [InlineData("a")]
    [InlineData("@.")]
    [InlineData("iv*ov")]
    [InlineData("a@x.ru Петров")]
    public void Parse_RefusesUseless(string text) => Assert.Throws<InvalidOperationException>(() => MailPair.Parse(text));

    [Fact]
    public void Groups_CountOnlyOtherMembers_AndNamedInDirection()
    {
        var p = Pair();
        p.Group(["all@x.ru"], p.People.Single(x => x.Names.Contains("c@ext.ru")));
        p.Group(["self@x.ru"], p.People.Single(x => x.Names.Contains("a@x.ru")));
        Assert.Equal("1 → 2, через all@x.ru", Match(p, "a@x.ru", "all@x.ru"));
        Assert.Equal(MailPair.There, Match(p, "a@x.ru", "all@x.ru", "c@ext.ru"));
        Assert.Equal("", Match(p, "a@x.ru", "self@x.ru"));
    }

    [Fact]
    public void Merge_OneRowPerLetter_SenderCopyFirst_LettersWithoutIdStaySeparate()
    {
        MailHit H(string box, string id, string mid, string dir, int minute = 1) => new() { Sent = minute == 0 ? default : new DateTime(2026, 1, 1, 10, minute, 0), Mailbox = box, Id = id, MessageId = mid, Direction = dir, SenderAddress = "b@x.ru", Store = MailSearch.StoreMail, Subject = "s" };
        var hits = Pair().Merge([H("a@x.ru", "1", "<m>", MailPair.Back), H("b@x.ru", "2", "<m>", MailPair.Back), H("a@x.ru", "3", "", MailPair.Back), H("a@x.ru", "4", "", MailPair.Back)],
            [H("c@ext.ru", "5", "<m>", ""), H("c@ext.ru", "6", "<other>", ""), H("c@ext.ru", "7", "<m>", "", 2)], _ => "текст");
        Assert.Equal(3, hits.Count);
        // тот же Message-ID и тема, но другое время отправки или оно неизвестно — другое письмо
        Assert.Equal(3, Pair().Merge([H("a@x.ru", "1", "<m>", MailPair.Back), H("a@x.ru", "2", "<m>", MailPair.Back, 2), H("a@x.ru", "3", "<m>", MailPair.Back, 0)], [], _ => "текст").Count);
        // заголовки одинаковы, текст другой или не прочитан — отдельные строки, и ни одна не спрятана
        MailHit[] twins = [H("a@x.ru", "1", "<m>", MailPair.Back), H("a@x.ru", "2", "<m>", MailPair.Back), H("a@x.ru", "3", "<m>", MailPair.Back)];
        var rows = Pair().Merge(twins, [H("c@ext.ru", "4", "<m>", "")], h => h.Id switch { "1" or "2" => "один", "3" => "два", _ => null });
        Assert.Equal(["1+1", "3+0", "4+0"], rows.Select(r => $"{r.Id}+{r.Copies.Count}").Order());
        Assert.All(rows, r => Assert.Equal(MailPair.Back, r.Direction));
        Assert.Equal(4, MailPair.Doubtful(twins, [H("c@ext.ru", "4", "<m>", "")]).Count);
        var m = hits.Single(h => h.MessageId == "<m>");
        Assert.Equal("2", m.Id);
        Assert.Equal(["1", "5"], m.Copies.Select(c => c.Id));
        Assert.Equal("b@x.ru; a@x.ru; c@ext.ru", m.MailboxText);
    }

    [Fact]
    public void LongSenderList_IsSplit_NothingLost()
    {
        var all = Enumerable.Range(1, 300).Select(i => $"u{i}@x.ru").ToArray();
        var q = new MailQuery { Subject = "a;b", From = new(2026, 1, 1), Sender = string.Join(';', all) };
        var parts = MailSearch.SenderParts(q);
        Assert.True(parts.Count > 1);
        Assert.Equal(all, parts.SelectMany(p => p));
        foreach (var p in parts)
            Assert.InRange(MailSearch.Restriction(q with { Sender = string.Join(';', p) }, DateTime.UtcNow, DateTime.UtcNow)!.Descendants(EwsClient.T + "Constant").Count(), 1, 160);
        Assert.Single(MailSearch.SenderParts(new MailQuery { Subject = "a" }));
    }

    [Theory]
    [InlineData("CN=Ivan Ivanov/OU=HQ/O=Company@Company", "ivan ivanov")]
    [InlineData("Ivan  Ivanov/HQ/Company", "ivan ivanov")]
    [InlineData("'Иванов Иван'", "иванов иван")]
    [InlineData("/o=X/cn=Recipients/cn=ivanov", "")]
    public void Title_DropsNotesHierarchy(string text, string expected) => Assert.Equal(expected, MailPair.Title(text));

    [Fact]
    public void NotesLetters_AreRecognised()
    {
        var p = new MailPair(Boxes("a@x.ru"), ["c@x.ru", "Petrov"]);
        p.Titles(p.People[0], ["Anna Belova", "Белова Анна"]);
        p.Titles(p.People[1], ["Ivan Ivanov"]);
        MailBox anna = new("CN=Anna Belova/OU=HQ/O=Company", "Anna Belova/HQ/Company"), ivan = new("Ivan Ivanov/HQ/Company@Company", "Ivan Ivanov/HQ/Company"),
            quoted = new("\"Ivanov\" <c@x.ru>@Internet", ""), petrov = new("CN=Petr Petrov/O=Company", ""), other = new("Zed Zed/HQ/Company", "Zed Zed");
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [anna], [ivan]));
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [anna], [quoted]));
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [anna], [petrov]));
        Assert.Equal(MailPair.Back, p.Match("a@x.ru", [ivan], [anna]));
        Assert.Equal(MailPair.Back, p.Match("a@x.ru", [petrov], []));
        Assert.Equal("", p.Match("a@x.ru", [anna], [anna, other]));
        // отправитель не распознан — показываем с пометкой; обычный посторонний адрес — нет
        Assert.Equal(MailPair.Unsure, p.Match("a@x.ru", [other], [ivan]));
        Assert.Equal(MailPair.Unsure, p.Match("a@x.ru", [], [ivan]));
        Assert.Equal(MailPair.There, p.Match("a@x.ru", [], [ivan], true));
        Assert.Equal("", p.Match("a@x.ru", [new("zed@x.ru", "Zed")], [ivan]));
        var self = new MailPair(Boxes("a@x.ru"), ["Belova"]);
        self.Titles(self.People[0], ["Anna Belova"]);
        Assert.Equal("", self.Match("a@x.ru", [anna], [anna])); // письмо самому себе
        // обычный адрес важнее имени: это тёзка
        Assert.Equal("", p.Match("a@x.ru", [new("ivan2@x.ru", "Ivan Ivanov")], [anna]));
        // двое с одним именем — по имени не узнаём никого
        p.Titles(p.People[0], ["Ivan Ivanov"]);
        Assert.Equal("", p.Match("a@x.ru", [ivan], [other]));
    }

    [Fact]
    public void Names_FromSkippedLetters_AreAllKept_AndSaved()
    {
        var p = new MailPair(Boxes("a@x.ru"), ["c@x.ru"]);
        for (var i = 0; i < 6000; i++) p.Skipped([new($"User{i} Test/HQ/Company", "")], []);
        p.Skipped([new("User7 Test/HQ/Company", "")], []);
        p.Skipped([new("=evil/HQ", "")], []);
        p.Skipped([new("Ivan Ivanov@Company", ""), new("Ivanov, Ivan@Company", ""), new("*", ""), new("Я", ""), new("a;b/HQ", "")], []);
        p.Skipped([new("zed@y.ru", "Зед")], Boxes("c@x.ru"));
        var r = new MailReport();
        r.Names.AddRange(p.Names());
        Assert.Equal(6007, r.Names.Count);
        Assert.Equal(new MailSeenName("User7 Test/HQ/Company", 2, false), r.Names[0]);
        Assert.Equal(new MailSeenName("zed@y.ru", 1, true), r.Names[^1]);
        Assert.Contains("всего 6006", string.Join("\n", p.Leftovers()));
        var csv = MailReportWriter.NamesText(r, false);
        Assert.Contains("User7 Test/HQ/Company;2;без почтового адреса", csv);
        Assert.Contains("'=evil/HQ;1", csv);
        Assert.Contains("zed@y.ru;1;", csv);
        var txt = MailReportWriter.NamesText(r, true);
        Assert.DoesNotContain("zed@y.ru", txt);
        Assert.Equal(6002, MailPair.Parse(txt).Count); // вставляется во второй список как есть
        Assert.Throws<InvalidOperationException>(() => MailPair.Parse("a@x.ru / b@x.ru"));
        Assert.Contains("User5999 Test/HQ/Company", MailReportWriter.Html(r));
    }

    [Fact]
    public void List_FiltersAndSorts()
    {
        MailHit a = new() { Id = "a", Subject = "Договор", SenderName = "Иванов", To = "Анна", Size = 10, Received = new(2015, 3, 1) },
            b = new() { Id = "b", Subject = "акт", SenderName = "Петров", To = "Борис", Size = 900, Received = new(2020, 3, 1) },
            c = new() { Id = "c", Subject = "Акт", SenderName = "Иванов", To = "Борис", Size = 50, Received = new(2018, 3, 1) };
        string Sorted(string key, bool desc) { var l = new List<MailHit> { a, b, c }; l.Sort((x, y) => MailList.Compare(x, y, key, desc)); return string.Concat(l.Select(h => h.Id)); }
        Assert.Equal("bca", Sorted("Received", true));
        Assert.Equal("acb", Sorted("Received", false));
        Assert.Equal("bca", Sorted("Size", true));
        Assert.Equal("bca", Sorted("Subject", false)); // «акт» и «Акт» равны — новое выше
        Assert.Equal("cab", Sorted("Sender", false));
        string Found(string text) => string.Concat(new[] { a, b, c }.Where(h => MailList.Matches(h, MailList.Words(text))).Select(h => h.Id));
        Assert.Equal("abc", Found("  "));
        Assert.Equal("c", Found("борис ИВАН"));
        Assert.Equal("a", Found("03.2015"));
        Assert.Equal("", Found("сидоров"));
    }

    [Fact]
    public void Query_AndReport_ShowPairMode()
    {
        var q = new MailQuery { With = "c@ext.ru; Иванов Иван", WithGroups = true };
        Assert.Null(q.Problem());
        Assert.Contains("со списком (2): c@ext.ru, Иванов Иван, включая группы рассылки", q.Describe());
        var r = new MailReport { Requested = 2, Query = q };
        r.Hits.Add(new MailHit { Mailbox = "a@x", To = "Цэ <c@ext.ru>", Direction = MailPair.There, Copies = [new MailHit { Mailbox = "b@x" }] });
        Assert.Contains("с копиями в других ящиках: 2", r.Summary);
        var html = MailReportWriter.Html(r);
        Assert.Contains("<th>Направление", html);
        Assert.Contains("a@x; b@x", html);
        Assert.Contains("Цэ &lt;c@ext.ru&gt;", html);
        Assert.Contains("1 → 2", MailReportWriter.Csv(r));
        var plain = MailReportWriter.Html(new MailReport { Query = new MailQuery { Subject = "x" } });
        Assert.Contains("<th>Получатель", plain);
        Assert.DoesNotContain("Направление", plain);
    }
}
