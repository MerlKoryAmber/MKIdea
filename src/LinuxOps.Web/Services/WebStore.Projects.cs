using System.Text.Json;
using LinuxOps.Services.Projects;

namespace LinuxOps.Web.Services;

/// <summary>Проект вкладки Projects: что проверяем, последний отчёт и кто его запускал.</summary>
public sealed record StoredProject(ProjectConfig Config, ProjectReport? Report, string CheckedBy)
{
    public string Key => Config.Key;
}

/// <summary>Projects: проекты и отчёты — в базе сервиса; токены GitHub и GitLab — общие, зашифрованы (SecretBox).</summary>
public sealed partial class WebStore
{
    private const string GitHubTokenKey = "projects.github.token";
    private const string GitLabUrlKey = "projects.gitlab.url";
    private const string GitLabTokenKey = "projects.gitlab.token";
    private const string GitLabAnyCertKey = "projects.gitlab.anycert";
    private bool _projectsReady;

    private void EnsureProjects()
    {
        if (_projectsReady) return;
        using var c = Open();
        Exec(c, "CREATE TABLE IF NOT EXISTS projects(key TEXT PRIMARY KEY COLLATE NOCASE, json TEXT NOT NULL, report TEXT NOT NULL DEFAULT '', checked_by TEXT NOT NULL DEFAULT '')");
        _projectsReady = true;
    }

    public List<StoredProject> LoadProjects()
    {
        EnsureProjects();
        var list = new List<StoredProject>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json, report, checked_by FROM projects";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (JsonSerializer.Deserialize<ProjectConfig>(r.GetString(0), Json) is { } p)
                list.Add(new StoredProject(p, r.GetString(1) is { Length: > 0 } rep ? JsonSerializer.Deserialize<ProjectReport>(rep, Json) : null, r.GetString(2)));
        return list.OrderBy(p => p.Config.Repo, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public StoredProject? LoadProject(string key) => LoadProjects().FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Добавить. false — уже есть (развёртывания и отчёт не трогаем).</summary>
    public bool AddProject(ProjectConfig p)
    {
        EnsureProjects();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO projects(key, json) VALUES($k, $j)";
        cmd.Parameters.AddWithValue("$k", p.Key);
        cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(p));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Настройки проекта (развёртывания). Удалённый проект не воскрешает.</summary>
    public void UpdateProject(ProjectConfig p)
    {
        EnsureProjects();
        using var c = Open();
        Exec(c, "UPDATE projects SET json=$j WHERE key=$k", ("$k", p.Key), ("$j", JsonSerializer.Serialize(p)));
    }

    /// <summary>Отчёт проверки. Проект убрали, пока она шла, — отчёт не сохраняется.</summary>
    public void SaveProjectReport(string key, ProjectReport report, string who)
    {
        EnsureProjects();
        using var c = Open();
        Exec(c, "UPDATE projects SET report=$r, checked_by=$w WHERE key=$k", ("$k", key), ("$r", JsonSerializer.Serialize(report)), ("$w", who));
    }

    public void DeleteProject(string key)
    {
        EnsureProjects();
        using var c = Open();
        Exec(c, "DELETE FROM projects WHERE key=$k", ("$k", key));
    }

    public RepoAccess LoadRepoAccess() => new(
        Unprotect(GetSetting(GitHubTokenKey) ?? ""), GetSetting(GitLabUrlKey) ?? "",
        Unprotect(GetSetting(GitLabTokenKey) ?? ""), GetSetting(GitLabAnyCertKey) == "1");

    public void SaveRepoAccess(RepoAccess a)
    {
        PutSetting(GitHubTokenKey, a.GitHubToken.Length > 0 ? Protect(a.GitHubToken) : "");
        PutSetting(GitLabUrlKey, a.GitLabUrl);
        PutSetting(GitLabTokenKey, a.GitLabToken.Length > 0 ? Protect(a.GitLabToken) : "");
        PutSetting(GitLabAnyCertKey, a.GitLabIgnoreCert ? "1" : "0");
    }
}
