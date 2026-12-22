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

    /// <summary>Причина отказа для показа: понятный текст источника или «не ответил» с объяснением.</summary>
    public static string Why(Exception ex, string name)
    {
        if (ex is RepoException or InvalidOperationException) return ex.Message;
        if (ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException })
            return $"{name}: сертификат сервера не прошёл проверку. Добавьте корневой сертификат организации в {(OperatingSystem.IsWindows() ? "Windows" : "доверенные на сервере LinuxOps Web")}"
                   + (name == "GitLab" ? " или отметьте «Не проверять сертификат» в ⚙ Настройках." : ".");
        if (ex is TaskCanceledException { InnerException: TimeoutException { InnerException: null } })
            return $"{name}: нет соединения с сервером — проверьте адрес, порт и прокси.";
        return $"{name} не ответил: {CveCheck.FailReason(ex)}";
    }

    /// <summary>Репозитории всех источников. Отказ одного не мешает другому: его причина — в Problems.</summary>
    public static async Task<(List<RepoInfo> Repos, List<string> Problems)> ListAll(IReadOnlyList<IRepoSource> sources, CancellationToken ct)
    {
        var repos = new List<RepoInfo>();
        var problems = new List<string>();
        var lists = await Task.WhenAll(sources.Select(async s =>
        {
            try { return (s.Name, List: await s.ListRepos(ct), Error: ""); }
            catch (Exception ex) when (ex is RepoException or HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
            { return (s.Name, List: (Repos: new List<RepoInfo>(), Truncated: false), Error: Why(ex, s.Name)); }
        }));
        foreach (var (name, list, error) in lists)
        {
            repos.AddRange(list.Repos);
            if (error.Length > 0) problems.Add(error);
            if (list.Truncated) problems.Add($"{name}: проектов слишком много, показаны {list.Repos.Count}.");
        }
        return (repos, problems);
    }

    /// <summary>«Проверить доступ»: кто вошёл и сколько репозиториев видно — или причина отказа.</summary>
    public static async Task<string> Probe(IRepoSource s)
    {
        try
        {
            var who = await s.WhoAmI(CancellationToken.None);
            var (repos, truncated) = await s.ListRepos(CancellationToken.None);
            return $"OK: {who}; доступно проектов: {(truncated ? "больше " : "")}{repos.Count}."
                   + (s is GitLabClient gl && gl.Server.StartsWith("http://", StringComparison.Ordinal) ? " Внимание: http — токен идёт по сети открытым текстом." : "");
        }
        catch (Exception ex) when (ex is RepoException or HttpRequestException or TaskCanceledException) { return Why(ex, s.Name); }
    }
}

/// <summary>Доступ к источникам: в настольной — из её настроек, в вебе — общий на сервис.</summary>
public sealed record RepoAccess(string GitHubToken, string GitLabUrl, string GitLabToken, bool GitLabIgnoreCert)
{
    // токены не попадают в журналы вместе с записью целиком
    public override string ToString() => $"GitHub: {(GitHubToken.Length > 0 ? "задан" : "нет")}, GitLab: {GitLabUrl}";

    private GitHubClient? Hub => GitHubToken.Length > 0 ? new GitHubClient(GitHubToken) : null;
    private GitLabClient? Lab => GitLabUrl.Length > 0 && GitLabToken.Length > 0 ? new GitLabClient(GitLabUrl, GitLabToken, GitLabIgnoreCert) : null;

    /// <summary>Источники, для которых задано всё нужное.</summary>
    public List<IRepoSource> Configured() => new IRepoSource?[] { Hub, Lab }.OfType<IRepoSource>().ToList();

    /// <summary>Почему проект сейчас нельзя прочитать; null — можно.</summary>
    public string? Missing(ProjectConfig p)
    {
        if (!RepoSources.IsGitLab(p.Source))
            return Hub is not null ? null : "Не задан токен GitHub: ⚙ Настройки → «Проекты (GitHub)».";
        if (Lab is null) return "Не заданы адрес и токен GitLab: ⚙ Настройки → «Проекты (GitLab)».";
        return string.Equals(GitLabUrl, p.Server, StringComparison.OrdinalIgnoreCase) ? null
            : $"Проект с сервера {p.Server}, а в ⚙ Настройках указан {GitLabUrl}.";
    }

    /// <summary>Источник для проекта; не настроен — InvalidOperationException с объяснением.</summary>
    public IRepoSource For(ProjectConfig p)
    {
        if (Missing(p) is { } why) throw new InvalidOperationException(why);
        return RepoSources.IsGitLab(p.Source) ? Lab! : Hub!;
    }

    /// <summary>Настольная: ⚙ Настройки (DPAPI), для GitHub — ещё переменная окружения.</summary>
    public static RepoAccess FromSettings()
    {
        var (url, token, ignoreCert) = DefaultsStore.GitLab;
        return new RepoAccess(GitHubClient.ConfiguredToken(), url, token, ignoreCert);
    }
}
