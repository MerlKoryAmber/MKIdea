using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text;
using LinuxOps.Services.Mail;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Вкладка Mail веба (0.7.48): права, подключение, просмотр и выдача вложений.</summary>
[Collection("projects")]
public class MailWebTests
{
    private const string Url = "https://mail.example.ru/EWS/Exchange.asmx";
    private readonly WebStore _store;
    private readonly AuditLog _audit;

    public MailWebTests()
    {
        Directory.CreateDirectory(WebPaths.DataDir);
        _store = new WebStore(new SecretBox());
        _audit = new AuditLog(_store);
    }

    private WebSession Session(string scope, params string[] perms)
    {
        var s = new WebSession(_store, new HostLocks(), _audit, new PromptChannel(), new UiDialogs(), new ProjectChecks(_store, _audit, NullLogger<ProjectChecks>.Instance));
        s.SetUser(UserInfo.Build("tester", "tester", UserKind.Local, new(), new() { new Role { Id = "r", Name = "r", Perms = perms.ToList() } },
            new() { new Assignment { Who = "tester", IsGroup = false, Local = true, RoleId = "r", Scope = scope, ObjectId = scope == Scope.All ? "" : "f1" } }), "127.0.0.1");
        s.Load();
        return s;
    }

    private WebSession Admin() => Session(Scope.All, Role.Builtins().First(r => r.Id == "admin").Perms.ToArray());

    [Theory]
    [InlineData(Perm.MailSearch)]
    [InlineData(Perm.MailRead)]
    [InlineData(Perm.MailDelete)]
    public void Permissions_AreGlobal_AdminOnly_AndGrantedByAdmin(string perm)
    {
        Assert.Contains(perm, Perm.AdminOnlyGrant);
        Assert.Equal(new[] { "admin" }, Role.Builtins().Where(r => r.Perms.Contains(perm)).Select(r => r.Id));
        Assert.True(Session(Scope.All, perm).Can(perm));
        Assert.False(Session(Scope.Folder, perm).Can(perm));
        var settings = Session(Scope.All, Perm.Settings);
        var role = new Role { Id = "m", Name = "m", Perms = [perm] };
        Assert.False(settings.MayGrant(role));
        // дописать право в роль, которая уже назначена себе, — тоже нельзя
        Assert.False(settings.MaySaveRole(role, new Role { Id = "m", Name = "m", Perms = [Perm.HostsView] }));
        Assert.False(settings.MaySaveRole(role, null));
        Assert.True(settings.MaySaveRole(role, role));
        Assert.True(Admin().MaySaveRole(role, null));
    }

