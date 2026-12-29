using System.Text;
using LinuxOps.Services;
using LinuxOps.Services.Mail;
using MimeKit;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>PST из найденных писем (настольная): файл перечитывается другой библиотекой — XstReader.</summary>
public class MailPstFileTests
{
    // XstReader после Dispose в фоне снова открывает файл и роняет прогон, если его уже нет: не закрываем и не удаляем, остатки прошлых прогонов убираем здесь
    static MailPstFileTests()
    {
        foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "lo-pst-test-*"))
            try { Directory.Delete(d, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("lo-pst-test-").FullName;

    private static readonly DateTime When = new(2024, 2, 29, 20, 59, 30, DateTimeKind.Utc);
    private static MailHit Hit(string folder = "Входящие", string store = MailSearch.StoreMail) => new() { Mailbox = "a@corp.ru", Store = store, Folder = folder, Received = When.ToLocalTime(), Id = Guid.NewGuid().ToString() };

    private static byte[] Eml(Action<MimeMessage, BodyBuilder> fill)
    {
        var m = new MimeMessage { Date = new DateTimeOffset(When) };
        m.From.Add(new MailboxAddress("Иванов Пётр", "ivanov@corp.ru"));
        m.To.Add(new MailboxAddress("Анна", "anna@corp.ru"));
        var b = new BodyBuilder();
        fill(m, b);
        m.Body ??= b.ToMessageBody();
        using var s = new MemoryStream();
        m.WriteTo(s);
        return s.ToArray();
    }

    private async Task<List<(string Folder, XstReader.XstMessage Message)>> RoundTrip(params (MailHit Hit, byte[] Eml)[] mails)
    {
        var path = Path.Combine(_dir, "out.pst");
        var list = await MailPstFile.Save(mails.Select(m => m.Hit).ToList(), path, (h, _) => Task.FromResult(mails.First(m => m.Hit.Id == h.Id).Eml), null, default);
        Assert.All(list, r => Assert.Equal("", r.Error));
        Assert.Equal(["out.pst"], Directory.GetFiles(_dir).Select(Path.GetFileName));
        var found = new List<(string, XstReader.XstMessage)>();
        void Walk(XstReader.XstFolder f, string at)
        {
            foreach (var m in f.Messages) found.Add((at, m));
            foreach (var x in f.Folders) Walk(x, x.DisplayName == "Top of Personal Folders" ? "" : at + "/" + x.DisplayName);
        }
        Walk(new XstReader.XstFile(path).RootFolder, "");
        return found;
    }

    private static byte[] Bytes(XstReader.XstAttachment a) { using var s = new MemoryStream(); a.SaveToStream(s); return s.ToArray(); }

    [Fact]
    public async Task Letter_KeepsPeopleDatesTextAndFiles()
    {
        var file = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
        var name = "Очень длинное имя договора аренды № 17 от 29 февраля 2024 года (окончательная версия).docx";
        var (folder, m) = Assert.Single(await RoundTrip((Hit("Входящие/Договоры"), Eml((x, b) =>
        {
            x.Subject = "Тема с ёлкой — «кавычки» 😀";
            x.Cc.Add(new MailboxAddress("", "cc@corp.ru"));
            x.MessageId = "id1@corp.ru";
            b.TextBody = "Обычный текст";
            b.HtmlBody = "<html><head><meta charset=\"windows-1251\"></head><body>Жирный <img src=\"cid:pic1\"></body></html>";
            b.LinkedResources.Add("рисунок.png", new byte[] { 1, 2, 3 }).ContentId = "pic1";
            b.Attachments.Add(name, file);
        }))));
        Assert.Equal("/a@corp.ru/Входящие/Договоры", folder);
        Assert.Equal("Тема с ёлкой — «кавычки» 😀", m.Subject);
        Assert.Equal("Иванов Пётр", m.From);
        Assert.Equal("Анна", m.To);
        Assert.Equal("cc@corp.ru", m.Cc);
        Assert.Equal("<id1@corp.ru>", m.InternetMessageId);
        Assert.Equal(When, m.ReceivedTime!.Value.ToUniversalTime());
        var files = m.Attachments.ToList();
        Assert.Equal([name, "рисунок.png"], files.Select(a => a.LongFileName).Order());
        Assert.Equal(file, Bytes(files.First(a => a.LongFileName == name)));
    }

    [Theory]
    [InlineData("koi8-r", "8NLJ18XU", "8NLJ18XU")]
    [InlineData("windows-1251", "z/Do4uXy", "z/Do4uXy")]
    public void OldRussianEncodings_AreRead(string charset, string subject, string body)
    {
        var item = MailPstFile.ToItem(Encoding.ASCII.GetBytes($"From: x@y.ru\r\nSubject: =?{charset}?B?{subject}?=\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: base64\r\n\r\n{body}\r\n"), Hit());
        Assert.Equal(("Привет", "Привет"), (item.Subject, item.Body.Trim()));
    }

    [Fact]
    public void Html_IsMarkedUtf8_AndOnlyReferencedPicturesAreHidden()
    {
        var item = MailPstFile.ToItem(Eml((_, b) =>
        {
            b.HtmlBody = "<p>Привет <img src='cid:used'></p>";
            b.LinkedResources.Add("a.png", new byte[] { 1 }).ContentId = "used";
            b.LinkedResources.Add("b.png", new byte[] { 2 }).ContentId = "lost";
        }), Hit());
        Assert.Contains("Привет", item.BodyHtml);
        Assert.Equal([true, false], item.Attachments.OrderBy(a => a.FileName).Select(a => a.IsInline));
        Assert.Equal(65001, BitConverter.ToInt32(item.Properties.Single(p => p.PropId == 0x3FDE).Data));
    }

    [Fact]
    public async Task NothingIsLost_NestedLetterInviteAndExtraText()
    {
        var inner = MimeMessage.Load(new MemoryStream(Eml((m, b) => { m.Subject = "Внутри: важное"; b.TextBody = "тело"; })));
        var all = await RoundTrip((Hit(), Eml((m, _) => m.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "первый" }, new MessagePart { Message = inner }, new TextPart("calendar") { Text = "BEGIN:VCALENDAR" }, new TextPart("plain") { Text = "подвал" }
        })));
        var m = Assert.Single(all).Message;
        Assert.Equal(["Внутри_ важное.eml", "Приглашение.ics", "текст 3.txt"], m.Attachments.Select(a => a.LongFileName));
        Assert.Equal("Внутри: важное", MimeMessage.Load(new MemoryStream(Bytes(m.Attachments.First()))).Subject);
    }

    [Fact]
    public void Sender_WithoutName_ShowsAddress_AndSignedLetterKeepsOriginal()
    {
        var raw = Encoding.ASCII.GetBytes("From: x@y.ru\r\nTo: z@y.ru\r\nSubject: s\r\nMIME-Version: 1.0\r\nContent-Type: application/pkcs7-mime; name=smime.p7m\r\nContent-Transfer-Encoding: base64\r\n\r\nAQID\r\n");
        var item = MailPstFile.ToItem(raw, Hit());
        Assert.Equal("x@y.ru", item.SenderName);
        Assert.Equal(["smime.p7m", "Исходное письмо.eml"], item.Attachments.Select(a => a.FileName));
        Assert.Equal(raw, item.Attachments[1].Content);
        Assert.Equal(When, item.SubmitTimeUtc); // даты в письме нет — берём время получения
    }

    [Fact]
    public async Task OneBadLetter_DoesNotStopOthers_AndStopKeepsWritten()
    {
        var hits = Enumerable.Range(0, 40).Select(_ => Hit("Архив", MailSearch.StoreArchive)).ToList();
        var good = Eml((_, b) => b.TextBody = "ок");
        var path = Path.Combine(_dir, "p.pst");
        var list = await MailPstFile.Save(hits, path, (h, _) => h == hits[3] ? throw new InvalidOperationException("нет письма") : Task.FromResult(good), null, default);
        Assert.Equal("нет письма", Assert.Single(list, r => r.Error.Length > 0).Error);

        using var stop = new CancellationTokenSource();
        var n = 0;
        list = await MailPstFile.Save(hits, path, async (_, ct) => { if (Interlocked.Increment(ref n) > 10) { stop.Cancel(); await Task.Delay(-1, ct); } return good; }, null, stop.Token);
        var ok = list.Count(r => r.Error.Length == 0);
        Assert.InRange(ok, 1, 10);
        var count = 0;
        void Walk(XstReader.XstFolder f) { count += f.Messages.Count(); foreach (var x in f.Folders) Walk(x); }
        Walk(new XstReader.XstFile(path).RootFolder);
        Assert.Equal(ok, count);

        await Assert.ThrowsAnyAsync<IOException>(() => MailPstFile.Save(hits, Path.Combine(_dir, "нет", "x.pst"), (_, _) => Task.FromResult(good), null, default));
    }

    [Fact]
    public async Task BigExport_SplitsIntoReadablePstFiles_AndKeepsForeignFiles()
    {
        var hits = Enumerable.Range(0, 30).Select(_ => Hit()).ToList();
        var bytes = new byte[400_000];
        new Random(1).NextBytes(bytes);
        var eml = Eml((m, b) => { m.Subject = "Большое"; b.TextBody = "ок"; b.Attachments.Add("a.bin", bytes); });
        var path = Path.Combine(_dir, "big.pst");
        // остаток прошлой выгрузки (в нём письма) и чужой файл с именем второй части
        string[] foreign = [Path.Combine(_dir, "big.pst-002.part"), Path.Combine(_dir, "big-002.pst")];
        foreach (var f in foreign) File.WriteAllText(f, "чужое");

        var list = await MailPstFile.Save(hits, path, (_, _) => Task.FromResult(eml), null, default, 4_000_000);
        Assert.All(list, r => Assert.Equal("", r.Error));
        var files = list[0].File.Split(", ");
        Assert.True(files.Length > 2, list[0].File);
        Assert.Equal(["big.pst", "big-003.pst"], files.Take(2));
        Assert.All(foreign, f => Assert.Equal("чужое", File.ReadAllText(f)));
        Assert.Equal(files.Concat(foreign.Select(f => Path.GetFileName(f)!)).Order(), Directory.GetFileSystemEntries(_dir).Select(f => Path.GetFileName(f)!).Order());
        var count = 0;
        void Walk(XstReader.XstFolder f) { count += f.Messages.Count(m => m.Subject == "Большое" && Bytes(m.Attachments.Single()).AsSpan().SequenceEqual(bytes)); foreach (var x in f.Folders) Walk(x); }
        foreach (var f in files) Walk(new XstReader.XstFile(Path.Combine(_dir, f)).RootFolder);
        Assert.Equal(hits.Count, count);
    }

    [Fact]
    public async Task TargetBusy_FinishedFileIsKept()
    {
        var path = Path.Combine(_dir, "busy.pst");
        using var busy = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var ex = await Assert.ThrowsAsync<IOException>(() => MailPstFile.Save([Hit()], path, (_, _) => Task.FromResult(Eml((_, b) => b.TextBody = "ок")), null, default));
        var folder = Assert.Single(Directory.GetDirectories(_dir));
        Assert.Contains(folder, ex.Message);
        Assert.True(new FileInfo(Path.Combine(folder, "busy.pst")).Length > 0);
    }

    [Theory]
    [InlineData("/", MailSearch.StoreMail, "a@corp.ru")]
    [InlineData("Входящие/Счета", MailSearch.StoreMail, "a@corp.ru/Входящие/Счета")]
    [InlineData("Входящие", MailSearch.StoreArchive, "a@corp.ru/Архив/Входящие")]
    public void Folder_ByMailboxAndStore(string folder, string store, string expected) => Assert.Equal(expected, MailPstFile.FolderOf(Hit(folder, store)));
}
