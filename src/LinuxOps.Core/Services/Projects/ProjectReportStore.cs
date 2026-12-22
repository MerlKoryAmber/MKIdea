using System.IO;
using System.Text.Json;

namespace LinuxOps.Services.Projects;

/// <summary>Последний отчёт каждого проекта — файл в папке projects рядом с настройками (имя: владелец__репозиторий.json).</summary>
public static class ProjectReportStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string Folder => Path.Combine(DefaultsStore.AppDirectory, "projects");

    private static string FileOf(string key) => Path.Combine(Folder, Safe(key) + ".json");

    private static string Safe(string key)
    {
        var parts = key.Split('/', 2);
        static string Clean(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '_'));
        // путь GitLab длиннее «владелец/имя»: «a/b_c» и «a/b/c» дали бы один файл — добавляем хеш
        if (key.StartsWith("gitlab:", StringComparison.Ordinal))
            return Clean(key) + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..8];
        return parts.Length == 2 ? Clean(parts[0]) + "__" + Clean(parts[1]) : Clean(key);
    }

    public static ProjectReport? Load(string key)
    {
        try
        {
            var f = FileOf(key);
            return File.Exists(f) ? JsonSerializer.Deserialize<ProjectReport>(File.ReadAllText(f), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            CrashLog.Write($"Отчёт проекта {key} не прочитан", ex);
            return null;
        }
    }

    public static void Save(ProjectReport report)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var f = FileOf(report.Key.Length > 0 ? report.Key : report.Repo);
            File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(report, Json));
            File.Move(f + ".tmp", f, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"Отчёт проекта {report.Repo} не сохранён", ex);
        }
    }

    public static void Delete(string key)
    {
        try { File.Delete(FileOf(key)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
