using System.Globalization;
using System.Xml.Linq;

namespace LinuxOps.Services.Mail;

/// <summary>Условия поиска → условия Exchange.</summary>
public static partial class MailSearch
{
    private static readonly string[] SenderProps = ["0x5D02", "0x5D01", "0x0042", "0x0C1A", "0x0065", "0x0C1F"];

    /// <summary>Сравнений в одном запросе. Предел Exchange SE — 238–252, у длинных адресов меньше; берём с запасом.</summary>
    private const int MaxChecks = 160;
    private static readonly string[] AddressProps = ["0x5D02", "0x5D01", "0x0065", "0x0C1F"], InnerProps = ["0x0065", "0x0C1F"];
    /// <summary>Где искать адрес целиком: SMTP — во всех полях отправителя, внутренний /o=… — только в «сырых».</summary>
    private static string[] PropsOf(string address) => address.Contains('@') ? AddressProps : InnerProps;

    /// <summary>Отправители частями, чтобы каждый запрос уместился в предел. Одна пустая часть — отбора по отправителю нет.</summary>
    internal static List<IReadOnlyList<string>> SenderParts(MailQuery q, MailPair? pair)
    {
        // остальные условия и две границы дат при делении периода
        var room = MaxChecks - 2 - (Restriction(q with { Sender = "" })?.Descendants(T + "Constant").Count() ?? 0);
        var parts = new List<IReadOnlyList<string>>();
        var now = new List<string>();
        var used = 0;
        foreach (var s in pair is null ? MailQuery.Split(q.Sender) : pair.Senders)
        {
            var cost = pair is null || !MailPair.IsWhole(s) ? SenderProps.Length : PropsOf(s).Length;
            if (now.Count > 0 && used + cost > room) { parts.Add(now); (now, used) = ([], 0); }
            now.Add(s);
            used += cost;
        }
        parts.Add(now);
        return parts;
    }

    /// <summary>null — серверных условий нет (только получатель): сверяем все письма сами. senders — для переписки: адреса целиком и части имён или адресов.</summary>
    internal static XElement? Restriction(MailQuery q, DateTime? partFrom = null, DateTime? partTo = null, IReadOnlyList<string>? senders = null)
    {
        var all = new List<XElement>();
        XElement Cmp(string op, string field, string value) => new(T + op, Field(field), new XElement(T + "FieldURIOrConstant", new XElement(T + "Constant", new XAttribute("Value", value))));
        XElement Has(XElement field, string v) => new(T + "Contains", new XAttribute("ContainmentMode", "Substring"), new XAttribute("ContainmentComparison", "IgnoreCase"),
            field, new XElement(T + "Constant", new XAttribute("Value", v)));
        XElement Any(IEnumerable<XElement> parts) => parts.ToList() is var l && l.Count == 1 ? l[0] : new XElement(T + "Or", l);
        XElement Every(IEnumerable<XElement> parts) => parts.ToList() is var l && l.Count == 1 ? l[0] : new XElement(T + "And", l);
        static string Utc(DateTime d) => MailQuery.Iso(DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime());

        if (q.From is { } f) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:DateTimeReceived", Utc(f.Date)));
        if (q.To is { } t) all.Add(Cmp("IsLessThan", "item:DateTimeReceived", Utc(t.Date.AddDays(1))));
        if (partFrom is { } pf) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:DateTimeReceived", MailQuery.Iso(pf)));
        if (partTo is { } pt) all.Add(Cmp("IsLessThan", "item:DateTimeReceived", MailQuery.Iso(pt)));
        if (q.MinSizeKb > 0) all.Add(Cmp("IsGreaterThanOrEqualTo", "item:Size", (q.MinSizeKb * 1024L).ToString(CultureInfo.InvariantCulture)));
        if (q.HasAttachments || MailQuery.Split(q.Attachment).Length > 0) all.Add(Cmp("IsEqualTo", "item:HasAttachments", "true"));
        // везде: 0x0E04 / 0x0E03 — «Кому» и «Копия», как их видно в письме
        if (q.Terms(q.Anywhere) is { Length: > 0 } words)
            all.Add(Any(words.Select(set => Every(set.Select(s => Any(SenderProps.Concat(["0x0E04", "0x0E03"]).Select(p => Has(Prop(p), s)).Append(Has(Field("item:Subject"), s)).Append(Has(Field("item:Body"), s))))))));
        // отправитель: адрес и имя, «от имени» и фактический (0x5D02/0x5D01 — SMTP, 0x0042/0x0C1A — имена, 0x0065/0x0C1F — адрес внешних)
        if (senders is { Count: > 0 })
            all.Add(Any(senders.SelectMany(s => !MailPair.IsWhole(s) ? SenderProps.Select(p => Has(Prop(p), s)) : PropsOf(s).Select(p => new XElement(T + "Contains", new XAttribute("ContainmentMode", "FullString"), new XAttribute("ContainmentComparison", "IgnoreCase"),
                Prop(p), new XElement(T + "Constant", new XAttribute("Value", s)))))));
        if (MailQuery.Split(q.Sender) is { Length: > 0 } names)
            all.Add(Any(names.SelectMany(s => SenderProps.Select(p => Has(Prop(p), s)))));
        if (MailQuery.Split(q.Subject) is { Length: > 0 } subjects) all.Add(Any(subjects.Select(s => Has(Field("item:Subject"), s))));
        if (MailQuery.Split(q.MessageId) is { Length: > 0 } ids) all.Add(Any(ids.Select(s => Cmp("IsEqualTo", "message:InternetMessageId", "<" + s.Trim('<', '>') + ">"))));
        // текст — последним: остальные условия дешевле и сужают выборку
        if (q.Terms(q.Text) is { Length: > 0 } texts) all.Add(Any(texts.Select(set => Every(set.Select(s => Has(Field("item:Body"), s))))));
        return all.Count == 0 ? null : new XElement(M + "Restriction", all.Count == 1 ? all[0] : new XElement(T + "And", all));
    }
}
