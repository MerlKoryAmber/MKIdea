using LinuxOps.Models;
using LinuxOps.Services;

namespace LinuxOps.Web.Services;

/// <summary>
/// Постановка уже созданной пары на один хост (0.7.11): дописать открытый, проверить вход, записать секрет, снять старую строку службы.
/// Пароль в базе не стирается. Чужие строки authorized_keys не трогаются.
/// </summary>
public static class SshKeyPlace
{
    public const string CommentPrefix = "linuxops-web ";

    public static bool IsServerKey(string? keyName)
        => keyName != null && keyName.StartsWith(CommentPrefix, StringComparison.Ordinal);

    /// <summary>Логин учётки службы: как принимает useradd, пустое имя — не задан.</summary>
    public static bool LoginOk(string login)
    {
        if (login.Length is < 1 or > 32) return false;
        if (login[0] is not (>= 'a' and <= 'z' or '_')) return false;
        for (var i = 1; i < login.Length; i++)
        {
            var c = login[i];
            if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        }
        return true;
    }

    /// <summary>
    /// Поставить ключ службы на учётку <paramref name="login"/> и перевести хост на вход ей (0.7.24).
    /// authorized_keys прежнего пользователя не меняется. Вход для записи — текущий секрет, от root.
    /// </summary>
    public static KeyInstallLine PlaceService(WebStore store, AuditLog audit, string who, StoredHost h, string login,
        string privateKey, string publicLine, string fingerprint, string comment)
    {
        var title = h.Config.Title;
        if (!LoginOk(login)) return Fail(audit, who, h, "логин службы не задан или недопустим");
        HostConfig cfg;
        try { cfg = store.ForConnect(h); }
        catch (Exception ex) { return Fail(audit, who, h, "не прочитан секрет: " + ex.Message); }
        var already = store.SecretOf(h.Id, WebStore.ServiceKeyKind).Length > 0;
        if (string.Equals(login, cfg.Username, StringComparison.Ordinal) && !already)
            return Fail(audit, who, h, "логин службы совпадает с логином инвентаря — ключ туда не пишется");
        if (string.IsNullOrEmpty(cfg.Password) && string.IsNullOrWhiteSpace(cfg.PrivateKeyText))
            return Fail(audit, who, h, "нет ключа или пароля, чтобы войти и записать новый");

        var blob = SshKeyGen.BlobOfLine(publicLine);
        var put = TryRun(cfg, ServiceScript, new Dictionary<string, string>
        {
            ["LO_LOGIN"] = login, ["LO_PUB"] = publicLine, ["LO_BLOB"] = blob, ["LO_PREFIX"] = CommentPrefix,
            ["LO_SUDO"] = h.Config.UseSudo ? "yes" : "no"
        }, out var putErr, asRoot: true);
        if (put is null) return Fail(audit, who, h, EnterFail(cfg.Username, putErr));
        if (put.ExitCode != 0 || LastLine(put.StdOut) is not ("added" or "present"))
            return Fail(audit, who, h, "не записан открытый ключ: " + Why(put));

        var probe = new HostConfig
        {
            Name = cfg.Name, Host = cfg.Host, Port = cfg.Port, Username = login, Auth = "PrivateKey",
            PrivateKeyText = privateKey, UseSudo = false, DistroHint = cfg.DistroHint, FolderId = cfg.FolderId
        };
        var check = TryRun(probe, "echo ok\n", null, out var checkErr);
        if (check is null || check.ExitCode != 0 || !check.StdOut.Contains("ok", StringComparison.Ordinal))
        {
            var why = check is null ? checkErr : Why(check);
            var back = TryRun(cfg, ServiceDropScript, new Dictionary<string, string> { ["LO_LOGIN"] = login, ["LO_BLOB"] = blob }, out _, asRoot: true);
            var left = back is null || back.ExitCode != 0 || LastLine(back.StdOut) != "removed";
            return Fail(audit, who, h, left
                ? "вход учёткой службы не прошёл, строка на хосте могла остаться: " + why
                : "вход учёткой службы не прошёл, строка снята: " + why);
        }

        var switched = new HostConfig
        {
            Name = cfg.Name, Host = cfg.Host, Port = cfg.Port, Username = login, Auth = "PrivateKey",
            UseSudo = h.Config.UseSudo, DistroHint = cfg.DistroHint, FolderId = cfg.FolderId, IsSelected = h.Config.IsSelected
        };
        try
        {
            store.PutSecret(h.Id, WebStore.ServiceKeyKind, privateKey);
            store.SaveHosts([(h, switched, null, privateKey, comment)]);
        }
        catch (Exception ex) { return Fail(audit, who, h, "вход новым есть, в хранилище не записан: " + ex.Message); }
        store.PutSetting("keyat:" + h.Id, DateTime.UtcNow.ToString("o"));
        store.PutSetting("keyerr:" + h.Id, "");
        audit.Write(who, "ключ SSH: поставлен", $"{title} ({cfg.Host}), вход переведён на {login}, {fingerprint}");
        return new(title, "хост переведён на " + login, true);
    }

