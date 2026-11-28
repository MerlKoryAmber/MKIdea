using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace LinuxOps.Web.Services;

/// <summary>
/// Белый список адресов браузера (⚙): домены (с <c>*.</c> для поддоменов), IP и подсети — по строке.
/// Пустой список — браузер выключен. Проверка стартового URL на сервере до запуска контейнера.
/// </summary>
public static class BrowserAllowlist
{
    public const string Key = "browser.allowlist";
    public const string ClipboardKey = "browser.clipboard";
    public const string FavoritesKey = "browser.favorites";

    /// <summary>Избранные адреса — выпадающий список во вкладке (по строке).</summary>
    public static IReadOnlyList<string> Favorites(WebStore store) => ParseLines(store.GetSetting(FavoritesKey) ?? "");

    /// <summary>both | paste | off — по умолчанию both.</summary>
    public static string Clipboard(WebStore store)
    {
        var v = store.GetSetting(ClipboardKey) ?? "";
        return v is "paste" or "off" ? v : "both";
    }

    public static string ClipboardText(string v) => v switch
    {
        "paste" => "только вставка с ПК",
        "off" => "выключен",
        _ => "в обе стороны"
    };

    public static IReadOnlyList<string> Lines(WebStore store) =>
        ParseLines(store.GetSetting(Key) ?? "");

