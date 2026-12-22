using LinuxOps.Services;
using LinuxOps.Services.Projects;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>Projects: проекты GitHub и GitLab по общим токенам. Каждое действие — с проверкой права и записью в аудит.</summary>
public sealed partial class WebSession
{
    public List<StoredProject> LoadProjects() => Can(Perm.Projects) ? _store.LoadProjects() : new();

    /// <summary>Хосты, где этот пользователь может читать развёртывания: Linux с правом на опрос.</summary>
    public List<StoredHost> ProjectHosts => LinuxHosts.Where(h => CanOn(Perm.RunCheck, h)).ToList();

    /// <summary>Репозитории, доступные общим токенам. Отказ одного источника не мешает другому.</summary>
    public async Task<(List<RepoInfo> Repos, List<string> Problems)> FindRepos(CancellationToken ct)
    {
        if (!Allowed(Perm.Projects, "проекты: список репозиториев")) return (new(), new());
        var sources = _store.LoadRepoAccess().Configured();
        if (sources.Count == 0)
            return (new(), new() { "Не заданы токены GitHub и GitLab: ⚙ → «Проекты»" + (Can(Perm.Settings) ? "." : " (это делает администратор).") });
        return await RepoSources.ListAll(sources, ct);
    }

    /// <summary>Добавить и сразу поставить на проверку.</summary>
    public void AddProjects(IReadOnlyList<RepoInfo> repos)
    {
        if (repos.Count == 0 || !Allowed(Perm.Projects, "проекты: добавить")) return;
        var added = repos.Select(r => new ProjectConfig { Repo = r.FullName, Source = r.Source, Server = r.Server }).Where(_store.AddProject).ToList();
        if (added.Count == 0) return;
        _audit.Write(Who, "проекты: добавлены", string.Join(", ", added.Select(p => $"{p.Repo} ({p.SourceName})")));
        _projects.Enqueue(added, Who, ProjectHosts.Select(h => h.Id));
    }

    public void RemoveProject(ProjectConfig p)
    {
        if (!Allowed(Perm.Projects, "проекты: убрать")) return;
        _store.DeleteProject(p.Key);
        _audit.Write(Who, "проекты: убран", $"{p.Repo} ({p.SourceName})");
    }

    public void CheckProjects(IEnumerable<ProjectConfig> projects)
    {
        if (!Allowed(Perm.Projects, "проекты: проверить")) return;
        _projects.Enqueue(projects, Who, ProjectHosts.Select(h => h.Id));
    }

    public void CancelProjects()
    {
        if (Allowed(Perm.Projects, "проекты: остановить проверку")) _projects.Cancel(Who);
    }

