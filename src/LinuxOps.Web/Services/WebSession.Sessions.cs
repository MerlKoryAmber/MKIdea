using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Guac;
using Renci.SshNet;

namespace LinuxOps.Web.Services;

/// <summary>Сеансы через guacd (Ф3): терминал SSH. Права — на хост; секреты — в пропуск сервиса, браузеру только номер.</summary>
public sealed partial class WebSession
{
    /// <summary>
    /// Открыть терминал SSH: право «Терминал» на хост, проверка ключа хоста (как в Actions — спросит, если новый),
    /// пропуск для туннеля. null — отказ (причина — в Notice).
    /// </summary>
    public async Task<string?> OpenTerminal(StoredHost h, GuacTickets tickets)
    {
        if (h.IsWindows) return null;
        if (!AllowedOn(Perm.Terminal, h, "терминал")) return null;
        var cfg = _store.ForConnect(h);
        WebPrompts.Channel.Value = Prompts;
        string hostKey;
        try
        {
            hostKey = await Task.Run(() => ProbeHostKey(cfg));
        }
        catch (Exception ex)
        {
            _audit.Write(Who, "терминал: не открыт", $"{h.Config.Title}: {ex.Message}");
            ShowNotice($"{h.Config.Title}: {ex.Message}");
            return null;
        }

        var p = new Dictionary<string, string>
        {
            ["hostname"] = cfg.Host,
            ["port"] = (cfg.Port <= 0 ? 22 : cfg.Port).ToString(),
            ["username"] = cfg.Username,
            ["host-key"] = hostKey,
            ["terminal-type"] = "xterm-256color",
            ["font-name"] = "monospace",
            ["font-size"] = "12",
            ["scrollback"] = "3000",
            ["color-scheme"] = "gray-black",
            ["recording-path"] = WebPaths.RecordingsDir,
            ["create-recording-path"] = "true",
            ["typescript-path"] = WebPaths.RecordingsDir,
            ["create-typescript-path"] = "true",
            ["server-alive-interval"] = "30"
        };
        if (cfg.Auth == "Password") p["password"] = cfg.Password;
        else p["private-key"] = cfg.PrivateKeyText.Replace("\r\n", "\n");

        var t = new GuacTicket { Login = User.Login, Who = Who, Protocol = "ssh", HostId = h.Id, HostTitle = h.Config.Title, Params = p };
        // имя записи = номер сеанса: по нему запись находится в журнале сеансов
        p["recording-name"] = t.Id + ".guac";
        p["typescript-name"] = t.Id + ".txt";
        Recording(p, t);
        return tickets.Issue(t);
    }

