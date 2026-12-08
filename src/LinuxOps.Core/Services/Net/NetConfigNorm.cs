using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LinuxOps.Services.Net;

/// <summary>Нормализация конфига перед сравнением: убрать строки, меняющиеся без правки.</summary>
public static class NetConfigNorm
{
    public static string Normalize(string vendor, string body)
    {
        vendor = vendor.Trim().ToLowerInvariant();
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var raw in lines)
        {
            var line = raw;
            if (vendor == "cisco" && DropCisco(line)) continue;
            if (vendor == "f5" && DropF5(line)) continue;
            if (vendor == "checkpoint" && DropCheckpoint(line)) continue;
            kept.Add(line.TrimEnd());
        }
        while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);
        return string.Join('\n', kept) + (kept.Count > 0 ? "\n" : "");
    }

    public static string Hash(string normalized)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool DropCisco(string line)
    {
        if (line.StartsWith("! Last configuration change", StringComparison.OrdinalIgnoreCase)) return true;
        if (line.StartsWith("! NVRAM config last updated", StringComparison.OrdinalIgnoreCase)) return true;
        if (line.StartsWith("ntp clock-period", StringComparison.OrdinalIgnoreCase)) return true;
        if (Regex.IsMatch(line, @"^Current configuration\s*:\s*\d+\s*bytes", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(line, @"^!\s*Time:", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    private static bool DropF5(string line)
    {
        if (Regex.IsMatch(line, @"^\s*#\s*(Configuration|Generated|Synced|Last)", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(line, @"^\s*cli admin-partitions\b", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    private static bool DropCheckpoint(string line)
    {
        if (Regex.IsMatch(line, @"^#\s*(Exported|Generated|Config lock)", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(line, @"^set\s+snmp\s+agent-version", RegexOptions.IgnoreCase)) return false;
        if (Regex.IsMatch(line, @"^#\s*\d{4}-\d{2}-\d{2}", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    /// <summary>Построчный diff двух нормализованных текстов (для UI).</summary>
    public static List<(string Kind, string Text)> Diff(string left, string right)
    {
        var a = left.Replace("\r\n", "\n").Split('\n');
        var b = right.Replace("\r\n", "\n").Split('\n');
        if (a.Length * b.Length > 2_000_000) return CoarseDiff(a, b);
        var n = a.Length; var m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        for (var j = m - 1; j >= 0; j--)
            dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var result = new List<(string, string)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y]) { result.Add(("=", a[x])); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { result.Add(("-", a[x])); x++; }
            else { result.Add(("+", b[y])); y++; }
        }
        while (x < n) { result.Add(("-", a[x])); x++; }
        while (y < m) { result.Add(("+", b[y])); y++; }
        return result;
    }

    /// <summary>
    /// Текст сравнения для человека: сводка и только изменённые строки с <paramref name="context"/> строками вокруг;
    /// пропущенные куски — «…». Весь конфиг с одной «+» в середине никто не прочтёт.
    /// </summary>
    public static string FormatDiff(List<(string Kind, string Text)> diff, int context = 3)
    {
        var plus = diff.Count(d => d.Kind == "+");
        var minus = diff.Count(d => d.Kind == "-");
        if (plus == 0 && minus == 0) return "Различий нет (строки с датой и счётчиками не учитываются).";
        var show = new bool[diff.Count];
        for (var i = 0; i < diff.Count; i++)
        {
            if (diff[i].Kind == "=") continue;
            for (var k = Math.Max(0, i - context); k <= Math.Min(diff.Count - 1, i + context); k++) show[k] = true;
        }
        var sb = new StringBuilder();
        sb.Append("Добавлено строк: ").Append(plus).Append(", удалено: ").Append(minus).AppendLine(".").AppendLine();
        var skipped = false;
        for (var i = 0; i < diff.Count; i++)
        {
            if (!show[i]) { skipped = true; continue; }
            if (skipped && sb.Length > 0) sb.AppendLine("  …");
            skipped = false;
            var prefix = diff[i].Kind switch { "+" => "+ ", "-" => "- ", _ => "  " };
            sb.Append(prefix).AppendLine(diff[i].Text);
        }
        if (skipped) sb.AppendLine("  …");
        return sb.ToString();
    }

    private static List<(string, string)> CoarseDiff(string[] a, string[] b)
    {
        var setA = new HashSet<string>(a);
        var setB = new HashSet<string>(b);
        var r = new List<(string, string)>();
        foreach (var line in a) r.Add(setB.Contains(line) ? ("=", line) : ("-", line));
        foreach (var line in b) if (!setA.Contains(line)) r.Add(("+", line));
        return r;
    }
}