    public static KeyInstallLine Apply(WebStore store, AuditLog audit, string who, StoredHost h, string user, bool? sudo,
        string privateKey, string publicLine, string fingerprint, string comment)
    {
        var title = h.Config.Title;
        HostConfig cfg;
        try { cfg = store.ForConnect(h); }
        catch (Exception ex) { return Fail(audit, who, h, "не прочитан секрет: " + ex.Message); }

        var login = user.Length > 0 ? user : cfg.Username;
        if (string.IsNullOrWhiteSpace(login)) return Fail(audit, who, h, "не задан логин");
        cfg.Username = login;
        if (string.IsNullOrEmpty(cfg.Password) && string.IsNullOrWhiteSpace(cfg.PrivateKeyText))
            return Fail(audit, who, h, "нет ключа или пароля, чтобы войти и записать новый");

        string? oldBlob = null;
        if (!string.Equals(cfg.Auth, "Password", StringComparison.OrdinalIgnoreCase))
        {
            try { oldBlob = SshAuth.OpenSshPublicBlob(cfg); }
            catch (Exception ex) { return Fail(audit, who, h, OneLine(ex.Message)); }
        }

        var put = TryRun(cfg, PutScript, new Dictionary<string, string> { ["LO_PUB"] = publicLine, ["LO_BLOB"] = SshKeyGen.BlobOfLine(publicLine) }, out var putErr);
        if (put is null) return Fail(audit, who, h, EnterFail(login, putErr));
        if (put.ExitCode != 0 || LastLine(put.StdOut) is not ("added" or "present"))
            return Fail(audit, who, h, "не записан открытый ключ: " + Why(put));

        var probe = new HostConfig
        {
            Name = cfg.Name, Host = cfg.Host, Port = cfg.Port, Username = login, Auth = "PrivateKey",
            PrivateKeyText = privateKey, UseSudo = false, DistroHint = cfg.DistroHint, FolderId = cfg.FolderId
        };
        var check = TryRun(probe, "echo ok\n", null, out var checkErr);
        if (check is null) return Fail(audit, who, h, "не переключено: " + EnterFail(login, checkErr));
        if (check.ExitCode != 0 || !check.StdOut.Contains("ok", StringComparison.Ordinal))
            return Fail(audit, who, h, "не переключено: " + Why(check));

        var saved = new HostConfig
        {
            Name = cfg.Name, Host = cfg.Host, Port = cfg.Port, Username = login, Auth = "PrivateKey",
            UseSudo = sudo ?? h.Config.UseSudo, DistroHint = cfg.DistroHint, FolderId = cfg.FolderId, IsSelected = h.Config.IsSelected
        };
        try { store.SaveHosts([(h, saved, null, privateKey, comment)]); }
        catch (Exception ex) { return Fail(audit, who, h, "вход новым есть, в хранилище не записан: " + ex.Message); }

        store.PutSetting("keyat:" + h.Id, DateTime.UtcNow.ToString("o"));
        store.PutSetting("keyerr:" + h.Id, "");

        if (oldBlob is null)
        {
            audit.Write(who, "ключ SSH: поставлен", $"{title} ({cfg.Host}), {fingerprint}, вход был паролем");
            return new(title, "пущено новым", true);
        }
        if (string.Equals(oldBlob, SshKeyGen.BlobOfLine(publicLine), StringComparison.Ordinal))
        {
            audit.Write(who, "ключ SSH: поставлен", $"{title} ({cfg.Host}), {fingerprint}, тот же ключ");
            return new(title, "пущено новым", true);
        }

        var drop = TryRun(probe, DropScript, new Dictionary<string, string> { ["LO_BLOB"] = oldBlob }, out var dropErr);
        if (drop is null || drop.ExitCode != 0)
        {
            var why = drop is null ? dropErr : Why(drop);
            store.PutSetting("keyerr:" + h.Id, "старый публичный не снят");
            audit.Write(who, "ключ SSH: старый публичный не снят", $"{title} ({cfg.Host}): {why}");
            return new(title, "пущено новым, старый публичный не снят", false);
        }
        if (LastLine(drop.StdOut) == "removed")
        {
            audit.Write(who, "ключ SSH: поставлен", $"{title} ({cfg.Host}), {fingerprint}, старый снят");
            return new(title, "пущено новым, старый снят", true);
        }
        store.PutSetting("keyerr:" + h.Id, "старый публичный не снят");
        audit.Write(who, "ключ SSH: старый публичный не снят", $"{title} ({cfg.Host}): строка не найдена");
        return new(title, "пущено новым, старый публичный не снят", false);
    }

    private static KeyInstallLine Fail(AuditLog audit, string who, StoredHost h, string text)
    {
        audit.Write(who, "ключ SSH: не переключено", $"{h.Config.Title} ({h.Config.Host}): {text}");
        return new(h.Config.Title, text, false);
    }

