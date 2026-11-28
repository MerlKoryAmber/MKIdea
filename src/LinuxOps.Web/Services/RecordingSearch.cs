using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LinuxOps.Web.Services;

/// <summary>
/// Поиск по тексту терминала SSH-записей: очистка ANSI (как скачивание текста), построчный поиск, позиция в записи по .txt.timing.
/// </summary>
public static partial class RecordingSearch
{
    public const long MaxFileBytes = 20L * 1024 * 1024;
    public const int MaxSessions = 500;
    public static readonly TimeSpan MaxSearchTime = TimeSpan.FromSeconds(60);
    /// <summary>Сдвиг назад: typescript и экранная запись стартуют не синхронно до мс.</summary>
    public const int SkewMs = 2000;

    public sealed record MatchHit(string Line, long RawByteOffset);

    public sealed record FileSearchResult(IReadOnlyList<MatchHit> Hits, int TotalMatches, bool Incomplete, string? IncompleteWhy);

    /// <summary>Очистка typescript для скачивания — то же поведение, что раньше в GuacTunnel.</summary>
    public static string CleanForDownload(string raw)
    {
        var clean = StripAnsi(raw.Replace("\r\n", "\n"));
        return string.Join("\n", clean.Split('\n').Select(Redraw));
    }

    public static string StripAnsi(string s) => AnsiRx().Replace(s, "");

    public static string Redraw(string line)
    {
        if (line.Contains('\r')) line = line[(line.LastIndexOf('\r') + 1)..];
        if (!line.Contains('\b')) return line;
        var sb = new StringBuilder();
        foreach (var ch in line)
            if (ch == '\b') { if (sb.Length > 0) sb.Length--; }
            else sb.Append(ch);
        return sb.ToString();
    }

    /// <summary>
    /// Потоковый поиск подстроки (без учёта регистра) в очищенных строках.
    /// Сырой байтовый сдвиг строки — для расчёта позиции по .txt.timing.
    /// </summary>
    public static FileSearchResult SearchFile(string path, string needle, int keepHits = 3, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(needle)) return new([], 0, false, null);
        var hits = new List<MatchHit>(keepHits);
        var total = 0;
        string? why = null;
        var incomplete = false;

        long length;
        try { length = new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], 0, true, "файл недоступен: " + ex.Message);
        }

        if (length > MaxFileBytes)
        {
            incomplete = true;
            why = $"файл больше {MaxFileBytes / (1024 * 1024)} МБ — просмотрены первые {MaxFileBytes / (1024 * 1024)} МБ";
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var limit = Math.Min(length, MaxFileBytes);
        var buf = new List<byte>(256);
        long filePos = 0, lineStart = 0;

        void Emit()
        {
            ct.ThrowIfCancellationRequested();
            if (buf.Count == 0) { lineStart = filePos; return; }
            var rawLine = Encoding.UTF8.GetString(buf.ToArray());
            buf.Clear();
            if (rawLine.EndsWith('\r')) rawLine = rawLine[..^1];
            var clean = Redraw(StripAnsi(rawLine));
            if (clean.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                total++;
                if (hits.Count < keepHits) hits.Add(new MatchHit(TrimForUi(clean), lineStart));
            }
            lineStart = filePos;
        }

        while (filePos < limit)
        {
            ct.ThrowIfCancellationRequested();
            var b = fs.ReadByte();
            if (b < 0) break;
            filePos++;
            if (b == '\n') Emit();
            else buf.Add((byte)b);
        }
        if (buf.Count > 0) Emit();
        return new(hits, total, incomplete, why);
    }

    /// <summary>
    /// Время в записи (мс) по .txt.timing (формат script: «задержка_сек байты»).
    /// <paramref name="rawByteOffset"/> — смещение байта начала строки в сыром .txt.
    /// Нет файла или не разобрать — null (открывать с начала).
    /// </summary>
    public static long? PositionMs(string? timingPath, long rawByteOffset, int skewMs = SkewMs)
    {
        if (string.IsNullOrEmpty(timingPath) || !File.Exists(timingPath)) return null;
        double elapsed = 0;
        long bytes = 0;
        var any = false;
        try
        {
            foreach (var line in File.ReadLines(timingPath))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var delay)) continue;
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0) continue;
                any = true;
                if (bytes + n > rawByteOffset) break;
                elapsed += delay;
                bytes += n;
                if (bytes >= rawByteOffset) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!any) return null;
        var ms = (long)(elapsed * 1000.0) - skewMs;
        return ms < 0 ? 0 : ms;
    }

    /// <summary>Фрагменты строки для подсветки найденного (экранирование — обычным Razor).</summary>
    public static List<(string Text, bool Hit)> HighlightParts(string line, string needle)
    {
        var parts = new List<(string, bool)>();
        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(line))
        {
            parts.Add((line ?? "", false));
            return parts;
        }
        var cmp = StringComparison.OrdinalIgnoreCase;
        var i = 0;
        while (i < line.Length)
        {
            var at = line.IndexOf(needle, i, cmp);
            if (at < 0)
            {
                parts.Add((line[i..], false));
                break;
            }
            if (at > i) parts.Add((line[i..at], false));
            parts.Add((line.Substring(at, needle.Length), true));
            i = at + needle.Length;
            if (needle.Length == 0) break;
        }
        return parts;
    }

    private static string TrimForUi(string s)
    {
        const int max = 160;
        s = s.Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>Управляющие последовательности терминала: CSI, OSC, прочие ESC и служебные символы (кроме \n, \r, \t, BS).</summary>
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[()][0-9A-Za-z]|\x1B[@-_=>]|[\x00-\x07\x0B\x0C\x0E-\x1A\x1C-\x1F\x7F]")]
    private static partial Regex AnsiRx();
}
