using System.Security.Cryptography;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>
/// Два пула доменных учёток из групп одного OU (0.7.21). Пароль человек не видит.
/// Админ — пароль на один сеанс: logoff, новый пароль, затем свободна.
/// Пользователь RDP — пароль по сроку в днях, не после каждого сеанса. Пока сеанс идёт, учётку не берёт второй.
/// </summary>
public sealed class RdpPool(WebStore store, AuditLog audit, Guac.GuacLive live, ILogger<RdpPool> log) : BackgroundService
{
    public const string KindAdmin = "admin";
    public const string KindUser = "user";
    public const string WhoService = "служба";
    public const int MaxDays = 3650;
    private readonly object _claim = new();
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _synced = DateTime.MinValue;

    public bool Working { get { lock (_claim) return _busy.Count > 0; } }

    public static string KindText(string kind) => kind == KindUser ? "пользователь" : "админ";

    public static string StateText(string state) => state switch
    {
        "free" => "свободна",
        "held" => "занята",
        "failed" => "пароль не сменён",
        _ => state
    };

    public IReadOnlyList<RdpPoolAccount> Rows() => store.LoadPool();

    public RdpPoolConfig Config() => store.LoadPoolConfig();

    /// <summary>Пустая строка — сохранено. days: пусто или 0 — пароль пользователей по сроку не менять.</summary>
    public string SaveConfig(string ou, string resetUser, string resetPassword, string adminGroup, string userGroup,
        string logoffUser, string logoffPassword, string daysRaw, string who)
    {
        ou = ou.Trim();
        resetUser = resetUser.Trim();
        adminGroup = adminGroup.Trim();
        userGroup = userGroup.Trim();
        logoffUser = logoffUser.Trim();
        if (ou.Contains('\n') || ou.Contains('\r')) return "OU — одна строка, DN каталога.";
        if (adminGroup.Length > 0 && !GroupOk(adminGroup)) return "Имя группы админов — как sAMAccountName в AD, без знаков * \\ / : ; | = , + ? < > [ ].";
        if (userGroup.Length > 0 && !GroupOk(userGroup)) return "Имя группы пользователей — как sAMAccountName в AD, без знаков * \\ / : ; | = , + ? < > [ ].";
        if (adminGroup.Length > 0 && adminGroup.Equals(userGroup, StringComparison.OrdinalIgnoreCase))
            return "Группа админов и группа пользователей — разные.";
        var daysText = daysRaw.Trim();
        int days;
        if (daysText.Length == 0 || daysText == "0") days = 0;
        else if (!int.TryParse(daysText, out days) || days < 1 || days > MaxDays)
            return "Срок пароля пользователей: число дней от 1 до " + MaxDays + ". Пусто или 0 — не менять.";
        var old = store.LoadPoolConfig();
        if (resetPassword.Length == 0 && resetUser.Length > 0 &&
            (!resetUser.Equals(old.ResetUser, StringComparison.OrdinalIgnoreCase) || old.ResetPasswordEnc.Length == 0))
            return "Введите пароль учётки сброса.";
        if (logoffPassword.Length == 0 && logoffUser.Length > 0 &&
            (!logoffUser.Equals(old.LogoffUser, StringComparison.OrdinalIgnoreCase) || old.LogoffPasswordEnc.Length == 0))
            return "Введите пароль учётки завершения сеанса.";
        var cfg = new RdpPoolConfig
        {
            OuDn = ou,
            ResetUser = resetUser,
            ResetPasswordEnc = resetPassword.Length == 0 ? old.ResetPasswordEnc : store.Protect(resetPassword),
            AdminGroup = adminGroup,
            UserGroup = userGroup,
            LogoffUser = logoffUser,
            LogoffPasswordEnc = logoffPassword.Length == 0 ? old.LogoffPasswordEnc : store.Protect(logoffPassword),
            UserDays = days
        };
        store.SavePoolConfig(cfg);
        if (days > 0)
            foreach (var row in store.LoadPool())
                if (row.Kind == KindUser && row.Pwdat.Length == 0) store.StampPoolPassword(row.Sam);
        audit.Write(who, "настройки: пул RDP",
            $"OU {(ou.Length == 0 ? "не задан" : ou)}, админы {(adminGroup.Length == 0 ? "нет" : adminGroup)}, пользователи {(userGroup.Length == 0 ? "нет" : userGroup)}, срок {(days > 0 ? days + " дн." : "нет")}");
        return "";
    }

    public Task<string> SyncAsync(string who) => Task.Run(() => Sync(who));

