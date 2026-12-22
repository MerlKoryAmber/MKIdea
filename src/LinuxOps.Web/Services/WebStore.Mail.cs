using System.Text.Json;
using LinuxOps.Services.Mail;

namespace LinuxOps.Web.Services;

/// <summary>Mail: подключение к Exchange — общее, пароль зашифрован (SecretBox); сохранённые запросы — у каждого свои.</summary>
public sealed partial class WebStore
{
    private const string MailUrlKey = "mail.url", MailUserKey = "mail.user", MailPasswordKey = "mail.password", MailAnyCertKey = "mail.anycert", MailQueriesKey = "mail.queries:";

    public MailServer LoadMail() => new(GetSetting(MailUrlKey) ?? "", GetSetting(MailUserKey) ?? "", Unprotect(GetSetting(MailPasswordKey) ?? ""), GetSetting(MailAnyCertKey) == "1", "");

    public void SaveMail(MailServer s)
    {
        PutSetting(MailUrlKey, s.Url);
        PutSetting(MailUserKey, s.User);
        PutSetting(MailPasswordKey, s.Password.Length > 0 ? Protect(s.Password) : "");
        PutSetting(MailAnyCertKey, s.IgnoreCert ? "1" : "0");
    }

    public List<MailSavedQuery> LoadMailQueries(string who) =>
        GetSetting(MailQueriesKey + who.ToLowerInvariant()) is { Length: > 0 } j ? JsonSerializer.Deserialize<List<MailSavedQuery>>(j, Json) ?? new() : new();

    public void SaveMailQueries(string who, List<MailSavedQuery> list) => PutSetting(MailQueriesKey + who.ToLowerInvariant(), JsonSerializer.Serialize(list));
}