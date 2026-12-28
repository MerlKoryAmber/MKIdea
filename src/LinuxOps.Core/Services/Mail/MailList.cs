namespace LinuxOps.Services.Mail;

/// <summary>Имя или адрес из писем, не попавших в результат переписки. Stranger — посторонний с обычным адресом, писавший людям из второго списка; иначе — запись без почтового адреса.</summary>
public sealed record MailSeenName(string Name, int Letters, bool Stranger);

/// <summary>Поиск и сортировка по уже найденным письмам: к Exchange не обращаемся.</summary>
public static class MailList
{
    public static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Все слова есть в столбцах списка, в любом порядке и в любых столбцах. Текст писем не читаем.</summary>
    public static bool Matches(MailHit h, IReadOnlyCollection<string> words)
    {
        if (words.Count == 0) return true;
        string[] cells = [h.SubjectText, h.SenderText, h.To, h.MailboxText, h.Place, h.ReceivedText, h.Attachments, h.AttachText, h.Found, h.Direction, h.State, h.MessageId];
        return words.All(w => cells.Any(c => c.Contains(w, StringComparison.CurrentCultureIgnoreCase)));
    }

    /// <summary>Порядок двух писем по столбцу; при равенстве — новые выше, чтобы строки не прыгали.</summary>
    public static int Compare(MailHit a, MailHit b, string key, bool desc)
    {
        static int Text(string x, string y) => string.Compare(x, y, StringComparison.CurrentCultureIgnoreCase);
        var n = key switch
        {
            "Size" => a.Size.CompareTo(b.Size),
            "Sender" => Text(a.SenderText, b.SenderText),
            "To" => Text(a.To, b.To),
            "Mailbox" => Text(a.MailboxText, b.MailboxText),
            "Subject" => Text(a.Subject, b.Subject),
            "Place" => Text(a.Place, b.Place),
            "Found" => Text(a.Found, b.Found),
            "Direction" => Text(a.Direction, b.Direction),
            "Attach" => Text(a.AttachText, b.AttachText),
            "State" => Text(a.State, b.State),
            _ => a.Received.CompareTo(b.Received)
        };
        if (n != 0) return desc ? -n : n;
        n = b.Received.CompareTo(a.Received);
        return n != 0 ? n : string.CompareOrdinal(a.Id, b.Id);
    }
}