    [Fact]
    public async Task EachAction_NeedsItsOwnRight()
    {
        var hit = new MailHit();
        var att = new MailAttachment(hit, "id", "a.txt", 1, false, "");
        var files = new MailFiles();
        var search = Session(Scope.All, Perm.MailSearch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.OpenMail(hit, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.PreviewMailFile(att, files, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.DownloadMailFile(att, files, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.DownloadMailZip([att], files, _ => { }, default));
        Assert.StartsWith("Нет права", (await Assert.ThrowsAsync<InvalidOperationException>(() => search.DeleteMail([hit], true, _ => { }, default))).Message);
        var reader = Session(Scope.All, Perm.MailSearch, Perm.MailRead);
        Assert.StartsWith("Нет права", (await Assert.ThrowsAsync<InvalidOperationException>(() => reader.DeleteMailFiles([att], true, false, _ => { }, default))).Message);
        var none = Session(Scope.All, Perm.HostsView);
        Assert.StartsWith("Нет права", (await Assert.ThrowsAsync<InvalidOperationException>(() => none.SearchMail(MailDirectory.List, "a@b.ru", "", new MailQuery { Subject = "x" }, _ => { }, default))).Message);
    }

    [Fact]
    public async Task Connection_IsAdminOnly_AndPasswordStaysWithItsServer()
    {
        var before = _store.LoadMail();
        try
        {
            _store.SaveMail(MailServer.Empty);
            var settings = Session(Scope.All, Perm.Settings, Perm.MailSearch, Perm.MailRead, Perm.MailDelete);
            Assert.Equal("Только администратор.", settings.SaveMail(Url, "D\\svc", "pw-test", false));
            Assert.Equal("Только администратор.", await settings.ProbeMail(Url, "D\\svc", "pw-test", false, "a@b.ru", default));
            var admin = Admin();
            Assert.Equal("Сохранено.", admin.SaveMail("mail.example.ru", "D\\svc", "pw-test", false));
            Assert.Equal((Url, "pw-test"), (_store.LoadMail().Url, _store.LoadMail().Password));
            Assert.DoesNotContain("pw-test", _store.GetSetting("mail.password"));
            Assert.Contains("введите пароль", admin.SaveMail("evil.example.ru", "D\\svc", "", false));
            Assert.Contains("введите пароль", await admin.ProbeMail("evil.example.ru", "D\\svc", "", false, "a@b.ru", default));
            Assert.Equal("Сохранено.", admin.SaveMail("mail.example.ru", "D\\svc", "", true));
            Assert.Equal("pw-test", _store.LoadMail().Password);
        }
        finally { _store.SaveMail(before); }
    }

    // ---------- просмотр ----------

    private static byte[] Zip(params (string Name, string Text)[] parts)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, text) in parts) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write(text); }
        return ms.ToArray();
    }

    [Fact]
    public void Preview_TypeIsTakenFromContent_NotFromName()
    {
        Assert.Equal("image/png", MailPreview.Build("договор.txt", [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0]).ContentType);
        Assert.Equal("text", MailPreview.Build("фото.html", Encoding.UTF8.GetBytes("<script>alert(1)</script>")).Kind);
        Assert.Equal("text", MailPreview.Build("a.svg", Encoding.UTF8.GetBytes("<svg onload='x'/>")).Kind);
        Assert.Equal("none", MailPreview.Build("a.png", Encoding.UTF8.GetBytes("<html>")).Kind);
        Assert.Equal("pdf", MailPreview.Build("a.bin", Encoding.ASCII.GetBytes("%PDF-1.7 ...")).Kind);
        Assert.Equal("none", MailPreview.Build("a.exe", [(byte)'M', (byte)'Z', 0]).Kind);
        Assert.Equal("Привет", MailPreview.Build("a.txt", [0xCF, 0xF0, 0xE8, 0xE2, 0xE5, 0xF2]).Text);
    }

    [Fact]
    public void Preview_Word_GivesParagraphs()
    {
        var doc = Zip(("word/document.xml", "<w:document xmlns:w='u'><w:body><w:p><w:r><w:t>Договор</w:t></w:r><w:r><w:t xml:space='preserve'> поставки</w:t></w:r></w:p><w:p><w:r><w:t>Итого</w:t></w:r></w:p></w:body></w:document>"));
        Assert.Equal("Договор поставки\nИтого\n", MailPreview.Build("x.docx", doc).Text);
    }

    [Fact]
    public void Preview_Excel_KeepsColumns()
    {
        var x = Zip(("xl/workbook.xml", "<workbook/>"), ("xl/sharedStrings.xml", "<sst><si><t>Имя</t></si><si><r><t>Су</t></r><r><t>мма</t></r></si></sst>"),
            ("xl/worksheets/sheet1.xml", "<worksheet><sheetData><row><c r='A1' t='s'><v>0</v></c><c r='C1' t='s'><v>1</v></c></row><row><c r='B2'><v>42</v></c></row></sheetData></worksheet>"));
        var text = MailPreview.Build("x.xlsx", x).Text;
        Assert.Contains("Имя\t\tСумма\n", text);
        Assert.Contains("\t42\n", text);
    }

    [Fact]
    public void Preview_HostileOffice_IsRefused_NotCrashed()
    {
        Assert.Equal("none", MailPreview.Build("x.docx", Zip(("word/document.xml", "<!DOCTYPE a [<!ENTITY b 'c'>]><a>&b;</a>"))).Kind);
        Assert.Equal("none", MailPreview.Build("x.docx", [(byte)'P', (byte)'K', 3, 4, 1, 2, 3]).Kind);
        // 64 МБ пробелов в одном узле сжимаются до десятков килобайт
        Assert.Equal("none", MailPreview.Build("x.docx", Zip(("word/document.xml", "<a>" + new string(' ', 64 << 20) + "</a>"))).Kind);
    }

    [Fact]
    public void Delete_KeepsRow_ForCopiesThatStayed()
    {
        static MailHit H(string box) => new() { Mailbox = box, Id = box, Subject = "s" };
        static Dictionary<MailHit, string> Done(params (MailHit Hit, string Error)[] r) { var d = new Dictionary<MailHit, string>(ReferenceEqualityComparer.Instance); foreach (var x in r) d[x.Hit] = x.Error; return d; }
        var (a, b, c) = (H("a@x.ru"), H("b@x.ru"), H("c@x.ru"));
        var row = a with { Direction = MailPair.There, To = "b", Copies = [b, c] };

        Assert.Null(LinuxOps.Web.Components.MailTab.AfterDelete(row, Done((row, ""), (b, ""), (c, ""))));

        // главную копию убрали, одна не удалилась, одну не трогали: строка остаётся и показывает то, что лежит в ящиках
        var next = LinuxOps.Web.Components.MailTab.AfterDelete(row, Done((row, ""), (b, "занято")))!;
        Assert.Equal(("b@x.ru; c@x.ru", MailPair.There, "b"), (next.MailboxText, next.Direction, next.To));
        Assert.Equal("не удалено: занято; убрано из ящиков: a@x.ru", next.State);

        Assert.Same(row, LinuxOps.Web.Components.MailTab.AfterDelete(row, Done((b, "занято"))));
        Assert.Equal("не удалено: занято", row.State);
    }

    [Fact]
    public async Task Pair_WhenDirectoryFails_GroupsStopSearch_AddressesDoNot()
    {
        MailBox[] one = [new("a@x.ru", "")];
        string[] two = ["b@x.ru"];
        System.DirectoryServices.Protocols.LdapConnection Down() => throw new InvalidOperationException("AD не настроен");
        Assert.Contains("поиск не начат", (await Assert.ThrowsAsync<InvalidOperationException>(() => MailPair.Resolve(Down, one, two, true, null, default))).Message);
        var pair = await MailPair.Resolve(Down, one, two, false, null, default);
        Assert.Contains("AD не настроен", pair.Note);
        Assert.Equal("a@x.ru", Assert.Single(pair.Boxes).Address);
    }

    [Fact]
    public async Task Search_WhenAccountIsRefused_SaysWhy()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.Run(ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; });
        await app.StartAsync();
        var server = new MailServer(app.Urls.First() + "/EWS/Exchange.asmx", "D\\svc", "bad", false, "");
        var boxes = MailDirectory.Parse(string.Join(";", Enumerable.Range(1, 12).Select(i => $"u{i}@b.ru")));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => MailSearch.Run(server, "", boxes, new MailQuery { Subject = "x" }, null, null, default));
        Assert.Contains("401", MailSearch.Why(ex));
    }

    // ---------- выдача файлов ----------

    [Fact]
    public async Task Files_AreForTheirOwner_DownloadOnce_PreviewUntilClosed()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.AddSingleton<MailFiles>();
        b.Services.AddAuthentication("t").AddCookie("t");
        b.Services.AddAuthorization();
        await using var app = b.Build();
        app.Use((ctx, next) =>
        {
            if (ctx.Request.Headers["X-User"].ToString() is { Length: > 0 } u) ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, u)], "t"));
            return next();
        });
        app.UseAuthorization();
        MailFiles.Map(app);
        await app.StartAsync();
        var files = app.Services.GetRequiredService<MailFiles>();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.First()) };
        async Task<HttpResponseMessage> Get(string url, string user) { var r = new HttpRequestMessage(HttpMethod.Get, url); if (user.Length > 0) r.Headers.Add("X-User", user); return await http.SendAsync(r); }

        var url = files.Put("ivanov", [1, 2, 3], "", "отчёт.html");
        Assert.NotEqual(HttpStatusCode.OK, (await Get(url, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(url, "petrov")).StatusCode);
        var ok = await Get(url, "ivanov");
        Assert.Equal([1, 2, 3], await ok.Content.ReadAsByteArrayAsync());
        Assert.Equal("attachment", ok.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("application/octet-stream", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", ok.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(url, "ivanov")).StatusCode);

        var view = files.Put("ivanov", [1], "image/png", null);
        Assert.Equal(HttpStatusCode.OK, (await Get(view, "ivanov")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get(view, "ivanov")).StatusCode);
        files.Drop(view);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(view, "ivanov")).StatusCode);
    }
}