    /// <summary>
    /// Консоль PowerShell (Ф5): право «vCenter и PowerShell» (только встроенная «Админ»). guacd входит по SSH на этот сервер
    /// в учётку консоли ключом сервиса; ключ хоста — из файлов sshd этого сервера (тип — как выберет libssh2). Сеанс пишется.
    /// </summary>
    public string? OpenPowerShell(GuacTickets tickets)
    {
        if (!Allowed(Perm.Vcenter, "консоль PowerShell")) return null;
        string key;
        try { key = File.ReadAllText(WebPaths.PsKey).Replace("\r\n", "\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _audit.Write(Who, "PowerShell: не открыт", $"нет ключа консоли: {ex.Message}");
            ShowNotice($"Консоль PowerShell не настроена на сервере (нет {WebPaths.PsKey}). Повторите установку: linuxops-web → update.");
            return null;
        }
        var pubs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.Exists("/etc/ssh") ? Directory.GetFiles("/etc/ssh", "ssh_host_*_key.pub") : [])
        {
            var parts = File.ReadAllText(f).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && Libssh2KeyOrder.Contains(parts[0])) pubs.TryAdd(parts[0], parts[1]);
        }
        var pick = Libssh2KeyOrder.FirstOrDefault(pubs.ContainsKey);
        if (pick is null) { ShowNotice("Не найден ключ sshd этого сервера (/etc/ssh/ssh_host_*_key.pub)."); return null; }
        var port = WebPaths.PsSshPort;
        var p = new Dictionary<string, string>
        {
            ["hostname"] = "127.0.0.1",
            ["port"] = port.ToString(),
            ["username"] = WebPaths.PsUser,
            ["private-key"] = key,
            ["host-key"] = $"{(port == 22 ? "127.0.0.1" : $"[127.0.0.1]:{port}")} {pick} {pubs[pick]}",
            ["terminal-type"] = "xterm-256color",
            ["font-name"] = "monospace",
            ["font-size"] = "12",
            ["scrollback"] = "3000",
            ["color-scheme"] = "gray-black",
            ["recording-path"] = WebPaths.RecordingsDir,
            ["create-recording-path"] = "true",
            ["typescript-path"] = WebPaths.RecordingsDir,
            ["create-typescript-path"] = "true",
            ["server-alive-interval"] = "30"
        };
        var t = new GuacTicket { Login = User.Login, Who = Who, Protocol = "ssh", HostId = "powershell", HostTitle = "PowerShell (сервер)", Params = p };
        p["recording-name"] = t.Id + ".guac";
        p["typescript-name"] = t.Id + ".txt";
        Recording(p, t);
        return tickets.Issue(t);
    }

    /// <summary>Учётка для RDP по умолчанию: вошли через AD — свой логин (домен подставится сам).</summary>
    public string RdpDefaultLogin => User.Kind == "ad" ? User.Login : "";

    /// <summary>Домен из настроек AD — подставляется в RDP, если в логине его нет.</summary>
    public string RdpDomain => _store.LoadAuth().AdDomain.Trim();

    /// <summary>
    /// Логин RDP → (пользователь, домен): DOMAIN\user и .\user (локальная учётка хоста) — как написано;
    /// user@domain — домен внутри логина; просто user — домен из настроек AD.
    /// </summary>
    public static (string User, string Domain) SplitRdpLogin(string login, string adDomain)
    {
        login = login.Trim();
        var slash = login.IndexOf('\\');
        if (slash > 0) return (login[(slash + 1)..], login[..slash]);
        if (login.Contains('@')) return (login, "");
        return (login, adDomain);
    }

    /// <summary>Под формой входа: как именно войдём (по мере ввода).</summary>
    public static string RdpLoginPreview(string? login, string adDomain)
    {
        if (string.IsNullOrWhiteSpace(login)) return "";
        var (user, domain) = SplitRdpLogin(login, adDomain);
        if (user.Length == 0) return "";
        if (domain == ".") return $"войдёт как локальная учётка хоста: {user}";
        if (domain.Length > 0) return $"войдёт как {domain}\\{user}";
        return login.Contains('@') ? $"войдёт как {user}" : $"войдёт как {user} — домен в настройках AD не задан";
    }

    /// <summary>
    /// Открыть RDP: право «RDP» на хост; вход — учётка пользователя (DOMAIN\user, user@domain или user — тогда домен из настроек AD).
    /// Пароль живёт только в пропуске (60 с, в памяти) и уходит в guacd; нигде не сохраняется. null — отказ.
    /// </summary>
    public string? OpenRdp(StoredHost h, string login, string password, GuacTickets tickets)
    {
        if (!h.IsWindows) return null;
        if (!AllowedOn(Perm.Rdp, h, "RDP")) return null;
        login = login.Trim();
        if (login.Length == 0 || password.Length == 0) { ShowNotice("Введите учётную запись и пароль."); return null; }
        var (user, domain) = SplitRdpLogin(login, RdpDomain);
        var p = RdpParams(h, user, domain, password);
        var t = new GuacTicket { Login = User.Login, Who = Who, Protocol = "rdp", HostId = h.Id, HostTitle = h.Config.Title, Params = p };
        p["recording-name"] = t.Id + ".guac";
        Recording(p, t);
        _audit.Write(Who, "RDP: вход", $"{h.Config.Title}: учётка {(domain.Length > 0 ? domain + "\\" : "")}{user}");
        return tickets.Issue(t);
    }

    /// <summary>
    /// RDP учёткой из пула. kind — admin или user, у каждого своё право. Пароль в браузер не уходит.
    /// null — отказ (текст уже в Notice).
    /// </summary>
    public string? OpenRdpPool(StoredHost h, GuacTickets tickets, RdpPool pool, string kind)
    {
        if (!h.IsWindows) return null;
        var admin = kind == RdpPool.KindAdmin;
        if (!AllowedOn(admin ? Perm.RdpPoolAdmin : Perm.RdpPoolUser, h, admin ? "RDP: пул админов" : "RDP: пул пользователей")) return null;
        if (RdpDomain.Length == 0) { ShowNotice("В настройках не задан домен AD."); return null; }
        var (sam, password, error) = pool.Take(kind, h.Id, Who);
        if (sam.Length == 0) { ShowNotice(error); return null; }
        var p = RdpParams(h, sam, RdpDomain, password);
        var t = new GuacTicket
        {
            Login = User.Login, Who = Who, Protocol = "rdp", HostId = h.Id, HostTitle = h.Config.Title,
            Params = p, PoolSam = sam
        };
        pool.Bind(sam, t.Id);
        p["recording-name"] = t.Id + ".guac";
        Recording(p, t);
        _audit.Write(Who, admin ? "RDP: пул админов" : "RDP: пул пользователей", $"{h.Config.Title}: учётка {RdpDomain}\\{sam}");
        return tickets.Issue(t);
    }

    private Dictionary<string, string> RdpParams(StoredHost h, string user, string domain, string password) => new()
    {
        ["hostname"] = h.Config.Host,
        ["port"] = (h.Config.Port is <= 0 ? 3389 : h.Config.Port).ToString(),
        ["username"] = user,
        ["password"] = password,
        ["domain"] = domain,
        // NLA: учётка проверяется до сеанса, отказ приходит понятной ошибкой; сертификат RDP в домене обычно самоподписанный
        ["security"] = "nla",
        ["ignore-cert"] = "true",
        ["resize-method"] = "display-update",
        ["disable-audio"] = "true",
        // без GFX (H.264) — обычная графика RDP: проверена с guacamole-common-js 1.5 в браузере
        ["disable-gfx"] = "true",
        ["enable-wallpaper"] = "false",
        ["enable-theming"] = "true",
        ["enable-font-smoothing"] = "true",
        ["recording-path"] = WebPaths.RecordingsDir,
        ["create-recording-path"] = "true"
    };

    /// <summary>
    /// Запись сеанса. Нажатия клавиш — если включено в настройках (пароли, набранные внутри сеанса, тоже попадут).
    /// Буфер недоступен или полон — сеанс идёт без записи (решение владельца 22.11.2026: пускать с тревогой).
    /// </summary>
    private void Recording(Dictionary<string, string> p, GuacTicket t)
    {
        if (RecordingStorage.CannotRecord() is { } why)
        {
            foreach (var k in p.Keys.Where(k => k.StartsWith("recording-", StringComparison.Ordinal) || k.StartsWith("typescript-", StringComparison.Ordinal)
                                             || k is "create-recording-path" or "create-typescript-path").ToList())
                p.Remove(k);
            t.NoRecording = why;
            return;
        }
        if (_store.GetSetting("rec.keys") == "1") p["recording-include-keys"] = "true";
    }

    /// <summary>«Проверить порт» в окне «Хост Windows»: TCP до RDP за 3 с.</summary>
    public async Task<(bool Ok, string Text)> TestRdpPort(StoredHost existing, string host, int port)
    {
        if (!CanTestHost(existing, "хост: проверка порта RDP")) return (false, "Нет права менять этот хост.");
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(host, port, cts.Token);
            return (true, $"Порт {port} открыт.");
        }
        catch (OperationCanceledException) { return (false, $"{host}:{port} не ответил за 3 с."); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Порядок типов ключа хоста, как их выбирает libssh2 в guacd (сначала ECDSA, потом Ed25519, потом RSA).</summary>
    private static readonly string[] Libssh2KeyOrder =
        ["ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", "ssh-ed25519", "ssh-rsa"];

    /// <summary>
    /// Подключиться по SSH, проверить ключ хоста (KnownHostsStore; новый — вопрос в окне) и вход;
    /// вернуть ключ для guacd в формате known_hosts («хост тип base64»): guacd сверит его сам.
    /// guacd принимает одну строку и договаривается о типе ключа по-своему — поэтому берём ключ того типа,
    /// который выберет libssh2, прочитав его по уже проверенному соединению.
    /// </summary>
    private static string ProbeHostKey(LinuxOps.Models.HostConfig cfg)
    {
        string? type = null, key = null;
        var port = cfg.Port <= 0 ? 22 : cfg.Port;
        var who = port == 22 ? cfg.Host : $"[{cfg.Host}]:{port}";
        using var client = new SshClient(SshAuth.Build(cfg, TimeSpan.FromSeconds(60)));
        SshAuth.AttachHostKey(client, cfg);
        client.HostKeyReceived += (_, e) => { type = e.HostKeyName; key = Convert.ToBase64String(e.HostKey); };
        try { client.Connect(); }
        catch (Renci.SshNet.Common.SshConnectionException ex) when (ex.Message.Contains("Key exchange negotiation failed", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ключ хоста не подтверждён — подключение отклонено");
        }
        catch (Renci.SshNet.Common.SshAuthenticationException)
        {
            throw new InvalidOperationException($"сервер не принял учётку {cfg.Username} — проверьте пароль или ключ в Inventory");
        }
        catch (Renci.SshNet.Common.SshOperationTimeoutException)
        {
            throw new InvalidOperationException("хост не ответил вовремя");
        }
        if (type is null || key is null) throw new InvalidOperationException("хост не прислал ключ");
        // алгоритм подписи RSA (rsa-sha2-*) — в known_hosts тип ключа ssh-rsa
        if (type.StartsWith("rsa-sha2-", StringComparison.Ordinal)) type = "ssh-rsa";

        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var cmd = client.RunCommand("cat /etc/ssh/ssh_host_*_key.pub 2>/dev/null");
            foreach (var pub in (cmd.Result ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var f = pub.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length >= 2 && Libssh2KeyOrder.Contains(f[0])) read.TryAdd(f[0], f[1]);
            }
        }
        catch (Renci.SshNet.Common.SshException) { }
        client.Disconnect();
        // прочитанным файлам верим, только если среди них есть проверенный ключ (значит, это ключи этого sshd)
        var keys = read.GetValueOrDefault(type) == key ? read : new Dictionary<string, string> { [type] = key };
        var pick = Libssh2KeyOrder.FirstOrDefault(keys.ContainsKey) ?? type;
        return $"{who} {pick} {keys[pick]}";
    }
}
