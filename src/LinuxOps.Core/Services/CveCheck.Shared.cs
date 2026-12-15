namespace LinuxOps.Services;

/// <summary>Доступ к загрузке с кэшем на сутки и к списку CISA KEV для других проверок ядра («Проекты»).</summary>
public static partial class CveCheck
{
    /// <summary>Сессия загрузок: общий кэш, ошибки и устаревшие ответы — как у сверки «Версий ПО».</summary>
    internal static Ctx NewSession(CancellationToken token) => new(token);

    /// <summary>Ответ из кэша (сутки) или из сети. Body = null — не получен (причина в Error).</summary>
    internal static async Task<(string? Body, string Error)> Fetch(Ctx s, string key, string url, string? postBody = null)
    {
        var f = await Get(key, url, s, postBody: postBody);
        return (f.Body, f.Error);
    }

    internal static Task<HashSet<string>> KevSet(Ctx s) => Kev(s);

    internal static string JsonString(string s) => JsonEsc(s);

    internal static string FailReason(Exception ex) => Reason(ex);
}
