using System.Net;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Подключение к Exchange: адрес EWS, учётка поиска и контроллер домена для списка ящиков. Current — вход под учёткой, от которой запущена
/// программа: имя, пароль и контроллер не используются, домен Windows находит сама.
/// </summary>
public sealed record MailServer(string Url, string User, string Password, bool IgnoreCert, string Directory, bool ShellBasic = false, bool Current = false)
{
    public static readonly MailServer Empty = new("", "", "", false, "");
    // пароль не попадает в журналы вместе с записью целиком
    public override string ToString() => $"{Account} @ {Url}";

    /// <summary>Под кем работаем — для окна и журналов.</summary>
    public string Account => Current ? $"{Environment.UserDomainName}\\{Environment.UserName}" : User;
    /// <summary>Вход в Windows локальной учёткой: Exchange и AD её не знают.</summary>
    public static bool LocalLogon => string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    /// <summary>Basic требует пароль, а под текущей учёткой его нет.</summary>
    internal bool Basic => ShellBasic && !Current;

    /// <summary>Exchange PowerShell: Kerberos шифрует сам и работает по http; Basic — только по https.</summary>
    internal string ShellUrl => $"{(Basic ? "https" : "http")}://{(Basic ? new Uri(Url).Authority : new Uri(Url).Host)}/PowerShell/";

    public bool Ready => Url.Length > 0 && (Current || User.Length > 0 && Password.Length > 0);

    /// <summary>«mail.corp.local» → «https://mail.corp.local/EWS/Exchange.asmx». Возвращает текст ошибки или null.</summary>
    public static string? Normalize(string input, out string url)
    {
        url = "";
        var s = input.Trim();
        if (s.Length == 0) return "Укажите сервер Exchange, например mail.corp.local";
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Host.Length == 0) return "Адрес Exchange не разобран — пример: mail.corp.local";
        // по http пароль и письма шли бы открыто
        if (u.Scheme != Uri.UriSchemeHttps) return "Адрес Exchange должен начинаться с https://";
        if (u.UserInfo.Length > 0) return "Уберите имя и пароль из адреса";
        url = $"https://{u.Authority}/EWS/Exchange.asmx";
        return null;
    }

    /// <summary>«ДОМЕН\имя» или «имя@домен».</summary>
    internal NetworkCredential Credential()
    {
        if (Current) return CredentialCache.DefaultNetworkCredentials;
        var i = User.IndexOf('\\');
        return i > 0 ? new NetworkCredential(User[(i + 1)..], Password, User[..i]) : new NetworkCredential(User, Password);
    }
}