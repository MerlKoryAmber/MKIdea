using LinuxOps.Services.Mail;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Поиск писем Exchange (настольная 0.3.70): условия, разбор ответов, отчёт.</summary>
public class MailTests
{
    [Theory]
    [InlineData("mail.corp.local", "https://mail.corp.local/EWS/Exchange.asmx")]
    [InlineData("https://mail.corp.local:444/owa/", "https://mail.corp.local:444/EWS/Exchange.asmx")]
    public void Server_IsNormalized(string input, string expected)
    {
        Assert.Null(MailServer.Normalize(input, out var url));
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://mail.corp.local")]
    [InlineData("https://user:pw@mail.corp.local")]
    public void Server_BadAddress_IsRejected(string input) => Assert.NotNull(MailServer.Normalize(input, out _));

    [Fact]
    public void Server_ToString_HidesPassword() => Assert.DoesNotContain("s3cret", new MailServer("https://x/EWS/Exchange.asmx", "D\\u", "s3cret", false, "dc").ToString());

    [Fact]
    public void Query_WithoutConditions_IsRefused()
    {
        Assert.NotNull(new MailQuery().Problem());
        Assert.NotNull(new MailQuery { Sender = " ; " }.Problem());
        Assert.NotNull(new MailQuery { Folder = "Inbox", Archive = true }.Problem());
        Assert.NotNull(new MailQuery { From = new(2026, 2, 2), To = new(2026, 2, 1) }.Problem());
        Assert.Null(new MailQuery { From = new(2026, 2, 1), To = new(2026, 2, 1) }.Problem());
    }

    [Fact]
    public void Restriction_RecipientOnly_IsAbsent() => Assert.Null(MailSearch.Restriction(new MailQuery { Recipient = "a@b" }));

    [Fact]
    public void Restriction_Anywhere_IsOneOf_AndKeepsOtherConditions()
    {
        var q = new MailQuery { Anywhere = "договор", HasAttachments = true };
        Assert.Null(q.Problem());
        Assert.Contains("везде: договор", q.Describe());
        var and = MailSearch.Restriction(q)!.Elements().Single();
        Assert.Equal("And", and.Name.LocalName);
        var or = and.Elements().Single(e => e.Name.LocalName == "Or");
        Assert.Contains("item:Subject", or.ToString());
        Assert.Contains("item:Body", or.ToString());
        Assert.Contains("0x0E04", or.ToString());
    }

    [Theory]
    [InlineData(MailWords.Phrase, "a b;c", "a b|c")]
    [InlineData(MailWords.All, "a  b;c", "a+b|c")]
    [InlineData(MailWords.Any, "a b;c", "a|b|c")]
    public void SeveralWords(MailWords mode, string input, string expected) =>
        Assert.Equal(expected, string.Join("|", new MailQuery { Words = mode }.Terms(input).Select(s => string.Join("+", s))));

    [Theory]
    [InlineData("срочно согласовать бюджет", true)]
    [InlineData("согласовать срочно", false)]
    [InlineData("бюджет, жёлтый", true)]
    [InlineData("очно согласовать", false)]
    public void Phrase_KeepsWordOrder(string phrase, bool expected)
    {
        var q = new MailQuery { Text = phrase };
        Assert.True(q.ChecksPhrases);
        Assert.Equal(expected, q.Visible(q.Text, "", "Прошу СРОЧНО\r\nсогласовать бюджет желтый"));
    }

    [Fact]
    public void Restriction_JoinsConditions_AndEscapesValues()
    {
        var x = MailSearch.Restriction(new MailQuery { Subject = "a\"<b>; c", From = new(2026, 1, 10), Attachment = "*.docm", MessageId = "<id@x>" })!.ToString();
        Assert.Contains("And>", x);
        Assert.Contains("Or>", x);
        Assert.Contains("a&quot;&lt;b&gt;", x);
        Assert.Contains("item:HasAttachments", x);
        Assert.Contains("&lt;id@x&gt;", x);
    }

    [Theory]
    [InlineData("Договор_125.DOCM", "*.docm", true)]
    [InlineData("a.docm.pdf", "*.docm", false)]
    [InlineData("invoice.pdf", "VOICE", true)]
    [InlineData("a(1).pdf", "a(?).pdf", true)]
    public void AttachmentMask(string name, string mask, bool expected) => Assert.Equal(expected, MailQuery.NameMatches(name, mask));

    [Fact]
    public void Response_WithForbiddenCharacters_IsParsed()
    {
        Assert.Equal("/Входящие/Счета", EwsClient.Parse("<a>\uFFFEВходящие\uFFFEСчета</a>")!.Value);
        Assert.Equal(3, EwsClient.Parse("<a>т&#x1;я</a>")!.Value.Length);
        Assert.Null(EwsClient.Parse("<html><br></html>"));
    }

    [Fact]
    public void Addresses_AreSplit_AndChecked()
    {
        Assert.Equal(["a@x.ru", "b@x.ru"], MailDirectory.Parse("a@x.ru; <b@x.ru>\r\nA@X.ru").Select(b => b.Address));
        Assert.Throws<InvalidOperationException>(() => MailDirectory.Parse("a@x.ru, vasya"));
        Assert.Throws<InvalidOperationException>(() => MailDirectory.Parse(" ; "));
    }

    [Fact]
    public void Ldap_ValueCannotChangeFilter() => Assert.Equal("a\\2a\\29\\28cn=\\5c", MailDirectory.Escape("a*)(cn=\\"));

    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData(" +7 495", "' +7 495")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("две\r\nстроки", "две  строки")]
    public void Csv_IsSafeForExcel(string value, string expected) => Assert.Equal(expected, MailReportWriter.Cell(value));

