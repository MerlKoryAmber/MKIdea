using System.Net.Http;

namespace LinuxOps.Services.Projects;

/// <summary>
/// Репозиторий из списка доступных: «владелец/имя» (в GitLab — путь со всеми группами), закрытый ли, основной язык, основная ветка.
/// Source — github или gitlab; Server — адрес GitLab (у GitHub пусто).
/// </summary>
public sealed record RepoInfo(string FullName, bool Private, string Language, string DefaultBranch, DateTime? PushedAt,
    string Source = RepoSources.GitHub, string Server = "")
{
    public string Key => RepoSources.Key(Source, Server, FullName);
    public string SourceName => RepoSources.Name(Source, Server);
}

/// <summary>Откуда читаются проекты: GitHub или GitLab. Только чтение.</summary>
public interface IRepoSource
{
    /// <summary>«GitHub» или «GitLab» — для сообщений.</summary>
    string Name { get; }
    /// <summary>Кто вошёл и какие права у токена (для «Проверить доступ»).</summary>
    Task<string> WhoAmI(CancellationToken ct);
    /// <summary>Все репозитории, к которым есть доступ. Truncated — список обрезан, их больше.</summary>
    Task<(List<RepoInfo> Repos, bool Truncated)> ListRepos(CancellationToken ct);
    Task<RepoInfo> GetRepo(string fullName, CancellationToken ct);
    /// <summary>Последний коммит ветки: короткий хэш и дата.</summary>
    Task<(string Sha, DateTime? Date)> BranchHead(string fullName, string branch, CancellationToken ct);
    /// <summary>Пути всех файлов ветки. Truncated — дерево получено не всё (очень большой репозиторий).</summary>
    Task<(List<string> Files, bool Truncated)> Tree(string fullName, string branch, CancellationToken ct);
    /// <summary>Содержимое файла ветки как текст.</summary>
    Task<string> File(string fullName, string branch, string path, CancellationToken ct);
}

/// <summary>Понятный отказ GitHub / GitLab: текст можно показывать как есть.</summary>
public sealed class RepoException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public static class RepoSources
{
    public const string GitHub = "github";
    public const string GitLab = "gitlab";

    public const string NoneConfigured =
        "Задайте в ⚙ Настройках токен GitHub («Проекты (GitHub)») или адрес и токен GitLab («Проекты (GitLab)»). Хватит токена только на чтение.";

    public static bool IsGitLab(string source) => string.Equals(source, GitLab, StringComparison.OrdinalIgnoreCase);

    /// <summary>Отличает одноимённые проекты разных серверов. У GitHub — просто «владелец/имя», как было до GitLab.</summary>
    public static string Key(string source, string server, string repo) => IsGitLab(source) ? $"gitlab:{HostOf(server)}/{repo}" : repo;

    public static string Name(string source, string server) => IsGitLab(source) ? "GitLab " + HostOf(server) : "GitHub";

    /// <summary>Адрес без схемы: «git.example.ru», «git.example.ru:8443/gitlab».</summary>
    private static string HostOf(string server)
    {
        var i = server.IndexOf("://", StringComparison.Ordinal);
        return i < 0 ? server : server[(i + 3)..];
    }

    /// <summary>Источники, для которых в настройках есть всё нужное.</summary>
    public static List<IRepoSource> Configured()
    {
        var list = new List<IRepoSource>();
        if (GitHubClient.FromSettings() is { } gh) list.Add(gh);
        if (GitLabClient.FromSettings() is { } gl) list.Add(gl);
        return list;
    }

    /// <summary>Почему проект сейчас нельзя прочитать; null — можно.</summary>
    public static string? Missing(ProjectConfig p)
    {
        if (!IsGitLab(p.Source))
            return GitHubClient.ConfiguredToken().Length > 0 ? null : "Не задан токен GitHub: ⚙ Настройки → «Проекты (GitHub)».";
        if (GitLabClient.FromSettings() is not { } gl)
            return "Не заданы адрес и токен GitLab: ⚙ Настройки → «Проекты (GitLab)».";
        return string.Equals(gl.Server, p.Server, StringComparison.OrdinalIgnoreCase) ? null
            : $"Проект с сервера {p.Server}, а в ⚙ Настройках указан {gl.Server}.";
    }

    /// <summary>Причина отказа для показа: понятный текст источника или «не ответил» с объяснением.</summary>
    public static string Why(Exception ex, string name)
    {
        if (ex is RepoException or InvalidOperationException) return ex.Message;
        if (ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException })
            return $"{name}: сертификат сервера не прошёл проверку. Добавьте корневой сертификат организации в Windows"
                   + (name == "GitLab" ? " или отметьте «Не проверять сертификат» в ⚙ Настройках." : ".");
        if (ex is TaskCanceledException { InnerException: TimeoutException { InnerException: null } })
            return $"{name}: нет соединения с сервером — проверьте адрес, порт и прокси.";
        return $"{name} не ответил: {CveCheck.FailReason(ex)}";
    }

    /// <summary>Источник для проекта; не настроен — InvalidOperationException с объяснением.</summary>
    public static IRepoSource For(ProjectConfig p)
    {
        if (Missing(p) is { } why) throw new InvalidOperationException(why);
        return IsGitLab(p.Source) ? GitLabClient.FromSettings()! : GitHubClient.FromSettings()!;
    }
}
