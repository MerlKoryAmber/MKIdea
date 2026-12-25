using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>Ошибка Exchange: код EWS (ErrorNonExistentMailbox…) и понятный текст.</summary>
public sealed class EwsException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Exchange Web Services 2019 / SE: SOAP поверх HTTPS, без сторонних библиотек. Вход — учётка с ролью ApplicationImpersonation,
/// каждый запрос выполняется от имени ящика. Прокси не используется: сервер внутренний.
/// </summary>
public sealed class EwsClient : IDisposable
{
    internal static readonly XNamespace T = "http://schemas.microsoft.com/exchange/services/2006/types";
    internal static readonly XNamespace M = "http://schemas.microsoft.com/exchange/services/2006/messages";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly bool _current;

    public EwsClient(MailServer server)
    {
        _url = new Uri(server.Url);
        _current = server.Current;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false, // учётка не должна уйти на другой адрес
            Credentials = server.Credential(),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };
        if (server.IgnoreCert) handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Выполняет операцию от имени ящика и возвращает её ответ (ResponseMessages и т. п.). Занятый сервер — ждём и повторяем.</summary>
    internal async Task<XElement> Call(XElement operation, string mailbox, CancellationToken ct)
    {
        var header = new XElement(Soap + "Header",
            new XElement(T + "RequestServerVersion", new XAttribute("Version", "Exchange2016")),
            mailbox.Length == 0 ? null : new XElement(T + "ExchangeImpersonation",
                new XElement(T + "ConnectingSID", new XElement(T + "PrimarySmtpAddress", mailbox))));
        var body = new XDocument(new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "t", T), new XAttribute(XNamespace.Xmlns + "m", M), new XAttribute(XNamespace.Xmlns + "s", Soap),
            header, new XElement(Soap + "Body", operation))).ToString(SaveOptions.DisableFormatting);

        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };
            if (mailbox.Length > 0) req.Headers.TryAddWithoutValidation("X-AnchorMailbox", mailbox);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new EwsException("Unauthorized", _current ? "Exchange не принял вашу учётку Windows (401): нужен вход в Windows доменной учёткой" : "Exchange не принял учётку (401): проверьте имя, пароль и что учётка не заблокирована");
            if ((int)resp.StatusCode is >= 300 and < 400)
                throw new EwsException("Redirect", $"Exchange перенаправляет на {resp.Headers.Location} — укажите этот адрес, если он ваш");
            var root = await Read(resp, ct);
            if (root is null)
                throw new EwsException("Http" + (int)resp.StatusCode, $"Exchange ответил HTTP {(int)resp.StatusCode}, это не EWS — проверьте адрес");
            var error = Error(root);
            if (error is null)
                return root.Element(Soap + "Body")?.Elements().FirstOrDefault() ?? throw new EwsException("Empty", "Пустой ответ Exchange");
            if (error.Value.Code is "ErrorServerBusy" or "ErrorTimeoutExpired" or "ErrorMailboxStoreUnavailable" && attempt < 4)
            {
                await Task.Delay(Math.Clamp(error.Value.BackOffMs, 1000 << attempt, 120_000), ct);
                continue;
            }
            throw new EwsException(error.Value.Code, Explain(error.Value.Code, error.Value.Text));
        }
    }

    private static async Task<XElement?> Read(HttpResponseMessage resp, CancellationToken ct) => Parse(await resp.Content.ReadAsStringAsync(ct));

    /// <summary>
    /// Пути папок Exchange разделяет символом U+FFFE, а в темах писем встречаются управляющие символы — в XML 1.0 они недопустимы,
    /// и ответ не разобрался бы целиком. Заменяем до разбора; &amp;#x1; и подобные пропускает CheckCharacters = false.
    /// </summary>
    internal static XElement? Parse(string xml)
    {
        var sb = new StringBuilder(xml.Length);
        foreach (var ch in xml) sb.Append(ch is '\uFFFE' ? '/' : ch is '\uFFFF' || ch < ' ' && ch is not ('\t' or '\n' or '\r') ? ' ' : ch);
        try
        {
            using var reader = XmlReader.Create(new StringReader(sb.ToString()), new XmlReaderSettings { CheckCharacters = false, DtdProcessing = DtdProcessing.Prohibit });
            return XDocument.Load(reader).Root;
        }
        catch (XmlException) { return null; }
    }
    /// <summary>SOAP Fault или единственный неуспешный ответ. Операции с несколькими ответами разбирают ошибки сами.</summary>
    private static (string Code, string Text, int BackOffMs)? Error(XElement root)
    {
        var fault = root.Descendants(Soap + "Fault").FirstOrDefault();
        if (fault is not null)
        {
            var code = fault.Descendants().FirstOrDefault(e => e.Name.LocalName == "ResponseCode")?.Value ?? fault.Element("faultcode")?.Value.Split(':').Last() ?? "Fault";
            return (code, fault.Element("faultstring")?.Value ?? "", BackOff(fault));
        }
        var messages = root.Descendants(M + "ResponseMessages").Elements().ToList();
        return messages is [var one] && (string?)one.Attribute("ResponseClass") == "Error"
            ? (one.Element(M + "ResponseCode")?.Value ?? "Error", one.Element(M + "MessageText")?.Value ?? "", BackOff(one)) : null;
    }

    private static int BackOff(XElement e) =>
        int.TryParse(e.Descendants(T + "Value").FirstOrDefault(v => (string?)v.Attribute("Name") == "BackOffMilliseconds")?.Value, out var ms) ? ms : 0;

    internal static string Explain(string code, string text) => code switch
    {
        "ErrorNonExistentMailbox" => "ящика с таким адресом нет",
        "ErrorImpersonateUserDenied" or "ErrorImpersonationDenied" => "у учётки поиска нет роли ApplicationImpersonation на этот ящик",
        "ErrorAccessDenied" => "нет доступа",
        "ErrorMailboxStoreUnavailable" or "ErrorMailboxMoveInProgress" => "база ящика недоступна или ящик переносится",
        "ErrorServerBusy" => "сервер занят (ограничение нагрузки Exchange)",
        "ErrorItemNotFound" => "письма уже нет",
        "ErrorRestrictionTooLong" => "слишком много значений в условиях поиска — сократите списки слов, тем или адресов",
        "ErrorInvalidAttachmentId" or "ErrorAttachmentNotFound" => "вложения уже нет",
        _ => text.Length > 0 ? $"{text} ({code})" : code
    };
}