    [Fact]
    public void Report_ShowsUncheckedBoxes_AndEscapesHtml()
    {
        var r = new MailReport { Requested = 2, Query = new MailQuery { Subject = "<script>" } };
        r.Hits.Add(new MailHit { Mailbox = "a@x", Subject = "<img src=x>", Store = MailSearch.StoreArchive, Folder = "Inbox" });
        r.Boxes.Add(new MailBoxResult(new MailBox("a@x", "А"), 1, 10, "", ""));
        r.Boxes.Add(new MailBoxResult(new MailBox("b@x", ""), 0, 0, "нет доступа", ""));
        Assert.Contains("не проверены: 1", r.Summary);
        Assert.Contains("b@x: нет доступа", r.ProblemsText);
        var html = MailReportWriter.Html(r);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("нет доступа", html);
    }

    // ---------- этапы 2–4: выгрузка, журнал доставки, PST, запросы ----------

    [Theory]
    [InlineData("..\\..\\a:b?", ".._.._a_b_")]
    [InlineData("тема\u0001\r\nx", "тема___x")]
    [InlineData("...", "_")]
    [InlineData("  ", "_")]
    [InlineData("отчёт. ", "отчёт")]
    [InlineData("abc\u202Egpj.exe", "abc_gpj.exe")]
    public void FileName_FromSubject_IsSafe(string subject, string expected) => Assert.Equal(expected, MailActions.SafeName(subject, 100));

    [Fact]
    public void FileName_KeepsDateSenderAndSubject_AndDoesNotRepeat()
    {
        var h = new MailHit { Received = new(2026, 12, 22, 9, 5, 0), SenderAddress = "a@x", Subject = new string('я', 300) };
        var name = MailActions.FileName(h);
        Assert.StartsWith("2026-12-22 0905 a@x - яя", name);
        Assert.True(name.Length < 140);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(System.IO.Path.Combine("d", "a.eml"), MailActions.UniquePath(used, "d", "a.eml"));
        Assert.Equal(System.IO.Path.Combine("d", "A (2).eml"), MailActions.UniquePath(used, "d", "A.eml"));
    }

    private static MailTrackEvent Ev(string id, string recipients, int minute = 0, string status = "") =>
        new(new DateTime(2026, 1, 1, 10, minute, 0), id, "", "s", "a@x", "t", "<1>", recipients.Split(','), status.Split(','));

