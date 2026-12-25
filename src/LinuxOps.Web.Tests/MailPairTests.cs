using LinuxOps.Services.Mail;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Переписка между двумя списками (настольная 0.3.75): кто кому писал, свёртка копий, деление длинных списков.</summary>
public class MailPairTests
{
    private static MailBox[] Boxes(params string[] a) => a.Select(x => new MailBox(x, "")).ToArray();
    // b — в обоих списках
    private static MailPair Pair() => new(Boxes("a@x.ru", "b@x.ru"), Boxes("B@x.ru", "c@ext.ru"));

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
    public void Direction(string from, string to, string expected) => Assert.Equal(expected, Pair().Match([from], to.Split(';')));

    [Fact]
    public void SameSide_IsNotCorrespondence() => Assert.Equal("", new MailPair(Boxes("a@x", "a2@x"), Boxes("c@x")).Match(["a@x"], ["a2@x"]));

    [Fact]
    public void OtherAddresses_BelongToSamePerson()
    {
        var p = new MailPair(Boxes("a@x.ru", "a.old@x.ru"), Boxes("c@x.ru"));
        p.Alias(p.People[0], ["a.old@x.ru", "/o=x/cn=a"]);
        Assert.Equal(["a@x.ru", "c@x.ru"], p.Boxes.Select(b => b.Address));
        Assert.Equal(MailPair.There, p.Match(["/O=X/CN=A"], ["c@x.ru"]));
        Assert.Equal("", p.Match(["a@x.ru"], ["a.old@x.ru"]));
    }

    [Fact]
    public void Groups_CountOnlyOtherMembers_AndNamedInDirection()
    {
        var p = Pair();
        p.Group(["all@x.ru"], p.People.Single(x => x.Names.Contains("c@ext.ru")));
        p.Group(["self@x.ru"], p.People.Single(x => x.Names.Contains("a@x.ru")));
        Assert.Equal("1 → 2, через all@x.ru", p.Match(["a@x.ru"], ["all@x.ru"]));
        Assert.Equal(MailPair.There, p.Match(["a@x.ru"], ["all@x.ru", "c@ext.ru"]));
        Assert.Equal("", p.Match(["a@x.ru"], ["self@x.ru"]));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongSenderList_IsSplit_NothingLost(bool pairMode)
    {
        var all = Enumerable.Range(1, 300).Select(i => $"u{i}@x.ru").ToArray();
        var q = new MailQuery { Subject = "a;b", From = new(2026, 1, 1), Sender = pairMode ? "" : string.Join(';', all) };
        var parts = MailSearch.SenderParts(q, pairMode ? new MailPair(Boxes(all), Boxes("c@x.ru")) : null);
        Assert.True(parts.Count > 1);
        Assert.Equal(pairMode ? [.. all, "c@x.ru"] : all, parts.SelectMany(p => p));
        foreach (var p in parts)
        {
            var r = pairMode ? MailSearch.Restriction(q, DateTime.UtcNow, DateTime.UtcNow, p) : MailSearch.Restriction(q with { Sender = string.Join(';', p) }, DateTime.UtcNow, DateTime.UtcNow);
            Assert.InRange(r!.Descendants(EwsClient.T + "Constant").Count(), 1, 160);
        }
        Assert.Single(MailSearch.SenderParts(new MailQuery { Subject = "a" }, null));
    }

    [Fact]
    public void Query_AndReport_ShowPairMode()
    {
        var q = new MailQuery { With = "c@ext.ru; d@ext.ru", WithGroups = true };
        Assert.Null(q.Problem());
        Assert.Contains("со списком (2): c@ext.ru, d@ext.ru, включая группы рассылки", q.Describe());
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
