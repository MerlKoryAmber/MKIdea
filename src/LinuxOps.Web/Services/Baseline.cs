using System.Text;
using System.Text.Json;

namespace LinuxOps.Web.Services;

/// <summary>Снимок эталона хоста Linux: сбор (bash), разбор и сравнение — чистые функции без SSH.</summary>
public static class Baseline
{
    public const int TimeoutSeconds = 120;

    /// <summary>Начало динамического диапазона портов Linux (ip_local_port_range по умолчанию 32768–60999).</summary>
    public const int DynamicPortFrom = 32768;

    /// <summary>Один bash-скрипт: только чтение. Секции — для разбора в C#.</summary>
    public const string CollectScript = """
echo '===OS==='
if [ -r /etc/os-release ]; then
  # shellcheck disable=SC1091
  . /etc/os-release
  printf 'ID=%s\n' "${ID:-}"
  printf 'VERSION_ID=%s\n' "${VERSION_ID:-}"
else
  echo 'ID='
  echo 'VERSION_ID='
fi
printf 'KERNEL=%s\n' "$(uname -r 2>/dev/null || true)"

echo '===PACKAGES==='
if command -v dpkg-query >/dev/null 2>&1; then
  dpkg-query -W -f='${Package}=${Version}\n' 2>/dev/null || true
elif command -v rpm >/dev/null 2>&1; then
  rpm -qa --qf '%{NAME}=%{EPOCH}:%{VERSION}-%{RELEASE}\n' 2>/dev/null | sed 's/=(none):/=/' || true
elif command -v apk >/dev/null 2>&1; then
  # name-1.2.3-r4 → name=1.2.3-r4
  apk info -v 2>/dev/null | sed -n 's/^\(.*\)-\([0-9].*\)$/\1=\2/p' || true
fi

echo '===USERS==='
getent passwd 2>/dev/null | while IFS=: read -r name _ uid _ _ _ shell; do
  case "$uid" in
    ''|*[!0-9]*) continue ;;
  esac
  if [ "$uid" -eq 0 ] || [ "$uid" -ge 1000 ]; then
    [ "$name" = "nobody" ] && continue
    groups=$(id -nG "$name" 2>/dev/null || true)
    priv=
    case " $groups " in
      *" sudo "*|*" wheel "*|*" admin "*) priv=1 ;;
    esac
    printf '%s|%s|%s|%s\n' "$name" "$uid" "${shell:-}" "$priv"
  fi
done || true

echo '===SUDOERS==='
if [ -r /etc/sudoers ]; then
  hash_one() {
    f=$1
    [ -r "$f" ] || return 0
    if command -v sha256sum >/dev/null 2>&1; then
      h=$(sha256sum "$f" 2>/dev/null | awk '{print $1}')
    elif command -v shasum >/dev/null 2>&1; then
      h=$(shasum -a 256 "$f" 2>/dev/null | awk '{print $1}')
    else
      h=
    fi
    [ -n "$h" ] && printf '%s|%s\n' "$f" "$h"
  }
  hash_one /etc/sudoers
  if [ -d /etc/sudoers.d ]; then
    for f in /etc/sudoers.d/*; do
      [ -f "$f" ] || continue
      hash_one "$f"
    done
  fi
else
  echo UNREAD
fi

echo '===SSH_KEYS==='
getent passwd 2>/dev/null | while IFS=: read -r name _ uid _ _ home _; do
  case "$uid" in
    ''|*[!0-9]*) continue ;;
  esac
  if [ "$uid" -eq 0 ] || [ "$uid" -ge 1000 ]; then
    [ "$name" = "nobody" ] && continue
    ak="$home/.ssh/authorized_keys"
    [ -r "$ak" ] || continue
    if command -v ssh-keygen >/dev/null 2>&1; then
      ssh-keygen -lf "$ak" 2>/dev/null | while IFS= read -r line; do
        [ -z "$line" ] && continue
        # "2048 SHA256:xxx comment (RSA)" или без комментария
        fp=$(printf '%s\n' "$line" | awk '{print $2}')
        comment=$(printf '%s\n' "$line" | sed -E 's/^[0-9]+[[:space:]]+[^[:space:]]+[[:space:]]+//; s/[[:space:]]*\([^)]*\)[[:space:]]*$//')
        [ -z "$fp" ] && continue
        printf '%s|%s|%s\n' "$name" "$fp" "$comment"
      done
    fi
  fi
done || true

echo '===SERVICES==='
if command -v systemctl >/dev/null 2>&1; then
  systemctl list-unit-files --type=service --state=enabled --no-pager --no-legend 2>/dev/null \
    | awk '{print $1}' | grep -E '\.service$' || true
fi

echo '===PORTS==='
if command -v ss >/dev/null 2>&1; then
  ss -ltnupH 2>/dev/null || ss -ltnuH 2>/dev/null || true
fi

echo '===SSHD==='
if command -v sshd >/dev/null 2>&1; then
  sshd -T 2>/dev/null | awk 'BEGIN{IGNORECASE=1} /^(port|permitrootlogin|passwordauthentication|pubkeyauthentication|x11forwarding) /{print tolower($1), $2}' || true
fi
""";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static string ToJson(HostSnapshot s) => JsonSerializer.Serialize(s, JsonOpts);
    public static HostSnapshot? FromJson(string json) => JsonSerializer.Deserialize<HostSnapshot>(json, JsonOpts);