    /// <summary>Состав пула = люди групп, которые лежат в OU. Новым сразу меняется пароль. Ушедших из группы убираем, занятую — после сеанса.</summary>
    public string Sync(string who)
    {
        var cfg = store.LoadPoolConfig();
        var auth = store.LoadAuth();
        var reset = store.PoolSecret(cfg.ResetPasswordEnc);
        if (cfg.AdminGroup.Length == 0 && cfg.UserGroup.Length == 0) return "Укажите группу админов или группу пользователей.";
        var admins = LdapAuth.PoolMembers(auth, cfg.ResetUser, reset, cfg.OuDn, cfg.AdminGroup);
        if (admins.Error.Length > 0) return admins.Error;
        var users = LdapAuth.PoolMembers(auth, cfg.ResetUser, reset, cfg.OuDn, cfg.UserGroup);
        if (users.Error.Length > 0) return users.Error;
        var want = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var both = new List<string>();
        foreach (var sam in admins.InOu) want[sam] = KindAdmin;
        foreach (var sam in users.InOu)
        {
            if (want.ContainsKey(sam)) { both.Add(sam); want.Remove(sam); }
            else want[sam] = KindUser;
        }
        var added = 0;
        var removed = 0;
        var later = 0;
        foreach (var (sam, kind) in want)
        {
            var row = store.FindPool(sam);
            if (row is null)
            {
                var err = Admit(sam, kind, cfg, auth, reset);
                if (err.Length > 0) return sam + ": " + err;
                added++;
            }
            else if (!row.Kind.Equals(kind, StringComparison.Ordinal))
            {
                if (row.State == "free") store.SetPoolKind(sam, kind);
            }
            else if (row.Leaving) store.SetPoolLeaving(sam, false);
        }
        foreach (var row in store.LoadPool())
        {
            if (want.ContainsKey(row.Sam) || both.Any(s => s.Equals(row.Sam, StringComparison.OrdinalIgnoreCase))) continue;
            if (row.State == "free")
            {
                var err = DropFree(row.Sam, cfg, auth, reset);
                if (err.Length > 0) return row.Sam + ": " + err;
                removed++;
            }
            else if (!row.Leaving)
            {
                store.SetPoolLeaving(row.Sam, true);
                later++;
            }
        }
        audit.Write(who, "пул RDP: состав", $"добавлено {added}, убрано {removed}, после сеанса {later}");
        var tail = new List<string>();
        if (both.Count > 0) tail.Add("в обеих группах, не взяты: " + string.Join(", ", both));
        var outside = admins.Outside + users.Outside;
        var disabled = admins.Disabled + users.Disabled;
        if (outside > 0) tail.Add($"вне OU: {outside}");
        if (disabled > 0) tail.Add($"отключены в AD: {disabled}");
        return $"Добавлено {added}, убрано {removed}" + (later > 0 ? $", уйдут после сеанса: {later}" : "") +
               (tail.Count > 0 ? ". " + string.Join(". ", tail) + "." : ".");
    }

    /// <summary>Занять свободную учётку вида. Пустой Sam — нельзя (текст в Error).</summary>
    public (string Sam, string Password, string Error) Take(string kind, string hostId, string who)
    {
        var (sam, password) = store.TakePool(kind, hostId, who);
        if (sam.Length == 0) return ("", "", kind == KindUser ? "Нет свободной учётки пользователей." : "Нет свободной учётки админов.");
        if (password.Length == 0)
        {
            store.MarkPool(sam, "failed", "в хранилище нет пароля", clearHold: false);
            audit.Write(who, "пул RDP: не выдана", sam + ": в хранилище нет пароля");
            return ("", "", "Учётка пула без пароля в хранилище. Она помечена «пароль не сменён».");
        }
        return (sam, password, "");
    }

    public void Bind(string sam, string session) => store.BindPool(sam, session);

    public void Schedule(string sessionId) => _ = Run(() => FinishSessionAsync(sessionId));