    private static ActionResult? TryRun(HostConfig cfg, string script, IReadOnlyDictionary<string, string>? env, out string error, bool asRoot = false)
    {
        try
        {
            error = "";
            using var ssh = SshRunner.Connect(cfg, TimeSpan.FromSeconds(25));
            return asRoot
                ? ssh.RunAsRoot("ssh-key", script, 30, cfg, env)
                : ssh.Run("ssh-key", script, timeoutSeconds: 30, sudo: false, host: cfg, env: env);
        }
        catch (Exception ex)
        {
            error = OneLine(ex.Message);
            return null;
        }
    }

    private static string EnterFail(string login, string error)
        => error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            ? "не вошли как " + login + ": хост не принял этот ключ или пароль"
            : "не вошли как " + login + ": " + error;

    private static string Why(ActionResult r)
    {
        var text = string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr;
        return string.IsNullOrWhiteSpace(text) ? r.Summary : OneLine(text);
    }

    private static string OneLine(string text)
    {
        var line = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return line.Length <= 180 ? line : line[..180];
    }

    private static string LastLine(string text)
        => text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";

    private const string PutScript = """
        umask 077
        d="$HOME/.ssh"
        install -d -m 700 "$d"
        touch "$d/authorized_keys"
        chmod 600 "$d/authorized_keys"
        if awk -v b="$LO_BLOB" 'NF>=2 && $2==b { found=1 } END { exit !found }' "$d/authorized_keys"; then
          echo present
        else
          printf '%s\n' "$LO_PUB" >> "$d/authorized_keys"
          echo added
        fi
        """;

    private const string DropScript = """
        ak="$HOME/.ssh/authorized_keys"
        [ -f "$ak" ] || { echo missing; exit 0; }
        tmp=$(mktemp)
        awk -v b="$LO_BLOB" 'NF>=2 && $2==b { next } { print }' "$ak" > "$tmp"
        if cmp -s "$ak" "$tmp"; then echo missing; rm -f "$tmp"; exit 0; fi
        cat "$tmp" > "$ak"
        rm -f "$tmp"
        chmod 600 "$ak"
        echo removed
        """;

    /// <summary>Учётка службы: создать без пароля, если её нет. Снять прежние строки linuxops-web, чужие не трогать.</summary>
    private const string ServiceScript = """
        login=$LO_LOGIN
        if ! id "$login" >/dev/null 2>&1; then
          useradd -m -s /bin/bash "$login" || { echo "useradd"; exit 1; }
          passwd -l "$login" >/dev/null 2>&1 || true
        fi
        home=$(getent passwd "$login" | awk -F: '{print $6}')
        [ -n "$home" ] && [ "$home" != "/" ] || { echo "no home"; exit 1; }
        pg=$(id -gn "$login")
        d="$home/.ssh"
        install -d -m 700 "$d" || exit 1
        ak="$d/authorized_keys"
        touch "$ak" || exit 1
        tmp=$(mktemp)
        awk -v p="$LO_PREFIX" -v b="$LO_BLOB" 'index($0, p) && index($0, b)==0 { next } { print }' "$ak" > "$tmp" || exit 1
        cat "$tmp" > "$ak" || exit 1
        rm -f "$tmp"
        if awk -v b="$LO_BLOB" 'index($0, b) { found=1 } END { exit !found }' "$ak"; then
          state=present
        else
          printf '%s\n' "$LO_PUB" >> "$ak" || exit 1
          state=added
        fi
        chown -R "$login:$pg" "$d" || exit 1
        chmod 700 "$d" || exit 1
        chmod 600 "$ak" || exit 1
        if [ "$LO_SUDO" = "yes" ]; then
          defaults="Defaults:$login !targetpw"
          rule="$login ALL=(ALL) NOPASSWD: ALL"
          file="/etc/sudoers.d/linuxops-$login"
          if ! { [ -f "$file" ] && grep -qxF -- "$defaults" "$file" && grep -qxF -- "$rule" "$file"; }; then
            printf '%s\n%s\n' "$defaults" "$rule" > "$file" || exit 1
            chmod 440 "$file" || exit 1
            if command -v visudo >/dev/null 2>&1; then
              visudo -c >/dev/null 2>&1 || { rm -f "$file"; echo "sudoers"; exit 1; }
            fi
          fi
        fi
        echo "$state"
        """;

    private const string ServiceDropScript = """
        login=$LO_LOGIN
        home=$(getent passwd "$login" | awk -F: '{print $6}')
        ak="$home/.ssh/authorized_keys"
        [ -f "$ak" ] || { echo missing; exit 0; }
        tmp=$(mktemp)
        awk -v b="$LO_BLOB" 'index($0, b) { next } { print }' "$ak" > "$tmp"
        if cmp -s "$ak" "$tmp"; then echo missing; rm -f "$tmp"; exit 0; fi
        cat "$tmp" > "$ak"
        rm -f "$tmp"
        chmod 600 "$ak"
        echo removed
        """;
}