    /// <summary>Разбор вывода CollectScript.</summary>
    public static HostSnapshot Parse(string stdout)
    {
        var snap = new HostSnapshot();
        string? section = null;
        foreach (var raw in stdout.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("===", StringComparison.Ordinal) && line.EndsWith("===", StringComparison.Ordinal))
            {
                section = line.Trim('=');
                continue;
            }
            if (section is null || line.Length == 0) continue;
            switch (section)
            {
                case "OS":
                    if (line.StartsWith("ID=", StringComparison.Ordinal)) snap.OsId = line[3..].Trim();
                    else if (line.StartsWith("VERSION_ID=", StringComparison.Ordinal)) snap.OsVersionId = Unquote(line[11..].Trim());
                    else if (line.StartsWith("KERNEL=", StringComparison.Ordinal)) snap.Kernel = line[7..].Trim();
                    break;
                case "PACKAGES":
                    var eq = line.IndexOf('=');
                    if (eq > 0) snap.Packages[line[..eq]] = line[(eq + 1)..];
                    break;
                case "USERS":
                {
                    var p = line.Split('|');
                    if (p.Length >= 3 && int.TryParse(p[1], out var uid))
                        snap.Users.Add(new SnapshotUser(p[0], uid, p[2], p.Length > 3 && p[3] is "1" or "yes"));
                    break;
                }
                case "SUDOERS":
                    if (line == "UNREAD") { snap.SudoUnread = true; break; }
                    var bar = line.IndexOf('|');
                    if (bar > 0) snap.SudoFiles[line[..bar]] = line[(bar + 1)..];
                    break;
                case "SSH_KEYS":
                {
                    var p = line.Split('|', 3);
                    if (p.Length >= 2 && p[1].Length > 0)
                        snap.Keys.Add(new SnapshotKey(p[0], p[1], p.Length > 2 ? p[2] : ""));
                    break;
                }
                case "SERVICES":
                    snap.Services.Add(line.Trim());
                    break;
                case "PORTS":
                    if (ParseSsLine(line) is { } port) snap.Ports.Add(port);
                    break;
                case "SSHD":
                {
                    var sp = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (sp.Length == 2) snap.Sshd[sp[0].ToLowerInvariant()] = sp[1].ToLowerInvariant();
                    break;
                }
            }
        }
        return snap;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1];
        return s;
    }

    /// <summary>ss -ltnupH: «tcp LISTEN 0 128 0.0.0.0:22 0.0.0.0:* users:(("sshd",pid=1,fd=3))».</summary>
    private static SnapshotPort? ParseSsLine(string line)
    {
        var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5) return null;
        var i = 0;
        var proto = "tcp";
        if (parts[0].Equals("tcp", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("udp", StringComparison.OrdinalIgnoreCase))
        {
            proto = parts[0].ToLowerInvariant();
            i = 1;
        }
        if (i < parts.Length && (parts[i].Equals("LISTEN", StringComparison.OrdinalIgnoreCase)
            || parts[i].Equals("UNCONN", StringComparison.OrdinalIgnoreCase)))
            i++;
        // Recv-Q Send-Q Local Peer [Process…]
        if (parts.Length < i + 4) return null;
        var local = parts[i + 2];
        string addr, port;
        if (local.StartsWith('[') && local.Contains("]:", StringComparison.Ordinal))
        {
            var cut = local.LastIndexOf("]:", StringComparison.Ordinal);
            addr = local[..(cut + 1)];
            port = local[(cut + 2)..];
        }
        else
        {
            var cut = local.LastIndexOf(':');
            if (cut < 0) return null;
            addr = local[..cut];
            port = local[(cut + 1)..];
        }
        if (!int.TryParse(port, out var p)) return null;
        var proc = "";
        var usersAt = line.IndexOf("users:((\"", StringComparison.Ordinal);
        if (usersAt >= 0)
        {
            var start = usersAt + "users:((\"".Length;
            var end = line.IndexOf('"', start);
            if (end > start) proc = line[start..end];
        }
        return new SnapshotPort(proto, addr, p, proc);
    }

    public static CompareResult Compare(HostSnapshot baseline, HostSnapshot host, bool packagesIgnoreVersions)
    {
        var diffs = new List<DiffItem>();
        var distroWarn = !string.Equals(baseline.OsId, host.OsId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(baseline.OsVersionId, host.OsVersionId, StringComparison.OrdinalIgnoreCase);

        // ОС / ядро
        if (!string.Equals(baseline.Kernel, host.Kernel, StringComparison.Ordinal))
            diffs.Add(Diff("ОС", "ядро", baseline.Kernel, host.Kernel, "другое"));
        if (!string.Equals(baseline.OsId, host.OsId, StringComparison.OrdinalIgnoreCase))
            diffs.Add(Diff("ОС", "ID", baseline.OsId, host.OsId, "другое"));
        if (!string.Equals(baseline.OsVersionId, host.OsVersionId, StringComparison.OrdinalIgnoreCase))
            diffs.Add(Diff("ОС", "VERSION_ID", baseline.OsVersionId, host.OsVersionId, "другое"));

        // Пакеты
        var bPkgs = baseline.Packages;
        var hPkgs = host.Packages;
        foreach (var name in bPkgs.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!hPkgs.ContainsKey(name))
                diffs.Add(Diff("Пакеты", name, packagesIgnoreVersions ? "есть" : bPkgs[name], "—", "нет на хосте"));
            else if (!packagesIgnoreVersions && !string.Equals(bPkgs[name], hPkgs[name], StringComparison.Ordinal))
                diffs.Add(Diff("Пакеты", name, bPkgs[name], hPkgs[name], "другое"));
        }
        foreach (var name in hPkgs.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!bPkgs.ContainsKey(name))
                diffs.Add(Diff("Пакеты", name, "—", packagesIgnoreVersions ? "есть" : hPkgs[name], "лишнее на хосте"));
        }

        // Пользователи (по логину)
        var bUsers = baseline.Users.ToDictionary(u => u.Login, StringComparer.Ordinal);
        var hUsers = host.Users.ToDictionary(u => u.Login, StringComparer.Ordinal);
        foreach (var login in bUsers.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!hUsers.TryGetValue(login, out var hu))
            {
                diffs.Add(Diff("Пользователи", login, FmtUser(bUsers[login]), "—", "нет на хосте"));
                continue;
            }
            var bu = bUsers[login];
            if (bu.Uid != hu.Uid || bu.Shell != hu.Shell || bu.Privileged != hu.Privileged)
                diffs.Add(Diff("Пользователи", login, FmtUser(bu), FmtUser(hu), "другое"));
        }
        foreach (var login in hUsers.Keys.OrderBy(x => x, StringComparer.Ordinal))
            if (!bUsers.ContainsKey(login))
                diffs.Add(Diff("Пользователи", login, "—", FmtUser(hUsers[login]), "лишнее на хосте"));

        // Sudoers
        if (baseline.SudoUnread || host.SudoUnread)
        {
            if (baseline.SudoUnread != host.SudoUnread)
                diffs.Add(Diff("Sudo", "доступ", baseline.SudoUnread ? "не прочитано" : "прочитано",
                    host.SudoUnread ? "не прочитано" : "прочитано", "другое"));
        }
        else
        {
            foreach (var path in baseline.SudoFiles.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!host.SudoFiles.TryGetValue(path, out var hh))
                    diffs.Add(Diff("Sudo", path, baseline.SudoFiles[path], "—", "нет на хосте"));
                else if (!string.Equals(baseline.SudoFiles[path], hh, StringComparison.OrdinalIgnoreCase))
                    diffs.Add(Diff("Sudo", path, baseline.SudoFiles[path], hh, "другое"));
            }
            foreach (var path in host.SudoFiles.Keys.OrderBy(x => x, StringComparer.Ordinal))
                if (!baseline.SudoFiles.ContainsKey(path))
                    diffs.Add(Diff("Sudo", path, "—", host.SudoFiles[path], "лишнее на хосте"));
        }

        // SSH-ключи: ключ сравнения — login|fingerprint
        var bKeys = baseline.Keys.Select(k => (Key: k.Login + "|" + k.Fingerprint, k)).ToList();
        var hKeys = host.Keys.Select(k => (Key: k.Login + "|" + k.Fingerprint, k)).ToList();
        var bKeySet = bKeys.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var hKeySet = hKeys.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, k) in bKeys.OrderBy(x => x.Key, StringComparer.Ordinal))
            if (!hKeySet.Contains(key))
                diffs.Add(Diff("SSH-ключи", k.Login, k.Fingerprint + (k.Comment.Length > 0 ? " " + k.Comment : ""), "—", "нет на хосте"));
        foreach (var (key, k) in hKeys.OrderBy(x => x.Key, StringComparer.Ordinal))
            if (!bKeySet.Contains(key))
                diffs.Add(Diff("SSH-ключи", k.Login, "—", k.Fingerprint + (k.Comment.Length > 0 ? " " + k.Comment : ""), "лишнее на хосте"));

        // Службы
        var bSvc = baseline.Services.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hSvc = host.Services.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in bSvc.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            if (!hSvc.Contains(s)) diffs.Add(Diff("Службы", s, "enabled", "—", "нет на хосте"));
        foreach (var s in hSvc.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            if (!bSvc.Contains(s)) diffs.Add(Diff("Службы", s, "—", "enabled", "лишнее на хосте"));

        // Порты — сравниваем proto|port (адрес/процесс — справочно; процесс может быть пуст без sudo)
        // Порты от DynamicPortFrom — случайные (rpc.statd, обратные вызовы NFS, UDP-сокеты squid): после перезапуска другие, не сравниваем
        string PortKey(SnapshotPort p) => p.Proto + "|" + p.Port;
        var bPorts = baseline.Ports.Where(p => p.Port < DynamicPortFrom).GroupBy(PortKey).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var hPorts = host.Ports.Where(p => p.Port < DynamicPortFrom).GroupBy(PortKey).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in bPorts.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!hPorts.ContainsKey(key))
                diffs.Add(Diff("Порты", FmtPort(bPorts[key]), FmtPort(bPorts[key]), "—", "нет на хосте"));
        }
        foreach (var key in hPorts.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!bPorts.ContainsKey(key))
                diffs.Add(Diff("Порты", FmtPort(hPorts[key]), "—", FmtPort(hPorts[key]), "лишнее на хосте"));
        }

        // sshd
        foreach (var name in new[] { "port", "permitrootlogin", "passwordauthentication", "pubkeyauthentication", "x11forwarding" })
        {
            baseline.Sshd.TryGetValue(name, out var bv);
            host.Sshd.TryGetValue(name, out var hv);
            bv ??= "";
            hv ??= "";
            if (!string.Equals(bv, hv, StringComparison.OrdinalIgnoreCase))
                diffs.Add(Diff("sshd", name, bv.Length > 0 ? bv : "—", hv.Length > 0 ? hv : "—",
                    bv.Length == 0 ? "лишнее на хосте" : hv.Length == 0 ? "нет на хосте" : "другое"));
        }

        return new CompareResult(distroWarn, diffs);
    }

    private static string FmtUser(SnapshotUser u)
        => $"uid={u.Uid}, shell={u.Shell}, sudo/wheel/admin={(u.Privileged ? "да" : "нет")}";

    private static string FmtPort(SnapshotPort p)
        => $"{p.Proto} {p.Address}:{p.Port}" + (p.Process.Length > 0 ? $" ({p.Process})" : "");

    private static DiffItem Diff(string section, string what, string onBaseline, string onHost, string kind)
        => new(section, what, onBaseline, onHost, kind);

    /// <summary>CSV: UTF-8 с BOM, «;», значения на =+ -@ — с префиксом '.</summary>
    public static byte[] ToCsv(string baselineName, IEnumerable<HostCompareRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.AppendLine(CsvLine("эталон", "хост", "статус", "раздел", "что", "на эталоне", "на хосте", "вид"));
        foreach (var row in rows)
        {
            if (row.Diffs.Count == 0)
            {
                sb.AppendLine(CsvLine(baselineName, row.HostTitle, row.Error.Length > 0 ? row.Error : "совпадает", "", "", "", "", ""));
                continue;
            }
            foreach (var d in row.Diffs)
                sb.AppendLine(CsvLine(baselineName, row.HostTitle, $"{row.Diffs.Count} расхождений", d.Section, d.What, d.OnBaseline, d.OnHost, d.Kind));
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static string CsvLine(params string[] cells) => string.Join(';', cells.Select(CsvCell));

    private static string CsvCell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && "=+-@".Contains(v[0])) v = "'" + v;
        if (v.Contains('"') || v.Contains(';') || v.Contains('\n') || v.Contains('\r'))
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }
}

