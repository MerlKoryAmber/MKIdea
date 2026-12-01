using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LinuxOps.Web.Services;

/// <summary>Разбор сертификата из ответа помощника root (check / apply / status).</summary>
public sealed record WebCertInfo(
    string Subject, string Issuer, string NotAfter, int DaysLeft, string Fingerprint,
    IReadOnlyList<string> San, bool HasChain, bool LocalCa, bool KeyMatches);

/// <summary>Ответ помощника сертификата.</summary>
public sealed record WebCertReply(bool Ok, string Message, WebCertInfo? Info);

/// <summary>
/// Сертификат HTTPS nginx из ⚙ (0.7.27). Служба без root кладёт запрос в DataDir/cert/,
/// linuxops-web-cert.path → `linuxops-web cert apply-request`, ответ — /run/linuxops-web-cert/result.
/// Пароль и ключ в журнал и аудит не пишутся; файлы запроса удаляет помощник сразу после чтения.
/// </summary>
public static class WebCert
{
    public const int MaxBytes = 64 * 1024;

    private static string Dir => Path.Combine(WebPaths.DataDir, "cert");
    private const string ResultFile = "/run/linuxops-web-cert/result";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<WebCertReply> StatusAsync(TimeSpan timeout)
        => await RequestAsync("status", kind: null, password: null, pfx: null, crt: null, key: null, timeout);

    public static async Task<WebCertReply> CheckPfxAsync(byte[] pfx, string password, TimeSpan timeout)
        => await RequestAsync("check", "pfx", password, pfx, null, null, timeout);

    public static async Task<WebCertReply> CheckPemAsync(byte[] crt, byte[] key, string? password, TimeSpan timeout)
        => await RequestAsync("check", "pem", password, null, crt, key, timeout);

    public static async Task<WebCertReply> ApplyPfxAsync(byte[] pfx, string password, TimeSpan timeout)
        => await RequestAsync("apply", "pfx", password, pfx, null, null, timeout);

    public static async Task<WebCertReply> ApplyPemAsync(byte[] crt, byte[] key, string? password, TimeSpan timeout)
        => await RequestAsync("apply", "pem", password, null, crt, key, timeout);

