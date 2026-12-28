using System.Collections.Concurrent;
using System.Xml.Linq;
using LinuxOps.Services.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Переписка ящиков с адресами (0.3.76): весь поиск против имитации EWS. Есть письма как после переноса из Lotus Notes: вместо адресов — имена.</summary>
public class MailPairSearchTests
{
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M, S = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly MailBox Anna = new("anna@x.ru", "Анна Белова"), Boris = new("boris@x.ru", "Борис Котов"),
        Ivanov = new("ivanov@ext.ru", "Иванов Иван"), Petrov = new("petrov@corp.com", "Petrov, Petr"), Other = new("zed@mail.ru", "Зед");

    private sealed record Letter(string Id, string Mailbox, MailBox From, MailBox[] To, MailBox[] Cc, bool Sent = false, MailBox? By = null, string Folder = "");
    private static readonly MailBox AnnaInner = new("/o=X/ou=Y/cn=Recipients/cn=anna", "Анна Белова"), Sales = new("sales@x.ru", "Отдел продаж"), Boss = new("boss@w.ru", "Шефов"), Dept = new("dept@d.ru", "Снабжение");

    private static readonly Letter[] Mail =
    [
        new("in-name", "anna@x.ru", Ivanov, [Anna], []),
        new("in-hidden", "anna@x.ru", Ivanov, [Other], []),        // ящик получил скрытой копией
        new("out-cc", "anna@x.ru", Anna, [Other], [Petrov]),
        new("out-other", "anna@x.ru", Anna, [Other], []),
        new("in-other", "anna@x.ru", Other, [Anna, Ivanov], []),   // пишет посторонний, Иванов только в получателях
        new("self", "anna@x.ru", Anna, [Anna], []),
        new("sent-inner", "anna@x.ru", AnnaInner, [Petrov], [], true),   // Exchange не отдал SMTP отправителя
        new("sent-sales", "anna@x.ru", Sales, [Petrov], [], true),       // от имени отдела, Анны в письме нет
        new("sent-other", "anna@x.ru", Sales, [Other], [], true),
        new("old-in", "anna@x.ru", new("CN=Ivan Ivanov/OU=HQ/O=Company", "Ivan Ivanov/HQ/Company"), [new("Anna Belova/HQ/Company@Company", "Anna Belova/HQ/Company")], []),
        new("old-out", "anna@x.ru", new("CN=Anna Belova/OU=HQ/O=Company", "Anna Belova/HQ/Company"), [new("Ivan Ivanov/HQ/Company@Company", "Ivan Ivanov/HQ/Company")], []),
        new("b-in", "boris@x.ru", Petrov, [Boris], []),
        new("fw", "anna@x.ru", Other, [new("orlov@y.ru", "Орлов")], [], false, Anna),        // переслала приглашение: в «От» организатор
        new("fw-no", "anna@x.ru", Other, [new("orlov@y.ru", "Орлов")], [], false, Other),
        new("inner", "anna@x.ru", Anna, [new("orlov@y.ru", "Орлов")], [], false, AnnaInner),  // тот же человек, внутренний адрес
        new("sub-sales", "anna@x.ru", Sales, [new("kuzin@z.ru", "Кузин")], [], Folder: "SUB"),      // подпапка «Отправленных», от имени отдела
        new("arc-sales", "anna@x.ru", Sales, [new("kuzin@z.ru", "Кузин")], [], Folder: "ARC"),      // «Отправленные» в архиве
        new("near-sales", "anna@x.ru", new("robot@q.ru", "Робот"), [new("kuzin@z.ru", "Кузин")], [], Folder: "NEAR"),    // папка с похожим именем — не «Отправленные»
        new("boss-in", "anna@x.ru", Boss, [new("lidin@w.ru", "Лидин")], [], By: Anna),               // переслала приглашение шефа
        new("boss-sent", "anna@x.ru", Boss, [new("lidin@w.ru", "Лидин")], [], true, Anna),           // оно же в «Отправленных»
        new("del-sales", "anna@x.ru", Dept, [new("nosov@n.ru", "Носов")], [], Folder: "TRASH"),      // отправлено от имени отдела и удалено
        new("dump-sales", "anna@x.ru", Dept, [new("nosov@n.ru", "Носов")], [], Folder: "DUMP"),      // то же, в восстановимых
        new("dump-in", "anna@x.ru", Other, [Anna, new("nosov@n.ru", "Носов")], [], Folder: "DUMP"),   // входящее от постороннего
        new("in-sales", "anna@x.ru", Dept, [new("nosov@n.ru", "Носов")], [])                         // не удалено и не из «Отправленных»
    ];