    [Fact]
    public void Tracking_KeepsMostImportantOutcomePerRecipient()
    {
        var rows = MailTracking.Collapse([Ev("RECEIVE", "u@x,all@x,bad@x"), Ev("EXPAND", "all@x", 1), Ev("HAREDIRECT", "u@x", 1), Ev("DELIVER", "U@x", 2), Ev("RECEIVE", "u@x", 3),
            Ev("FAIL", "bad@x", 2, "[{LED=550 5.1.10 RecipientNotFound};{MSG=}]"), Ev("SENDEXTERNAL", "out@y", 2)]);
        string Of(string who) => rows.Single(r => r.Recipient.Equals(who, StringComparison.OrdinalIgnoreCase)).Result;
        Assert.Equal(MailTracking.Delivered, Of("u@x"));
        Assert.Equal(MailTracking.Expanded, Of("all@x"));
        Assert.Equal(MailTracking.External, Of("out@y"));
        Assert.Equal(MailTracking.Failed, Of("bad@x"));
        Assert.Equal("550 5.1.10 RecipientNotFound", rows.Single(r => r.Recipient == "bad@x").Detail);
        Assert.Single(MailTracking.Collapse([Ev("DELIVER", "u@x,b@x")], "B@x"));
    }

    [Fact]
    public void Tracking_NeedsExactAddress()
    {
        Assert.NotNull(new MailTrackQuery().Problem());
        Assert.NotNull(new MailTrackQuery { Sender = "ivanov" }.Problem());
        Assert.NotNull(new MailTrackQuery { Recipient = "a@x;b@x" }.Problem());
        Assert.Null(new MailTrackQuery { Subject = "счёт" }.Problem());
    }

    [Theory]
    [InlineData("C:\\mail", false)]
    [InlineData("\\\\server", false)]
    [InlineData("\\\\server\\share", true)]
    public void Pst_FolderMustBeNetwork(string folder, bool ok) => Assert.Equal(ok, new MailPstOptions { Folder = folder }.Problem() is null);

    [Fact]
    public void Pst_FilterEscapesQuotes_AndIncludesLastDay()
    {
        Assert.Equal("", new MailPstOptions().Filter());
        Assert.Equal("(Received -ge '2026-12-05T00:00:00') -and (Received -lt '2026-12-07T00:00:00') -and (Subject -like '*x'' -or ''1*')",
            new MailPstOptions { From = new(2026, 12, 5), To = new(2026, 12, 6), Subject = "x' -or '1" }.Filter());
    }

    [Fact]
    public void Shell_ErrorsAreExplained()
    {
        Assert.Contains("Проверьте пароль", ExchangeShell.ConnectError("Connecting to remote server x failed with the following error message : For more information, see the topic.", true));
        Assert.Contains("вход Basic", ExchangeShell.ConnectError("Kerberos …", false));
        Assert.Contains("нет роли Exchange «R»", ExchangeShell.CommandError("The term 'Get-X' is not recognized as a name of a cmdlet", "R"));
        var s = new MailServer("https://mail.x:444/EWS/Exchange.asmx", "u", "p", false, "");
        Assert.Equal("http://mail.x/PowerShell/", s.ShellUrl);
        Assert.Equal("https://mail.x:444/PowerShell/", (s with { ShellBasic = true }).ShellUrl);
    }

    [Fact]
    public void SavedQueries_SurviveJson_AndPresetsAreValid()
    {
        var q = new MailSavedQuery { Name = "n", Scope = "all", Days = 7, Query = new() { Anywhere = "a b", Words = MailWords.All, Archive = true, MinSizeKb = 5 } };
        var back = System.Text.Json.JsonSerializer.Deserialize<MailSavedQuery>(System.Text.Json.JsonSerializer.Serialize(q))!;
        Assert.Equal(q.Query, back.Query);
        Assert.Equal(7, back.Days);
        Assert.All(MailSavedQuery.Presets.Skip(1), p => Assert.Null(p.Query.Problem()));
    }

    [Fact]
    public void Hit_InternalSenderWithoutAddress_ShowsName() => Assert.Equal("Иванов", new MailHit { SenderName = "Иванов" }.SenderText);

    [Fact]
    public void Words_OutsideMessage_AreInsideFile()
    {
        var q = new MailQuery { Anywhere = "проект крыжовник", Words = MailWords.All };
        Assert.True(q.Visible(q.Anywhere, "Тема проекта", "нашёлся крыжовник"));
        Assert.False(q.Visible(q.Anywhere, "Тема проекта", "см. файл"));
        Assert.True(new MailQuery().Visible("", "", ""));
    }

