using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

public static partial class MailSearch
{
    /// <summary>Отпечаток содержимого: весь текст и вложения (имя, размер). По нему отличаем копии одного письма от разных писем с одинаковыми заголовками. Непрочитанных в ответе нет.</summary>
    private static async Task<IReadOnlyDictionary<MailHit, string>> Contents(EwsClient ews, IReadOnlyList<MailHit> hits, Action<string>? progress, CancellationToken ct)
    {
        var result = new ConcurrentDictionary<MailHit, string>(ReferenceEqualityComparer.Instance);
        var done = 0;
        var chunks = hits.GroupBy(h => h.Mailbox, StringComparer.OrdinalIgnoreCase).SelectMany(g => g.Chunk(ItemsWithBody)).ToList();
        if (chunks.Count > 0) progress?.Invoke($"Сверяю копии писем: 0 из {hits.Count}");
        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (chunk, token) =>
            {
                try
                {
                    var r = await ews.Call(new XElement(M + "GetItem", new XElement(M + "ItemShape", new XElement(T + "BaseShape", "IdOnly"), new XElement(T + "BodyType", "Text"),
                            new XElement(T + "AdditionalProperties", Field("item:Body"), Field("item:Attachments"))),
                        new XElement(M + "ItemIds", chunk.Select(h => new XElement(T + "ItemId", new XAttribute("Id", h.Id))))), chunk[0].Mailbox, token);
                    var answers = r.Element(M + "ResponseMessages")?.Elements().ToList() ?? [];
                    for (var i = 0; i < chunk.Length && i < answers.Count; i++)
                        if (answers[i].Element(M + "Items")?.Elements().FirstOrDefault() is { } item) result[chunk[i]] = Content(item);
                }
                catch (Exception ex) when (ex is EwsException or HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested) { }
                progress?.Invoke($"Сверяю копии писем: {Interlocked.Add(ref done, chunk.Length)} из {hits.Count}");
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return result;
    }

    internal static string Content(XElement item)
    {
        // у отправленной и полученной копии переносы и пробелы расходятся
        var text = string.Join(' ', ((string?)item.Element(T + "Body") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var files = (item.Element(T + "Attachments")?.Elements() ?? []).Select(a => $"{(string?)a.Element(T + "Name")}|{(string?)a.Element(T + "Size")}").Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text + "\0" + string.Join("\0", files))));
    }
}
