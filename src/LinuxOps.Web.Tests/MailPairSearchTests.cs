using System.Collections.Concurrent;
using System.Xml.Linq;
using LinuxOps.Services.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Переписка ящиков с адресами (0.3.76): весь поиск против имитации EWS. Имитация сама проверяет условие по отправителю, как это делает Exchange.</summary>
public class MailPairSearchTests
{
    private static readonly XNamespace T = EwsClient.T, M = EwsClient.M, S = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly MailBox Anna = new("anna@x.ru", "Анна Белова"), Boris = new("boris@x.ru", "Борис Котов"),
        Ivanov = new("ivanov@ext.ru", "Иванов Иван"), Petrov = new("petrov@corp.com", "Petrov, Petr"), Other = new("zed@mail.ru", "Зед");

    private sealed record Letter(string Id, string Mailbox, MailBox From, MailBox[] To, MailBox[] Cc, bool Sent = false);
    private static readonly MailBox AnnaInner = new("/o=X/ou=Y/cn=Recipients/cn=anna", "Анна Белова"), Sales = new("sales@x.ru", "Отдел продаж");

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
        new("b-in", "boris@x.ru", Petrov, [Boris], [])
    ];

    private static async Task<(MailReport Report, List<string> Asked)> Search(string second, params string[] boxes)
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
            await ctx.Response.WriteAsync(new XElement(S + "Envelope", new XElement(S + "Body", Answer(op, box))).ToString());
        });
        await app.StartAsync();
        var server = new MailServer(app.Urls.First() + "/EWS/Exchange.asmx", "D\\svc", "p", false, "");
        var q = new MailQuery { With = string.Join("; ", MailPair.Parse(second)) };
        var first = MailDirectory.Parse(string.Join(';', boxes));
        var pair = await MailPair.Resolve(server, first, MailPair.Parse(q.With), false, null, default);
        return (await MailSearch.Run(server, "", first, q, null, null, default, pair), asked.Distinct().Order().ToList());
    }

    private static XElement Answer(XElement op, string box)
    {
        XElement Reply(string name, params object[] content) => new(M + (name + "Response"), new XElement(M + "ResponseMessages", content));
        XElement Ok(string name, params object[] content) => new(M + (name + "ResponseMessage"), new XAttribute("ResponseClass", "Success"), new XElement(M + "ResponseCode", "NoError"), content);
        XElement Person(MailBox m) => new(T + "Mailbox", new XElement(T + "Name", m.Name), new XElement(T + "EmailAddress", m.Address));
        switch (op.Name.LocalName)
        {
            case "FindFolder":
                return Reply("FindFolder", Ok("FindFolder", new XElement(M + "RootFolder", new XAttribute("IncludesLastItemInRange", "true"), new XElement(T + "Folders",
                    new XElement(T + "Folder", new XElement(T + "FolderId", new XAttribute("Id", "SENT")), new XElement(T + "DisplayName", "Отправленные"), new XElement(T + "TotalCount", 3))))));
            case "GetFolder":
                Assert.Equal("sentitems", op.Descendants(T + "DistinguishedFolderId").Single().Attribute("Id")!.Value);
                return Reply("GetFolder", Ok("GetFolder", new XElement(M + "Folders", new XElement(T + "Folder", new XElement(T + "FolderId", new XAttribute("Id", "SENT"))))));
            case "FindItem":
                var checks = op.Descendants(T + "Contains").ToList();
                var folder = op.Element(M + "ParentFolderIds")!.Elements().Single();
                var sent = (string?)folder.Attribute("Id") == "SENT";
                if (!sent && checks.Count > 24)
                    return Reply("FindItem", new XElement(M + "FindItemResponseMessage", new XAttribute("ResponseClass", "Error"), new XElement(M + "ResponseCode", "ErrorRestrictionTooLong")));
                Assert.Equal(sent, checks.Count == 0);
                bool Sender(MailBox f) => sent || checks.Any(c => c.Descendants(T + "Constant").Single().Attribute("Value")!.Value is var v && ((string)c.Attribute("ContainmentMode")! == "FullString"
                    ? f.Address.Equals(v, StringComparison.OrdinalIgnoreCase)
                    : f.Address.Contains(v, StringComparison.OrdinalIgnoreCase) || f.Name.Contains(v, StringComparison.OrdinalIgnoreCase)));
                return Reply("FindItem", Ok("FindItem", new XElement(M + "RootFolder", new XAttribute("IncludesLastItemInRange", "true"), new XElement(T + "Items",
                    Mail.Where(l => l.Mailbox == box && l.Sent == sent && Sender(l.From)).Select(l => new XElement(T + "Message", new XElement(T + "ItemId", new XAttribute("Id", l.Id)),
                        new XElement(T + "Subject", l.Id), new XElement(T + "DateTimeReceived", "2026-12-01T10:00:00Z"), new XElement(T + "From", Person(l.From))))))));
            case "GetItem":
                return Reply("GetItem", op.Descendants(T + "ItemId").Select(e => Mail.Single(l => l.Id == (string)e.Attribute("Id")!)).Select(l => (object)Ok("GetItem", new XElement(M + "Items",
                    new XElement(T + "Message", new XElement(T + "From", Person(l.From)), new XElement(T + "ToRecipients", l.To.Select(Person)), new XElement(T + "CcRecipients", l.Cc.Select(Person)))))).ToArray());
            default: throw new InvalidOperationException(op.Name.LocalName);
        }
    }

    private static string Text(MailReport r) => string.Join(", ", r.Hits.Select(h => $"{h.Id} {h.Direction}").Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("ivanov@ext.ru", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("иванов", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("Иванов Иван", "in-hidden 2 → 1, in-name 2 → 1")]
    [InlineData("@corp", "out-cc 1 → 2, sent-inner 1 → 2, sent-sales 1 → 2")]
    [InlineData("a1;a2;a3;a4;a5;a6;иванов", "in-hidden 2 → 1, in-name 2 → 1")] // не взял длинное условие — спрашиваем частями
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