    private static readonly MailMatch.Parts Letter = new("Экспресс-обзор", "Анна <anna@corp.ru>", ["Олег <oleg@corp.ru>"], ["moose-план.pdf"], "Жёлтая Jely, fish и заговор");

    [Theory]
    [InlineData("Moose;Jely Fish", MailWords.Phrase, "", "Moose — имя вложения; Jely Fish — текст")]
    [InlineData("обзор;договор", MailWords.Phrase, "договор", "обзор — тема; договор — в файле")]
    [InlineData("говор;anna", MailWords.Phrase, "", "anna — отправитель")] // в тексте — только с начала слова
    [InlineData("желтая обзор", MailWords.Any, "", "желтая — текст; обзор — тема")]
    [InlineData("бюджет;анна", MailWords.Phrase, "бюджет", "бюджет — в файле; анна — отправитель")]
    [InlineData("нигде", MailWords.Phrase, "", "нигде")]
    public void Found_NamesWordAndPlace(string anywhere, MailWords mode, string inFile, string expected) =>
        Assert.Equal(expected, MailMatch.Found(new() { Anywhere = anywhere, Words = mode }, Letter, inFile.Split('|', StringSplitOptions.RemoveEmptyEntries), false));

    [Fact]
    public void Found_OwnFields_AndUnknownWordInFile()
    {
        Assert.Equal("*.pdf — имя вложения; oleg — получатель", string.Join("; ", MailMatch.Found(new() { Attachment = "*.pdf;*.exe", Recipient = "ivan;oleg" }, Letter, [], false).Split("; ").Order()));
        Assert.Equal(MailMatch.FileUnknown, MailMatch.Found(new() { Anywhere = "лось;медуза" }, Letter, [], true));
        Assert.Equal(["лось"], MailMatch.Hidden(new() { Anywhere = "moose;лось", Text = "jely" }, Letter));
        Assert.False(new MailQuery { From = DateTime.Today }.ShowsFound);
    }

    [Theory]
    [InlineData("Прошу СРОЧНО\r\nсогласовать, срочное", "срочно согласовать|срочно", true, "Прошу [СРОЧНО\r\nсогласовать], [срочно]е")]
    [InlineData("заговор и договор", "говор", true, "заговор и договор")]
    [InlineData("заговор и договор", "говор", false, "за[говор] и до[говор]")]
    [InlineData("Ёлка (10:15)", "елка|10:15", true, "[Ёлка] ([10:15])")]
    [InlineData("a !!! b", "!!!", false, "a [!!!] b")]
    [InlineData("", "a", true, "")]
    public void Mark_HighlightsAndKeepsText(string text, string terms, bool fromStart, string expected)
    {
        var spans = MailMatch.Mark(text, terms.Split('|'), fromStart);
        Assert.Equal(expected, string.Concat(spans.Select(s => s.Mark ? $"[{s.Text}]" : s.Text)));
        Assert.Equal(text, string.Concat(spans.Select(s => s.Text)));
    }

    [Theory]
    [InlineData(1000, 400, 0)]  // густо, но по одному в секунду
    [InlineData(3000, 7, 0)]
    [InlineData(249, 1, 0)]     // все в одну секунду, но предела нет
    [InlineData(600, 1, 350)]   // все в одну секунду: отдано 250, остальное — с предупреждением
    public void SplitAt_FindsEverything_PastExchangeLimit(int mails, int perSecondSpread, int lost)
    {
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var all = Enumerable.Range(0, mails).Select(i => start.AddSeconds(perSecondSpread == 1 ? 0 : perSecondSpread == 400 ? i : i / 200 * 60 + i % perSecondSpread)).ToList();
        int got = 0, calls = 0, dense = 0;
        void Scan(DateTime? from, DateTime? to)
        {
            Assert.True(++calls < 500);
            var part = all.Where(d => (from is null || d >= from) && (to is null || d < to)).Take(MailSearch.IndexLimit).ToList(); // отдаёт старые, как живой Exchange
            if (part.Count < MailSearch.IndexLimit) { got += part.Count; return; }
            if (MailSearch.SplitAt(part, from, to) is not { } mid) { got += part.Count; dense++; return; }
            Scan(mid, to);
            Scan(from, mid);
        }
        Scan(null, null);
        Assert.Equal(mails - lost, got);
        Assert.Equal(lost > 0 ? 1 : 0, dense);
    }