    private static async Task<(MailReport Report, List<string> Asked)> Search(string second, params string[] boxes) => await Search(second, false, boxes);
    private static async Task<(MailReport Report, List<string> Asked)> Search(string second, bool archive, string[] boxes, bool recoverable = false)
    {
        var asked = new ConcurrentBag<string>();
        await using var app = WebApplication.CreateBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.Run(async ctx =>
        {
            var body = XDocument.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync());
            var box = body.Descendants(T + "PrimarySmtpAddress").Single().Value;
            asked.Add(box);
            var op = body.Root!.Element(S + "Body")!.Elements().Single();
            ctx.Response.ContentType = "text/xml; charset=utf-8";
            await ctx.Response.WriteAsync(new XElement(S + "Envelope", new XElement(S + "Body", Answer(op, box))).ToString().Replace("{FFFE}", "&#xFFFE;"));
        });
        await app.StartAsync();
        var server = new MailServer(app.Urls.First() + "/EWS/Exchange.asmx", "D\\svc", "p", false, "");
        var q = new MailQuery { With = string.Join("; ", MailPair.Parse(second)), Archive = archive, Recoverable = recoverable };
        var first = MailDirectory.Parse(string.Join(';', boxes));
        var pair = await MailPair.Resolve(server, first, MailPair.Parse(q.With), false, null, default);
        return (await MailSearch.Run(server, "", first, q, null, null, default, pair), asked.Distinct().Order().ToList());
    }

    private static XElement Answer(XElement op, string box)
    {
        XElement Reply(string name, params object[] content) => new(M + (name + "Response"), new XElement(M + "ResponseMessages", content));
        XElement Ok(string name, params object[] content) => new(M + (name + "ResponseMessage"), new XAttribute("ResponseClass", "Success"), new XElement(M + "ResponseCode", "NoError"), content);
        XElement Person(MailBox m) => new(T + "Mailbox", new XElement(T + "Name", m.Name), new XElement(T + "EmailAddress", m.Address));
        // путь папки: в списке папок Exchange пишет «\», а по одной папке — символ U+FFFE кодом &#xFFFE; (так на живом сервере)
        XElement Path(string p) => new(T + "ExtendedProperty", new XElement(T + "Value", p));
        XElement Dir(string id, string path) => new(T + "Folder", new XElement(T + "FolderId", new XAttribute("Id", id)), new XElement(T + "FolderClass", "IPF.Notes.Migrated"),
            new XElement(T + "DisplayName", path.Split('\\')[^1]), new XElement(T + "TotalCount", 3), Path(path));
        switch (op.Name.LocalName)
        {
            case "FindFolder":
                return Reply("FindFolder", Ok("FindFolder", new XElement(M + "RootFolder", new XAttribute("IncludesLastItemInRange", "true"), new XElement(T + "Folders",
                    (string?)op.Descendants(T + "DistinguishedFolderId").Single().Attribute("Id") switch
                    {
                        "archivemsgfolderroot" => new[] { Dir("ARC", @"\Отправленные") },
                        "recoverableitemsroot" => [Dir("DUMP", @"\Recoverable Items\Deletions")],
                        _ => [Dir("SENT", @"\Отправленные"), Dir("SUB", @"\Отправленные\2009"), Dir("NEAR", @"\Отправленные старые"), Dir("TRASH", @"\Удаленные")]
                    }))));
            case "GetFolder":
                var (known, name) = op.Descendants(T + "DistinguishedFolderId").Single().Attribute("Id")!.Value switch { "sentitems" => ("SENT", "Отправленные"), "deleteditems" => ("TRASH", "Удаленные"), var x => throw new InvalidOperationException(x) };
                return Reply("GetFolder", Ok("GetFolder", new XElement(M + "Folders", new XElement(T + "Folder", new XElement(T + "FolderId", new XAttribute("Id", known)), Path("{FFFE}" + name)))));
            case "FindItem":
                var checks = op.Descendants(T + "Contains").ToList();
                var ids = op.Element(M + "ParentFolderIds")!.Elements().Select(f => (string?)f.Attribute("Id")).ToList();
                // отбор по отправителю на сервере терял бы письма без адреса
                Assert.Empty(checks);
                bool Sender(MailBox f) => checks.Count == 0 || checks.Any(c => c.Descendants(T + "Constant").Single().Attribute("Value")!.Value is var v && ((string)c.Attribute("ContainmentMode")! == "FullString"
                    ? f.Address.Equals(v, StringComparison.OrdinalIgnoreCase)
                    : f.Address.Contains(v, StringComparison.OrdinalIgnoreCase) || f.Name.Contains(v, StringComparison.OrdinalIgnoreCase)));
                return Reply("FindItem", ids.Select(id => id switch { "SENT" or "SUB" or "ARC" or "NEAR" or "TRASH" or "DUMP" => id, "archivemsgfolderroot" or "recoverableitemsroot" => "нет писем", _ => "" }).Select(at => (object)Ok("FindItem", new XElement(M + "RootFolder", new XAttribute("IncludesLastItemInRange", "true"), new XElement(T + "Items",
                    Mail.Where(l => l.Mailbox == box && (l.Sent ? "SENT" : l.Folder) == at && Sender(l.From)).Select(l => new XElement(T + "Message", new XElement(T + "ItemId", new XAttribute("Id", l.Id)),
                        new XElement(T + "Subject", l.Id), new XElement(T + "DateTimeReceived", "2026-12-01T10:00:00Z"), new XElement(T + "From", Person(l.From)))))))).ToArray());
            case "GetItem":
                return Reply("GetItem", op.Descendants(T + "ItemId").Select(e => Mail.Single(l => l.Id == (string)e.Attribute("Id")!)).Select(l => (object)Ok("GetItem", new XElement(M + "Items",
                    new XElement(T + "Message", new XElement(T + "From", Person(l.From)), l.By is null ? null : new XElement(T + "Sender", Person(l.By)), new XElement(T + "ToRecipients", l.To.Select(Person)), new XElement(T + "CcRecipients", l.Cc.Select(Person)))))).ToArray());
            default: throw new InvalidOperationException(op.Name.LocalName);
        }
    }

    private static string Text(MailReport r) => string.Join(", ", r.Hits.Select(h => $"{h.Id} {h.Direction}").Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("ivanov@ext.ru;zzz", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("иванов", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("Иванов Иван", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("@corp", "out-cc 1 → 2, sent-inner 1 → 2, sent-sales 1 → 2")]
    [InlineData("Ivan Ivanov", "old-in 2 → 1, old-out ? → 2")] // без AD ящик в старой записи не узнать — пометка
    [InlineData("ivanov/hq", "old-in 2 → 1, old-out ? → 2")]
    [InlineData("@x.ru", "")] // своё, в том числе от имени отдела, — не входящее
    [InlineData("Petrov, Petr", "out-cc 1 → 2, sent-inner 1 → 2, sent-sales 1 → 2")]
    [InlineData("*@corp.com\r\nиванов", "in-hidden 2 → 1, in-name 2 → 1, out-cc 1 → 2, sent-inner 1 → 2, sent-sales 1 → 2")]
    [InlineData("vanov@ext.ru", "")] // полный адрес — не часть другого
    [InlineData("сидоров", "")]
    public async Task Search_FindsByAddressNameOrPart(string second, string expected)
    {
        var (report, _) = await Search(second, "anna@x.ru");
        Assert.Equal(expected, Text(report));
        // без контроллера домена — оговорка, но ящик проверен полностью
        Assert.StartsWith("контроллер домена не задан", report.ProblemsText);
        Assert.True(Assert.Single(report.Boxes).Complete);
    }

    [Fact]
    public async Task Search_TreatsSentSubfoldersAndArchiveAsSent()
    {
        var (report, _) = await Search("kuzin@z.ru", true, ["anna@x.ru"]);
        Assert.Equal("arc-sales 1 → 2, sub-sales 1 → 2", Text(report));
    }

    [Theory]
    [InlineData("boss@w.ru")]
    [InlineData("шефов")]
    public async Task Search_FindsLettersSentOnBehalfOfSecondList(string second)
    {
        var (report, _) = await Search(second, "anna@x.ru");
        Assert.Equal("boss-in 2 → 1, boss-sent 2 → 1", Text(report));
        // получатель важнее автора: это письмо ему
        (report, _) = await Search(second + "; lidin@w.ru", "anna@x.ru");
        Assert.Equal("boss-in 1 → 2, boss-sent 1 → 2", Text(report));
    }

    [Fact]
    public async Task Search_MarksDeletedLettersWithUnclearSender()
    {
        var (report, _) = await Search("nosov@n.ru", false, ["anna@x.ru"], true);
        Assert.Equal("del-sales ? → 2, dump-sales ? → 2", Text(report));
        (report, _) = await Search("nosov@n.ru", "anna@x.ru");
        Assert.Equal("del-sales ? → 2", Text(report));
    }

    [Fact]
    public async Task Search_ShowsActualSender()
    {
        var (report, _) = await Search("orlov", "anna@x.ru");
        Assert.Equal("fw 1 → 2, inner 1 → 2", Text(report));
        Assert.Equal("Анна Белова <anna@x.ru> от имени Зед <zed@mail.ru>", report.Hits.Single(h => h.Id == "fw").SenderText);
        Assert.Equal("", report.Hits.Single(h => h.Id == "inner").SentBy);
        Assert.Contains("Анна Белова <anna@x.ru>", MailReportWriter.Csv(report));
    }

    [Fact]
    public async Task Search_OpensOnlyFirstListMailboxes()
    {
        // boris@x.ru — тоже ящик на этом сервере, но он во втором списке: туда не ходим
        var (report, asked) = await Search("boris@x.ru; ivanov", "anna@x.ru");
        Assert.Equal(["anna@x.ru"], asked);
        Assert.Equal(1, report.Requested);
        Assert.Equal("anna@x.ru", Assert.Single(report.Boxes).Box.Address);

        (report, asked) = await Search("petrov", "anna@x.ru", "boris@x.ru");
        Assert.Equal(["anna@x.ru", "boris@x.ru"], asked);
        Assert.Equal("b-in 2 → 1, out-cc 1 → 2, sent-inner 1 → 2, sent-sales 1 → 2", Text(report));
    }
}
