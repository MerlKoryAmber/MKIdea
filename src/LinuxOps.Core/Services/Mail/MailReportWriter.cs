using System.IO;
using System.Net;
using System.Text;

namespace LinuxOps.Services.Mail;

/// <summary>Отчёт о найденном: CSV (открывается в Excel) и HTML.</summary>
public static class MailReportWriter
{
    public static string Csv(MailReport r)
    {
        var sb = new StringBuilder();
        void Row(params string[] cells) => sb.AppendLine(string.Join(";", cells.Select(Cell)));
        Row("Ящик", "Где", "Папка", "Получено", "Отправитель", "Адрес отправителя", "Кому", "Тема", "Размер, байт", "Есть вложения", "Вложения", "Message-ID", "Действие", "Слово внутри файла", "Найдено", "Направление", "Отправил на самом деле");
        foreach (var h in r.Hits)
            Row(h.MailboxText, h.Store, h.Folder, h.ReceivedText, h.SenderName, h.SenderAddress, h.To, h.Subject, h.Size.ToString(), h.HasAttachments ? "да" : "", h.Attachments, h.MessageId, h.State, h.InFile ? "да" : "", h.Found, h.Direction, h.SentBy);
        return sb.ToString();
    }

    /// <summary>Тему и имена пишет отправитель: «=…» Excel выполнил бы как формулу, поэтому такие значения — с апострофом.</summary>
    internal static string Cell(string v)
    {
        v = v.Replace("\r", " ").Replace("\n", " ");
        if (v.TrimStart() is { Length: > 0 } t && t[0] is '=' or '+' or '-' or '@' || v.StartsWith('\t')) v = "'" + v;
        return v.IndexOfAny([';', '"']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string Html(MailReport r)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder("""
            <!doctype html><html lang="ru"><meta charset="utf-8"><title>Поиск писем</title>
            <style>body{font:14px Segoe UI,sans-serif;margin:24px;color:#1c2733}h1{font-size:20px}h2{font-size:16px;margin-top:28px}
            table{border-collapse:collapse;width:100%}th,td{border-bottom:1px solid #d5dce3;padding:5px 8px;text-align:left;vertical-align:top;overflow-wrap:anywhere}
            th{background:#eef2f5}.warn{color:#9a5b00}dt{color:#5a6b7b;float:left;width:130px}dd{margin:0 0 4px 130px}</style>
            <h1>Поиск писем Exchange</h1><dl>
            """);
        void Fact(string n, string v) => sb.Append($"<dt>{E(n)}</dt><dd>{E(v)}</dd>");
        Fact("Условия", r.Query.Describe());
        Fact("Где искали", r.Scope);
        Fact("Сервер", r.Server);
        Fact("Учётка поиска", r.Account);
        Fact("Время", $"{r.StartedAt:dd.MM.yyyy HH:mm:ss} – {r.FinishedAt:HH:mm:ss}");
        sb.Append($"</dl><p><b>{E(r.Summary)}</b></p>");
        foreach (var n in r.Notes) sb.Append($"<p class=warn>{E(n)}</p>");
        var pair = r.Query.With.Trim().Length > 0;
        if (r.Boxes.Where(b => !b.Complete).ToList() is { Count: > 0 } bad)
        {
            sb.Append("<h2 class=warn>Проверены не полностью</h2><table><tr><th>Ящик<th>Причина</tr>");
            foreach (var b in bad) sb.Append($"<tr><td>{E(b.Box.Display)}<td>{E(b.Error.Length > 0 ? b.Error : b.Notes)}</tr>");
            sb.Append("</table>");
        }
        sb.Append("<h2>По ящикам</h2><table><tr><th>Ящик<th>Писем<th>Объём</tr>");
        foreach (var b in r.Boxes.Where(b => b.Found > 0)) sb.Append($"<tr><td>{E(b.Box.Display)}<td>{b.Found}<td>{b.Bytes / 1048576.0:0.0} МБ</tr>");
        sb.Append($"</table><h2>Письма</h2><table><tr><th>Получено{(pair ? "<th>Направление" : "")}<th>Ящик<th>Папка<th>Отправитель<th>Получатель<th>Тема<th>Найдено<th>Размер<th>Вложения<th>Действие</tr>");
        foreach (var h in r.Hits)
            sb.Append($"<tr><td>{E(h.ReceivedText)}{(pair ? "<td>" + E(h.Direction) : "")}<td>{E(h.MailboxText)}<td>{E(h.Place)}<td>{E(h.SenderText)}<td>{E(h.To)}<td>{E(h.SubjectText)}<td>{E(h.Found)}<td>{E(h.SizeText)}<td>{E((h.Attachments.Length > 0 ? h.Attachments : h.AttachText) + (h.InFile && h.Attachments.Length > 0 ? " — слово внутри файла" : ""))}<td>{E(h.State)}</tr>");
        sb.Append("</table>");
        if (r.Names.Count > 0)
        {
            sb.Append("<h2>Имена из писем, не попавших в результат</h2><table><tr><th>Как записано в письме<th>Писем<th>Что это</tr>");
            foreach (var n in r.Names) sb.Append($"<tr><td>{E(n.Name)}<td>{n.Letters}<td>{Kind(n)}</tr>");
            sb.Append("</table>");
        }
        return sb.Append("</html>").ToString();
    }

    private static string Kind(MailSeenName n) => n.Stranger ? "посторонний, писал людям из второго списка" : "без почтового адреса";

    /// <summary>Имена из непоказанных писем: .txt — по одному в строке, можно вставить во второй список; иначе CSV. Возвращает, сколько имён не вошло в .txt: второй список их не примет.</summary>
    public static int SaveNames(MailReport r, string path)
    {
        var txt = Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(path, NamesText(r, txt), new UTF8Encoding(true));
        return txt ? r.Names.Count(n => !n.Stranger && !MailPair.Fits(n.Name)) : 0;
    }

    internal static string NamesText(MailReport r, bool txt)
    {
        var sb = new StringBuilder();
        if (txt) foreach (var n in r.Names.Where(n => !n.Stranger && MailPair.Fits(n.Name)).OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)) sb.AppendLine(n.Name);
        else
        {
            sb.AppendLine("Как записано в письме;Писем;Что это");
            foreach (var n in r.Names) sb.AppendLine($"{Cell(n.Name)};{n.Letters};{Cell(Kind(n))}");
        }
        return sb.ToString();
    }

    /// <summary>По расширению файла: .html — отчёт для чтения, иначе CSV с BOM, чтобы Excel понял кириллицу.</summary>
    public static void Save(MailReport r, string path)
    {
        var html = Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm";
        File.WriteAllText(path, html ? Html(r) : Csv(r), new UTF8Encoding(!html));
    }
}