    /// <summary>Адрес из URI браузера входит в SAN (DNS или IP)? Без схемы и порта.</summary>
    public static bool HostInSan(string host, IReadOnlyList<string> san)
    {
        if (string.IsNullOrWhiteSpace(host) || san.Count == 0) return false;
        host = host.Trim().TrimEnd('.');
        foreach (var raw in san)
        {
            var s = raw.Trim();
            if (s.StartsWith("DNS:", StringComparison.OrdinalIgnoreCase))
            {
                var name = s[4..].Trim().TrimEnd('.');
                if (name.StartsWith("*.", StringComparison.Ordinal))
                {
                    var suf = name[1..]; // .example.com
                    if (host.EndsWith(suf, StringComparison.OrdinalIgnoreCase)
                        && host.IndexOf('.', StringComparison.Ordinal) == host.Length - suf.Length)
                        return true;
                }
                else if (host.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (s.StartsWith("IP:", StringComparison.OrdinalIgnoreCase))
            {
                if (host.Equals(s[3..].Trim(), StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    private static async Task<WebCertReply> RequestAsync(
        string mode, string? kind, string? password,
        byte[]? pfx, byte[]? crt, byte[]? key, TimeSpan timeout)
    {
        if (OperatingSystem.IsWindows()) return new(false, "Только на сервере Linux.", null);
        if (pfx is { Length: > MaxBytes } || crt is { Length: > MaxBytes } || key is { Length: > MaxBytes })
            return new(false, "Файл больше 64 КБ.", null);

        await Gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Dir);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var obj = new JsonObject { ["id"] = id, ["mode"] = mode };
            if (kind is not null) obj["kind"] = kind;
            if (!string.IsNullOrEmpty(password)) obj["password"] = password;

            // файлы раньше request — path-юнит срабатывает на request
            if (pfx is not null) await WriteFileAsync(Path.Combine(Dir, "file.pfx"), pfx);
            if (crt is not null) await WriteFileAsync(Path.Combine(Dir, "file.crt"), crt);
            if (key is not null) await WriteFileAsync(Path.Combine(Dir, "file.key"), key);

            var tmp = Path.Combine(Dir, "request.tmp");
            await WriteFileAsync(tmp, Encoding.UTF8.GetBytes(obj.ToJsonString()));
            File.Move(tmp, Path.Combine(Dir, "request"), true);

            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(400);
                if (!File.Exists(ResultFile)) continue;
                JsonNode? r;
                try { r = JsonNode.Parse(await File.ReadAllTextAsync(ResultFile)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
                if (r?["id"]?.GetValue<string>() != id) continue;
                var ok = r["ok"]?.GetValue<bool>() == true;
                var msg = r["message"]?.GetValue<string>() ?? "";
                return new(ok, Ru(msg), ParseInfo(r));
            }
            try
            {
                File.Delete(Path.Combine(Dir, "request"));
                File.Delete(Path.Combine(Dir, "file.pfx"));
                File.Delete(Path.Combine(Dir, "file.crt"));
                File.Delete(Path.Combine(Dir, "file.key"));
            }
            catch (IOException) { }
            return new(false, "Помощник не ответил. Проверьте на сервере: systemctl status linuxops-web-cert.path", null);
        }
        finally { Gate.Release(); }
    }

    /// <summary>Сообщения помощника (английские, как в меню сервера) — для экрана по-русски. Неизвестное — как есть.</summary>
    private static string Ru(string msg) => msg switch
    {
        "" or "ok" => "",
        "installed" => "Установлен.",
        "certificate has expired" => "Срок сертификата истёк.",
        "certificate and key do not match" => "Ключ не подходит к сертификату.",
        "cannot open PFX (wrong password?)" => "PFX не открывается — неверный пароль?",
        "no private key in PFX" => "В PFX нет закрытого ключа.",
        "PFX password required" => "Укажите пароль PFX.",
        "not a PEM certificate" => "Файл сертификата — не PEM.",
        "bad certificate in PEM" or "no certificate in PEM" => "В файле нет годного сертификата PEM.",
        "cannot open private key (wrong password?)" => "Ключ не открывается — неверный пароль?",
        "cannot open private key (password required?)" => "Ключ не открывается — может, он с паролем?",
        "file too large (max 64 KiB)" => "Файл больше 64 КБ.",
        "no certificate installed" => "Сертификат не установлен.",
        "bad password" => "Пароль: до 256 печатных символов.",
        _ when msg.StartsWith("nginx", StringComparison.OrdinalIgnoreCase) || msg.Contains("nginx", StringComparison.Ordinal)
            => "nginx не принял сертификат, оставлен прежний: " + msg,
        _ => msg
    };

    private static async Task WriteFileAsync(string path, byte[] bytes)
    {
        await using var fs = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        await fs.WriteAsync(bytes);
    }

    private static WebCertInfo? ParseInfo(JsonNode r)
    {
        var subject = r["subject"]?.GetValue<string>();
        if (subject is null) return null;
        var san = new List<string>();
        if (r["san"] is JsonArray arr)
            foreach (var n in arr)
                if (n?.GetValue<string>() is { Length: > 0 } s) san.Add(s);
        return new(
            subject,
            r["issuer"]?.GetValue<string>() ?? "",
            r["not_after"]?.GetValue<string>() ?? "",
            r["days_left"]?.GetValue<int>() ?? 0,
            r["fingerprint"]?.GetValue<string>() ?? "",
            san,
            r["has_chain"]?.GetValue<bool>() == true,
            r["local_ca"]?.GetValue<bool>() == true,
            r["key_matches"]?.GetValue<bool>() != false);
    }
}