    public static IReadOnlyList<string> ParseLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Нормализовать и проверить строки настроек. null — ок, иначе текст ошибки.</summary>
    public static string? Validate(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Length > 253) return $"Слишком длинная строка: {line[..40]}…";
            if (TryParseCidr(line, out var net, out var prefix))
            {
                if (net.AddressFamily != AddressFamily.InterNetwork) return $"Подсети IPv6 не поддерживаются: {line} — укажите адреса.";
                continue;
            }
            if (TryParseIp(line, out _)) continue;
            if (IsDomainRule(line)) continue;
            return $"Непонятная строка: {line}";
        }
        return null;
    }

    /// <summary>Проверить URL против списка. ok — разрешён; иначе причина отказа.</summary>
    public static (bool Ok, string Why) Check(string url, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return (false, "Белый список пуст — задайте адреса в ⚙ → «Браузер».");
        if (!TryParseUrl(url, out var uri, out var why)) return (false, why);
        if (uri.Scheme is not ("http" or "https")) return (false, "Только http и https.");
        var host = uri.IdnHost;
        if (host.Length == 0) return (false, "Нет имени хоста.");

        if (IPAddress.TryParse(host, out var ip))
        {
            foreach (var line in lines)
            {
                if (TryParseIp(line, out var one) && one.Equals(ip)) return (true, "");
                if (TryParseCidr(line, out var net, out var prefix) && IpInCidr(ip, net, prefix)) return (true, "");
            }
            return (false, $"Адрес {host} не в белом списке.");
        }

        foreach (var line in lines)
        {
            if (!IsDomainRule(line)) continue;
            if (HostMatches(host, line)) return (true, "");
        }
        return (false, $"Домен {host} не в белом списке.");
    }

    /// <summary>Нормализовать ввод пользователя в абсолютный URL (схема по умолчанию — https).</summary>
    public static string NormalizeUrl(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return "";
        if (!Regex.IsMatch(input, @"^[a-zA-Z][a-zA-Z0-9+.-]*:"))
            input = "https://" + input;
        return input;
    }

    public static bool TryParseUrl(string input, out Uri uri, out string why)
    {
        uri = null!;
        why = "";
        var s = NormalizeUrl(input);
        if (s.Length == 0) { why = "Введите адрес."; return false; }
        if (!Uri.TryCreate(s, UriKind.Absolute, out uri!) || string.IsNullOrEmpty(uri.Host))
        { why = "Некорректный адрес."; return false; }
        return true;
    }

    /// <summary>
    /// PAC-скрипт для Chromium (политика ProxySettings): из белого списка — напрямую, остальное — на мёртвый прокси
    /// (страница не откроется). URLBlocklist «*» не годится: Chromium с ним зависает на части страниц.
    /// Подсети — isInNet (только для IP-адресов, без DNS), домены — точное имя или «*.» с поддоменами.
    /// </summary>
    public static string PacScript(IReadOnlyList<string> lines)
    {
        var conds = new List<string>();
        foreach (var line in lines)
        {
            if (TryParseCidr(line, out var net, out var prefix))
            {
                if (net.AddressFamily != AddressFamily.InterNetwork) continue; // IPv6-подсети PAC не проверяет
                var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                var m = new IPAddress(new[] { (byte)(mask >> 24), (byte)(mask >> 16), (byte)(mask >> 8), (byte)mask });
                conds.Add($"(ip4 && isInNet(h, \"{net}\", \"{m}\"))");
                continue;
            }
            if (TryParseIp(line, out var ip)) { conds.Add($"h == \"{ip.ToString().ToLowerInvariant()}\""); continue; }
            if (!IsDomainRule(line)) continue;
            var d = line.Trim().TrimEnd('.').ToLowerInvariant();
            conds.Add(d.StartsWith("*.", StringComparison.Ordinal)
                ? $"(h == \"{d[2..]}\" || dnsDomainIs(h, \"{d[1..]}\"))"
                : $"h == \"{d}\"");
        }
        var any = conds.Count == 0 ? "false" : string.Join(" ||\n    ", conds);
        return "function FindProxyForURL(url, host) {\n" +
               @"  var h = host.toLowerCase().replace(/^\[|\]$/g, """");" + "\n" +
               @"  var ip4 = /^\d+\.\d+\.\d+\.\d+$/.test(h);" + "\n" +
               $"  if ({any}) return \"DIRECT\";\n" +
               "  return \"PROXY 127.0.0.1:9\";\n}\n";
    }

    public static bool IsDomainRule(string line)
    {
        if (line.Contains('/') || line.Contains(':') && !line.StartsWith("*.")) return false;
        if (TryParseIp(line, out _) || TryParseCidr(line, out _, out _)) return false;
        var d = line.StartsWith("*.", StringComparison.Ordinal) ? line[2..] : line;
        if (d.Length is 0 or > 253) return false;
        // простая проверка имени: метки a-z0-9-, точка; допускается одиночный «localhost»
        return Regex.IsMatch(d, @"^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)*[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$")
               || d.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HostMatches(string host, string rule)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        rule = rule.Trim().TrimEnd('.').ToLowerInvariant();
        if (rule.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = rule[1..]; // .example.com
            var bare = rule[2..];
            return host == bare || host.EndsWith(suffix, StringComparison.Ordinal);
        }
        // без *. — только точное имя (поддомены — отдельной строкой *.domain)
        return host == rule;
    }

    public static bool TryParseIp(string s, out IPAddress ip) =>
        IPAddress.TryParse(s.Trim(), out ip!) && (ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6);

    public static bool TryParseCidr(string s, out IPAddress net, out int prefix)
    {
        net = null!;
        prefix = 0;
        var i = s.IndexOf('/');
        if (i <= 0) return false;
        if (!IPAddress.TryParse(s[..i].Trim(), out net!)) return false;
        if (!int.TryParse(s[(i + 1)..].Trim(), out prefix)) return false;
        var max = net.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        return prefix is >= 0 && prefix <= max;
    }

    public static bool IpInCidr(IPAddress ip, IPAddress net, int prefix)
    {
        if (ip.AddressFamily != net.AddressFamily) return false;
        var a = ip.GetAddressBytes();
        var b = net.GetAddressBytes();
        var full = prefix / 8;
        var rem = prefix % 8;
        for (var i = 0; i < full; i++) if (a[i] != b[i]) return false;
        if (rem == 0) return true;
        var mask = (byte)(0xFF << (8 - rem));
        return (a[full] & mask) == (b[full] & mask);
    }
}