    /// <summary>Сохранить развёртывания. Новые — только на хостах с правом на опрос; null — сохранено, иначе причина.</summary>
    public string? SetProjectDeploys(ProjectConfig p, List<ProjectDeploy> deploys)
    {
        if (!Allowed(Perm.Projects, "проекты: развёртывания")) return "Нет права на вкладку Projects.";
        if (_store.LoadProject(p.Key) is not { } now) return "Проект уже убрали.";
        var old = now.Config.Deploys.Select(d => d.Display).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in deploys.Where(d => !old.Contains(d.Display)))
        {
            if (DeployError(d) is { } err) return err;
            if (!ProjectHosts.Any(h => string.Equals(h.Config.Title, d.Host, StringComparison.OrdinalIgnoreCase)))
                return $"Нет права на опрос хоста {d.Host}.";
        }
        now.Config.Deploys = deploys;
        _store.UpdateProject(now.Config);
        _audit.Write(Who, "проекты: развёртывания", $"{p.Repo}: {(deploys.Count == 0 ? "нет" : string.Join("; ", deploys.Select(d => d.Display)))}");
        return null;
    }

    /// <summary>Проверка ввода развёртывания; null — годится.</summary>
    public static string? DeployError(ProjectDeploy d) =>
        d.Host.Length == 0 ? "Выберите хост."
        : d.Kind == "path" ? (d.Target.StartsWith('/') && d.Target.Length > 1 ? null : "Укажите полный путь папки, например /opt/app.")
        : d.Kind != "container" ? "Неизвестный вид развёртывания."
        : System.Text.RegularExpressions.Regex.IsMatch(d.Target, "^[A-Za-z0-9][A-Za-z0-9_.-]*$") ? null : "Укажите имя контейнера.";

    /// <summary>Контейнеры хоста (docker / podman) — для выбора. Вопросы о ключе хоста и sudo — в этом окне.</summary>
    public async Task<List<(string Name, string Image)>> ProjectContainers(StoredHost h)
    {
        if (!Allowed(Perm.Projects, "проекты: контейнеры хоста") || !AllowedOn(Perm.RunCheck, h, "проекты: контейнеры хоста")) return new();
        WebPrompts.Channel.Value = Prompts;
        var cfg = _store.ForConnect(h);
        return await Task.Run(() => ProjectHostScan.Containers(cfg, CancellationToken.None));
    }

    // ---------- ⚙ → «Проекты» ----------

    /// <summary>Что задано — без самих токенов: в браузер они не уходят.</summary>
    public (bool GitHub, string GitLabUrl, bool GitLab, bool IgnoreCert) RepoAccessState
    {
        get { var a = _store.LoadRepoAccess(); return (a.GitHubToken.Length > 0, a.GitLabUrl, a.GitLabToken.Length > 0, a.GitLabIgnoreCert); }
    }

    /// <summary>Сохранить токен GitHub; пустой — удалить.</summary>
    public string SaveGitHub(string token)
    {
        if (!Allowed(Perm.Settings, "настройки: проекты GitHub")) return "Нет права «Настройки».";
        token = token.Trim();
        _store.SaveRepoAccess(_store.LoadRepoAccess() with { GitHubToken = token });
        _audit.Write(Who, "настройки: проекты GitHub", token.Length > 0 ? "задан токен" : "токен удалён");
        return token.Length > 0 ? "Сохранено." : "Токен удалён.";
    }

    /// <summary>Сохранить GitLab. Пустой токен — оставить прежний, но только для того же сервера: на чужой адрес он не уходит.</summary>
    public string SaveGitLab(string url, string token, bool ignoreCert)
    {
        if (!Allowed(Perm.Settings, "настройки: проекты GitLab")) return "Нет права «Настройки».";
        if (GitLabFor(url, token, ignoreCert, out var next) is { } err) return err;
        _store.SaveRepoAccess(next);
        _audit.Write(Who, "настройки: проекты GitLab", next.GitLabUrl + (token.Trim().Length > 0 ? ", новый токен" : "") + (ignoreCert ? ", сертификат не проверяется" : ""));
        return "Сохранено.";
    }

    public string ForgetGitLab()
    {
        if (!Allowed(Perm.Settings, "настройки: проекты GitLab")) return "Нет права «Настройки».";
        _store.SaveRepoAccess(_store.LoadRepoAccess() with { GitLabUrl = "", GitLabToken = "", GitLabIgnoreCert = false });
        _audit.Write(Who, "настройки: проекты GitLab", "адрес и токен удалены");
        return "Адрес и токен удалены.";
    }

    /// <summary>Проверить введённое (или сохранённое, если токен не введён). Ничего не сохраняет.</summary>
    public async Task<string> ProbeGitHub(string token)
    {
        if (!Allowed(Perm.Settings, "настройки: проверить доступ GitHub")) return "Нет права «Настройки».";
        token = token.Trim().Length > 0 ? token.Trim() : _store.LoadRepoAccess().GitHubToken;
        return token.Length == 0 ? "Введите токен." : await RepoSources.Probe(new GitHubClient(token));
    }

    public async Task<string> ProbeGitLab(string url, string token, bool ignoreCert)
    {
        if (!Allowed(Perm.Settings, "настройки: проверить доступ GitLab")) return "Нет права «Настройки».";
        if (GitLabFor(url, token, ignoreCert, out var a) is { } err) return err;
        return await RepoSources.Probe(new GitLabClient(a.GitLabUrl, a.GitLabToken, a.GitLabIgnoreCert));
    }

    private string? GitLabFor(string url, string token, bool ignoreCert, out RepoAccess next)
    {
        next = _store.LoadRepoAccess();
        if (GitLabClient.Normalize(url, out var server) is { } bad) return bad;
        token = token.Trim();
        if (token.Length == 0)
        {
            if (next.GitLabToken.Length == 0) return "Введите токен.";
            if (!string.Equals(server, next.GitLabUrl, StringComparison.OrdinalIgnoreCase)) return "Адрес изменён — введите токен этого сервера.";
            token = next.GitLabToken;
        }
        next = next with { GitLabUrl = server, GitLabToken = token, GitLabIgnoreCert = ignoreCert };
        return null;
    }
}