public sealed class HostSnapshot
{
    public string OsId { get; set; } = "";
    public string OsVersionId { get; set; } = "";
    public string Kernel { get; set; } = "";
    public Dictionary<string, string> Packages { get; set; } = new(StringComparer.Ordinal);
    public List<SnapshotUser> Users { get; set; } = new();
    public Dictionary<string, string> SudoFiles { get; set; } = new(StringComparer.Ordinal);
    public bool SudoUnread { get; set; }
    public List<SnapshotKey> Keys { get; set; } = new();
    public List<string> Services { get; set; } = new();
    public List<SnapshotPort> Ports { get; set; } = new();
    public Dictionary<string, string> Sshd { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SnapshotUser(string Login, int Uid, string Shell, bool Privileged);
public sealed record SnapshotKey(string Login, string Fingerprint, string Comment);
public sealed record SnapshotPort(string Proto, string Address, int Port, string Process);

public sealed record DiffItem(string Section, string What, string OnBaseline, string OnHost, string Kind);
public sealed record CompareResult(bool DistroWarning, List<DiffItem> Diffs);

/// <summary>Итог сравнения одного хоста с эталоном (для UI и CSV).</summary>
public sealed class HostCompareRow
{
    public string HostTitle { get; init; } = "";
    public string Error { get; init; } = "";
    public bool DistroWarning { get; init; }
    public List<DiffItem> Diffs { get; init; } = new();
    public bool Match => Error.Length == 0 && Diffs.Count == 0;
    public string Summary => Error.Length > 0 ? Error : Match ? "совпадает" : $"{Diffs.Count} расхождений";
}

/// <summary>Запись эталона в базе сервиса.</summary>
public sealed class BaselineRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string SourceHostId { get; set; } = "";
    public string SourceHostTitle { get; set; } = "";
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string Who { get; set; } = "";
    public string SnapshotJson { get; set; } = "";
}