    [Fact]
    public void Progress_ShowsTotalsAndWhatEachBoxDoes()
    {
        var p = new MailProgress(6);
        foreach (var b in new[] { "a@x", "b@x", "c@x" }) p.Start(b);
        p.Finish("a@x");
        p.Finish("a@x"); // дважды не считается
        p.Stage("c@x", "сверяю имена вложений, папка 3 из 41 «Входящие»");
        p.Read("c@x", 12480);
        p.Found(7000);
        Assert.Equal("Готово ящиков: 1 из 6 · просмотрено писем: 12 480 · найдено: 5 000 · 61:05\nb@x: список папок, жду ответа Exchange\nc@x: сверяю имена вложений, папка 3 из 41 «Входящие», просмотрено писем 12 480",
            p.Text(5000, new TimeSpan(1, 1, 5)));
    }

    [Fact]
    public void FilesQuery_WithPeriod() => Assert.Equal("attachment:(\"акт*\") AND received:>=2026-12-08T02:30:00Z AND received:<2026-12-09T00:00:00Z",
        MailQuery.FilesQuery("акт", new(2026, 12, 8, 2, 30, 0), new(2026, 12, 9)));

    [Fact]
    public void FilesQuery_CannotBecomeOperators() => Assert.Equal("attachment:(\"акт от 5 мая*\" OR \"a subject b*\")", MailQuery.FilesQuery("акт (от) 5-мая; \"a\" subject:b; ***"));

    private static List<MailAttachment> Files(string cls, params (string Name, bool Inline)[] files) => MailAttachments.Parse(new MailHit(), System.Xml.Linq.XElement.Parse(
        $"<t:Message xmlns:t='http://schemas.microsoft.com/exchange/services/2006/types'><t:ItemClass>{cls}</t:ItemClass><t:Attachments>"
        + string.Concat(files.Select((f, i) => $"<t:FileAttachment><t:AttachmentId Id='{i}'/><t:Name>{f.Name}</t:Name><t:Size>2048</t:Size><t:IsInline>{(f.Inline ? "true" : "false")}</t:IsInline></t:FileAttachment>")) + "</t:Attachments></t:Message>"));

    [Fact]
    public void Attachments_AreListed_WithInlineAndCleanNames()
    {
        var f = Files("IPM.Note", ("a.docx", false), ("logo.png", true), ("abc\u202Excod.exe", false));
        Assert.Equal(["a.docx", "logo.png", "abc_xcod.exe"], f.Select(x => x.Name));
        Assert.Equal("картинка в тексте", f[1].Note);
        Assert.All(f, x => Assert.Equal("", x.Locked));
    }

    [Theory]
    [InlineData("IPM.Note.SMIME.MultipartSigned", "a.docx")]
    [InlineData("IPM.Note", "smime.p7m")]
    [InlineData("IPM.Note", "message.rpmsg")]
    public void Attachments_OfProtectedMail_AreLocked(string cls, string name) => Assert.NotEqual("", Files(cls, (name, false))[0].Locked);

    [Fact]
    public void Server_CurrentUser_NeedsNoPassword_AndNeverUsesSavedOne()
    {
        var s = new MailServer("https://mail.x/EWS/Exchange.asmx", "D\\svc", "s3cret", false, "dc", ShellBasic: true, Current: true);
        Assert.True((s with { User = "", Password = "" }).Ready);
        Assert.False((s with { User = "", Password = "", Current = false }).Ready);
        Assert.Same(System.Net.CredentialCache.DefaultNetworkCredentials, s.Credential());
        Assert.Equal("http://mail.x/PowerShell/", s.ShellUrl);
        Assert.DoesNotContain("svc", s.ToString());
    }

    [Theory]
    [InlineData("а\r\n\r\n\r\n \u00A0\r\n\r\nб\r\n", "а\n\nб")]
    [InlineData("а\r\nб\r\n\r\nв", "а\nб\n\nв")]
    public void Body_ExtraEmptyLines_AreCollapsed(string body, string expected) => Assert.Equal(expected, MailSearch.Tidy(body));
}
