using System.IO;
using System.Text.Json;

namespace LinuxOps.Services.Projects;

/// <summary>Последний отчёт каждого проекта — файл в папке projects рядом с настройками (имя: владелец__репозиторий.json).</summary>
public static class ProjectReportStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string Folder => Path.Combine(DefaultsStore.AppDirectory, "projects");

    private static string FileOf(string repo) => Path.Combine(Folder, Safe(repo) + ".json");

    private static string Safe(string repo)
    {
        var parts = repo.Split('/', 2);
        static string Clean(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '_'));
        return parts.Length == 2 ? Clean(parts[0]) + "__" + Clean(parts[1]) : Clean(repo);
    }

    public static ProjectReport? Load(string repo)
    {
        try
        {
            var f = FileOf(repo);
            return File.Exists(f) ? JsonSerializer.Deserialize<ProjectReport>(File.ReadAllText(f), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            CrashLog.Write($"Отчёт проекта {repo} не прочитан", ex);
            return null;
        }
    }

    public static void Save(ProjectReport report)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var f = FileOf(report.Repo);
            File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(report, Json));
            File.Move(f + ".tmp", f, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"Отчёт проекта {report.Repo} не сохранён", ex);
        }
    }

    public static void Delete(string repo)
    {
        try { File.Delete(FileOf(repo)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
