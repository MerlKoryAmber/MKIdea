using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LinuxOps.Web.Services;

/// <summary>Правила папки для делегатов (0.7.34): таблица folder_policy.</summary>
public sealed partial class WebStore
{
    private void EnsureFolderPolicySchema(SqliteConnection c) =>
        Exec(c, "CREATE TABLE IF NOT EXISTS folder_policy(folder_id TEXT PRIMARY KEY, json TEXT NOT NULL)");

    public FolderPolicy? LoadFolderPolicy(string folderId)
    {
        if (string.IsNullOrEmpty(folderId)) return null;
        using var c = Open();
        EnsureFolderPolicySchema(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM folder_policy WHERE folder_id=$id";
        cmd.Parameters.AddWithValue("$id", folderId);
        if (cmd.ExecuteScalar() is not string json || string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<FolderPolicy>(json, Json); }
        catch { return null; }
    }

    public bool HasFolderPolicy(string folderId) => LoadFolderPolicy(folderId) is not null;

    /// <summary>Сохранить правила. Пустые списки — удалить запись (наследование от предка).</summary>
    public void SaveFolderPolicy(string folderId, FolderPolicy? policy)
    {
        if (string.IsNullOrEmpty(folderId)) return;
        using var c = Open();
        EnsureFolderPolicySchema(c);
        if (policy is null || policy.IsEmpty)
        {
            Exec(c, "DELETE FROM folder_policy WHERE folder_id=$id", ("$id", folderId));
            return;
        }
        var clean = new FolderPolicy
        {
            Subnets = policy.Subnets.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            DnsSuffixes = policy.DnsSuffixes.Select(s => s.Trim().TrimStart('.')).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Kinds = policy.Kinds.Select(k => k.Trim().ToLowerInvariant()).Where(k => k is FolderPolicy.KindLinux or FolderPolicy.KindWindows or FolderPolicy.KindNetwork)
                .Distinct().ToList()
        };
        if (clean.IsEmpty)
        {
            Exec(c, "DELETE FROM folder_policy WHERE folder_id=$id", ("$id", folderId));
            return;
        }
        Exec(c, "INSERT INTO folder_policy(folder_id, json) VALUES($id, $j) ON CONFLICT(folder_id) DO UPDATE SET json=$j",
            ("$id", folderId), ("$j", JsonSerializer.Serialize(clean)));
    }

    public void DeleteFolderPolicy(string folderId)
    {
        if (string.IsNullOrEmpty(folderId)) return;
        using var c = Open();
        EnsureFolderPolicySchema(c);
        Exec(c, "DELETE FROM folder_policy WHERE folder_id=$id", ("$id", folderId));
    }

    /// <summary>Ближайшая папка вверх с заданными правилами (включая саму).</summary>
    public FolderPolicy? EffectiveFolderPolicy(string folderId, IReadOnlyList<LinuxOps.Models.HostFolder> folders)
    {
        for (var id = folderId; !string.IsNullOrEmpty(id); id = folders.FirstOrDefault(f => f.Id == id)?.ParentId ?? "")
        {
            var p = LoadFolderPolicy(id);
            if (p is not null) return p;
        }
        return null;
    }
}
