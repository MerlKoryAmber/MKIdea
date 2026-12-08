using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>Одна строка постановки ключа — в окне «Учётка SSH».</summary>
public sealed record KeyInstallLine(string Host, string Text, bool Ok);

/// <summary>
/// Ключ службы (0.7.23): пара создаётся на сервере и ставится учётке из ⚙ → «Ключи SSH».
/// Секрет входа хоста не меняется. Удаление ключа — только в базе, без подключения к хосту.
/// </summary>
public sealed partial class WebSession
{
    /// <summary>
    /// Создать одну пару и поставить её отмеченным хостам Linux. Логин — настройка sshkey.user.
    /// Право «Inventory» — на каждый, без права хост пропускается.
    /// </summary>
    public async Task<IReadOnlyList<KeyInstallLine>> CreateServiceKey(IReadOnlyList<StoredHost> hosts)
    {
        var login = (_store.GetSetting("sshkey.user") ?? "").Trim();
        if (!SshKeyPlace.LoginOk(login))
            return [new("", "Задайте логин службы в ⚙ → «Ключи SSH».", false)];

        var list = hosts.Where(h => !h.IsWindows && !h.IsNetwork && Hosts.Contains(h)).ToList();
        if (list.Count == 0) return [new("", "Не выбрано ни одного хоста Linux.", false)];
        if (!(Can(Perm.HostsEdit) || Can(Perm.InvHosts)))
        {
            Deny(Perm.InvHosts, "ключ SSH");
            return [new("", "Нет права «Inventory: хосты».", false)];
        }

        SshKeyPair pair;
        var comment = SshKeyPlace.CommentPrefix + DateTime.UtcNow.AddHours(3).ToString("yyyy-MM-dd");
        try { pair = SshKeyGen.Create(Path.Combine(WebPaths.DataDir, "keygen"), comment); }
        catch (Exception ex)
        {
            _audit.Write(Who, "ключ SSH: не создан", ex.Message);
            return [new("", ex.Message, false)];
        }
        _audit.Write(Who, "ключ SSH: создан", $"{comment}, {pair.Fingerprint}");

        var lines = new List<KeyInstallLine>();
        var todo = new List<StoredHost>();
        foreach (var h in list)
        {
            if (!CanEditHost(h))
            {
                Deny(Perm.InvHosts, $"ключ SSH: {h.Config.Title}");
                lines.Add(new(h.Config.Title, "нет права «Inventory: хосты»", false));
            }
            else todo.Add(h);
        }
        if (todo.Count == 0) return lines;

        var keys = todo.GroupBy(h => HostLocks.Key(h.Config.Host, h.Config.Port), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var got = _locks.TryLock(keys.Keys, Who, "Ключ SSH", out var busy);
        foreach (var (key, by) in busy)
            lines.Add(new(keys[key].Config.Title, $"занят: {by.Who}, {by.What}", false));
        var free = todo.Where(h => got.Contains(HostLocks.Key(h.Config.Host, h.Config.Port), StringComparer.OrdinalIgnoreCase)).ToList();
        WebPrompts.Channel.Value = Prompts;
        try
        {
            foreach (var h in free)
                lines.Add(await Task.Run(() => SshKeyPlace.PlaceService(_store, _audit, Who, h, login, pair.PrivateOpenSsh, pair.PublicLine, pair.Fingerprint, comment)));
        }
        finally
        {
            _locks.Release(got);
        }
        Notify();
        return lines;
    }

    /// <summary>Стереть ключ службы в базе. На хост не ходит. Пустая строка — стёрто, иначе причина.</summary>
    public string DeleteServiceKey(string hostId)
    {
        if (!Allowed(Perm.Settings, "ключ SSH: удалить")) return "Нет права «Настройки».";
        var h = Hosts.FirstOrDefault(x => string.Equals(x.Id, hostId, StringComparison.Ordinal));
        if (h is null) return "Хост не найден.";
        if (!_store.DeleteServiceKeyLocal(h, out var cleared))
            return "Ключа службы нет.";
        if (cleared)
        {
            h.HasKey = false;
            h.KeyName = "";
            if (h.HasPassword) h.Config.Auth = "Password";
        }
        _audit.Write(Who, "ключ SSH: удалён", $"{h.Config.Title} ({h.Config.Host})" + (cleared ? ", секрет входа снят" : ""));
        Notify();
        return "";
    }
}