    public string Retry(string sam, string who)
    {
        var row = store.FindPool(sam);
        if (row is null) return "Нет такой учётки.";
        if (row.State == "free") return "Учётка свободна, менять нечего.";
        if (row.State == "held" && row.Session.Length > 0 && live.Find(row.Session) is not null)
            return "Сеанс ещё идёт. Освободится после отключения.";
        audit.Write(who, "пул RDP: повтор смены", sam);
        _ = Run(() => ReleaseAsync(sam, drop: false));
        return "";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken); }
        catch (OperationCanceledException) { return; }
        await SweepAsync(restart: true);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) { return; }
            await SweepAsync(restart: false);
        }
    }

    private async Task SweepAsync(bool restart)
    {
        if (restart || DateTime.UtcNow - _synced > TimeSpan.FromMinutes(10))
        {
            var cfg = store.LoadPoolConfig();
            if (cfg.AdminGroup.Length > 0 || cfg.UserGroup.Length > 0)
            {
                var text = Sync(WhoService);
                _synced = DateTime.UtcNow;
                if (!text.StartsWith("Добавлено", StringComparison.Ordinal)) log.LogWarning("пул RDP: {Text}", text);
            }
        }
        await RotateDueAsync();
        foreach (var row in store.LoadPool())
        {
            if (row.State == "free") continue;
            if (row.State == "failed")
            {
                if (restart) await ReleaseAsync(row.Sam, drop: false);
                continue;
            }
            if (row.Session.Length > 0 && live.Find(row.Session) is not null) continue;
            if (!restart && !Stale(row.HeldAt)) continue;
            await ReleaseAsync(row.Sam, drop: false);
        }
    }

    /// <summary>Пароль обычных пользователей по сроку. Открытый сеанс не рвётся: в AD пароль уже новый, рабочий стол жив до выхода.</summary>
    private async Task RotateDueAsync()
    {
        var days = store.LoadPoolConfig().UserDays;
        if (days < 1) return;
        foreach (var row in store.LoadPool().Where(r => r.Kind == KindUser && r.State != "failed"))
        {
            if (row.Pwdat.Length == 0) { store.StampPoolPassword(row.Sam); continue; }
            if (!Due(row.Pwdat, days)) continue;
            await RotatePasswordAsync(row.Sam);
        }
    }

    private async Task RotatePasswordAsync(string sam)
    {
        if (!await WaitClaim(sam)) return;
        try
        {
            var row = store.FindPool(sam);
            if (row is null || row.Kind != KindUser) return;
            var cfg = store.LoadPoolConfig();
            var next = NewPassword();
            var err = LdapAuth.ResetPoolPassword(store.LoadAuth(), cfg.ResetUser, store.PoolSecret(cfg.ResetPasswordEnc), cfg.OuDn, sam, next, setFlags: false);
            if (err.Length > 0)
            {
                store.MarkPool(sam, row.State, err, clearHold: false);
                audit.Write(WhoService, "пул RDP: срок не сменён", sam + ": " + err);
                return;
            }
            store.SetPoolPassword(sam, next);
            store.StampPoolPassword(sam);
            if (row.Error.Length > 0 && row.State != "failed") store.MarkPool(sam, row.State, "", clearHold: false);
            audit.Write(WhoService, "пул RDP: пароль по сроку", sam);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "пул RDP: срок {Sam}", sam);
        }
        finally { Unclaim(sam); }
    }

    private static bool Due(string pwdat, int days) =>
        DateTime.TryParse(pwdat, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
        && DateTime.UtcNow >= at.ToUniversalTime().AddDays(days);

    private static bool Stale(string heldAt) =>
        !DateTime.TryParse(heldAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
        || DateTime.UtcNow - at.ToUniversalTime() > TimeSpan.FromSeconds(90);

    private async Task FinishSessionAsync(string sessionId)
    {
        var row = store.FindPoolBySession(sessionId);
        if (row is null || row.State == "free") return;
        await ReleaseAsync(row.Sam, drop: false);
    }

    /// <summary>drop — убрать из пула: новый пароль нигде не сохраняется. Иначе админ получает новый пароль, пользователь — тот же.</summary>
    private async Task<string> ReleaseAsync(string sam, bool drop)
    {
        if (!await WaitClaim(sam)) return "Смена этой учётки уже идёт.";
        try
        {
            var row = store.FindPool(sam);
            if (row is null) return "";
            if (row.State == "free" && !drop) return "";
            var cfg = store.LoadPoolConfig();
            var auth = store.LoadAuth();
            if (row.HostId.Length > 0)
            {
                var host = store.LoadHosts().FirstOrDefault(h => h.Id == row.HostId);
                if (host is null) return Fail(sam, "Хост уже удалён, сеанс Windows не завершён.");
                var (credUser, credPw, credErr) = LogoffCred(cfg, row);
                if (credErr.Length > 0) return Fail(sam, credErr);
                var logoff = await RdpPoolWin.Logoff(host.Config.Host, auth.AdDomain, sam, credUser, credPw);
                if (logoff.Length > 0) return Fail(sam, logoff);
            }
            var gone = drop || row.Leaving;
            if (row.Kind == KindUser && !gone)
            {
                store.MarkPool(sam, "free", "", clearHold: true);
                audit.Write(WhoService, "пул RDP: свободна", sam + " (пользователь, пароль тот же)");
                return "";
            }
            var next = NewPassword();
            var reset = LdapAuth.ResetPoolPassword(auth, cfg.ResetUser, store.PoolSecret(cfg.ResetPasswordEnc), cfg.OuDn, sam, next, setFlags: false);
            if (reset.Length > 0) return Fail(sam, reset);
            if (gone)
            {
                store.DeletePool(sam);
                audit.Write(WhoService, "пул RDP: убрана", sam);
            }
            else
            {
                store.SetPoolPassword(sam, next);
                store.MarkPool(sam, "free", "", clearHold: true);
                audit.Write(WhoService, "пул RDP: свободна", sam);
            }
            return "";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "пул RDP: {Sam}", sam);
            return Fail(sam, "Сбой смены пароля: " + ex.Message);
        }
        finally { Unclaim(sam); }
    }

    private (string User, string Password, string Error) LogoffCred(RdpPoolConfig cfg, RdpPoolAccount row)
    {
        if (cfg.LogoffUser.Length > 0)
        {
            var pw = store.PoolSecret(cfg.LogoffPasswordEnc);
            return pw.Length == 0
                ? ("", "", "Не задан пароль учётки завершения сеанса.")
                : (cfg.LogoffUser, pw, "");
        }
        if (row.Kind == KindAdmin)
        {
            var pw = store.PoolPasswordOf(row.Sam);
            return pw.Length == 0 ? ("", "", "В хранилище нет пароля учётки.") : (row.Sam, pw, "");
        }
        return ("", "", "Нет учётки, которой можно завершить сеанс. Обычный пользователь RDP сам WinRM не откроет.");
    }

    private string Admit(string sam, string kind, RdpPoolConfig cfg, AuthSettings auth, string reset)
    {
        var password = NewPassword();
        var err = LdapAuth.ResetPoolPassword(auth, cfg.ResetUser, reset, cfg.OuDn, sam, password, setFlags: true);
        if (err.Length > 0) return err;
        try { store.InsertPool(sam, kind, password); }
        catch (Exception ex)
        {
            log.LogError(ex, "пул RDP: не записана {Sam}", sam);
            return "Пароль в AD уже сменён, но записать учётку в пул не удалось.";
        }
        return "";
    }

    private string DropFree(string sam, RdpPoolConfig cfg, AuthSettings auth, string reset)
    {
        var next = NewPassword();
        var err = LdapAuth.ResetPoolPassword(auth, cfg.ResetUser, reset, cfg.OuDn, sam, next, setFlags: false);
        if (err.Length > 0) return err;
        store.DeletePool(sam);
        return "";
    }

    private string Fail(string sam, string error)
    {
        store.MarkPool(sam, "failed", error, clearHold: false);
        audit.Write(WhoService, "пул RDP: пароль не сменён", sam + ": " + error);
        return error;
    }

    private async Task<bool> WaitClaim(string sam)
    {
        for (var i = 0; i < 40; i++)
        {
            if (Claim(sam)) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private bool Claim(string sam) { lock (_claim) return _busy.Add(sam); }
    private void Unclaim(string sam) { lock (_claim) _busy.Remove(sam); }

    private Task Run(Func<Task> work) => Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception ex) { log.LogError(ex, "пул RDP"); }
    });

    /// <summary>24 знака, без кавычек: их не принимает unicodePwd в этой записи.</summary>
    public static string NewPassword()
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        const string marks = "-_+=.";
        var all = lower + upper + digits + marks;
        var chars = new char[24];
        chars[0] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[1] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = marks[RandomNumberGenerator.GetInt32(marks.Length)];
        for (var i = 4; i < chars.Length; i++) chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    public static bool SamOk(string sam) =>
        sam.Length is >= 1 and <= 20 && sam.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>sAMAccountName группы: длиннее, чем у пользователя, пробелы и кириллица допустимы.</summary>
    public static bool GroupOk(string name) =>
        name.Length is >= 1 and <= 256 && name.IndexOfAny(['*', '\\', '/', ':', ';', '|', '=', ',', '+', '?', '<', '>', '[', ']', '"']) < 0
        && !name.Any(char.IsControl);
}
