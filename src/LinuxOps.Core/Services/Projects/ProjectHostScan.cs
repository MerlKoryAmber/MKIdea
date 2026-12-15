using System.Text;
using System.Text.Json;
using LinuxOps.Models;

namespace LinuxOps.Services.Projects;

/// <summary>
/// Что реально стоит у развёрнутого проекта на хосте (по SSH, только чтение): Python — pip list, .NET — *.deps.json,
/// Node — node_modules/.package-lock.json. В контейнере — через docker / podman exec, в папке — прямо на хосте.
/// Так видны вложенные зависимости и версии, заданные в репозитории диапазоном.
/// </summary>
public static class ProjectHostScan
{
    private const string Mark = "@@LO-";

    /// <summary>Контейнеры хоста (имя → образ) для выбора в окне развёртываний.</summary>
    public static List<(string Name, string Image)> Containers(HostConfig host, CancellationToken ct)
    {
        using var ssh = SshRunner.Connect(host);
        var r = ssh.Run("project-containers", """
            R=docker; command -v docker >/dev/null 2>&1 || R=podman
            command -v $R >/dev/null 2>&1 || { echo "нет docker и podman" >&2; exit 3; }
            $R ps --format '{{.Names}}	{{.Image}}'
            """, 60, sudo: UseSudo(host), host: host, cancellationToken: ct);
        if (r.ExitCode != 0) throw new InvalidOperationException(Why(r.StdErr, r.StdOut));
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('\t', 2)).Where(p => p[0].Length > 0)
            .Select(p => (p[0], p.Length > 1 ? p[1] : "")).OrderBy(p => p.Item1, StringComparer.Ordinal).ToList();
    }

    /// <summary>Пакеты развёртывания и пояснение (пусто — всё прочитано).</summary>
    public static (List<DepItem> Items, string Note) Scan(HostConfig host, ProjectDeploy d, CancellationToken ct)
    {
        using var ssh = SshRunner.Connect(host);
        var env = new Dictionary<string, string> { ["LO_TARGET"] = d.Target };
        var r = ssh.Run("project-scan", d.Kind == "path" ? PathScript : ContainerScript, 180, sudo: UseSudo(host), host: host, env: env, cancellationToken: ct);
        if (r.ExitCode != 0 && !r.StdOut.Contains(Mark + "END", StringComparison.Ordinal))
            throw new InvalidOperationException(Why(r.StdErr, r.StdOut));
        var where = $"{host.Title} · {d.Target}";
        return Parse(r.StdOut, where);
    }

    private static bool UseSudo(HostConfig host) => host.UseSudo && !SshRunner.IsRoot(host);

    private static string Why(string err, string @out)
    {
        var t = (err.Length > 0 ? err : @out).Trim();
        if (t.Contains("permission denied", StringComparison.OrdinalIgnoreCase) && t.Contains("docker", StringComparison.OrdinalIgnoreCase))
            return "нет доступа к docker — включите у хоста «sudo» или добавьте пользователя в группу docker";
        if (t.Contains("No such container", StringComparison.OrdinalIgnoreCase) || t.Contains("no container with name", StringComparison.OrdinalIgnoreCase))
            return "контейнер не найден (переименован или остановлен)";
        var first = t.Split('\n')[0];
        return first.Length > 0 ? first : "команда завершилась с ошибкой";
    }

    // Внутри контейнера: pip (python3 -m pip), *.deps.json приложения .NET, node_modules/.package-lock.json. Ничего не ставит.
    private const string InnerScan = """
        echo '@@LO-PIP'
        for P in pip pip3 "python3 -m pip" "python -m pip"; do
          OUT=$($P list --format=json --disable-pip-version-check 2>/dev/null) && [ -n "$OUT" ] && { echo "$OUT"; break; }
        done
        echo
        for f in $(find ${LO_BASE:-/} -maxdepth 4 -name '*.deps.json' -not -path '/proc/*' -not -path '/usr/share/dotnet/*' -not -path '/usr/lib/dotnet/*' 2>/dev/null | head -20); do
          echo "@@LO-DEPS $f"; cat "$f"; echo
        done
        for f in $(find ${LO_BASE:-/} -maxdepth 5 -path '*/node_modules/.package-lock.json' -not -path '/proc/*' -not -path '*/node_modules/*/node_modules/*' -not -path '/usr/lib/node_modules/*' -not -path '/usr/local/lib/node_modules/*' 2>/dev/null | head -5); do
          echo "@@LO-NPM $f"; cat "$f"; echo
        done
        echo '@@LO-END'
        """;

    private static readonly string ContainerScript =
        "R=docker; command -v docker >/dev/null 2>&1 || R=podman\n" +
        "command -v $R >/dev/null 2>&1 || { echo 'на хосте нет docker и podman' >&2; exit 3; }\n" +
        "$R exec -i \"$LO_TARGET\" sh -s <<'LOEOF'\n" + InnerScan + "\nLOEOF\n";

    private static readonly string PathScript =
        "[ -d \"$LO_TARGET\" ] || { echo \"папки $LO_TARGET нет на хосте\" >&2; exit 3; }\n" +
        // выпуски рядом (releases/…) и ссылка current на действующий — смотрим только действующий, иначе старые версии дадут ложные находки
        "[ -d \"$LO_TARGET/current\" ] && LO_TARGET=\"$LO_TARGET/current\"\n" +
        "LO_TARGET=$(cd \"$LO_TARGET\" && pwd -P)\n" +
        "export LO_BASE=\"$LO_TARGET\"\n" +
        "echo '@@LO-PIP'\n" +
        "for P in \"$LO_TARGET/bin/pip\" \"$LO_TARGET/venv/bin/pip\" \"$LO_TARGET/.venv/bin/pip\" \"$LO_TARGET/env/bin/pip\"; do\n" +
        "  [ -x \"$P\" ] && { \"$P\" list --format=json --disable-pip-version-check 2>/dev/null; break; }\n" +
        "done\necho\n" +
        "for f in $(find \"$LO_TARGET\" -maxdepth 4 -name '*.deps.json' 2>/dev/null | head -20); do echo \"@@LO-DEPS $f\"; cat \"$f\"; echo; done\n" +
        "for f in $(find \"$LO_TARGET\" -maxdepth 3 -path '*/node_modules/.package-lock.json' -not -path '*/node_modules/*/node_modules/*' 2>/dev/null | head -5); do echo \"@@LO-NPM $f\"; cat \"$f\"; echo; done\n" +
        "[ -f \"$LO_TARGET/package-lock.json\" ] && { echo \"@@LO-NPM $LO_TARGET/package-lock.json\"; cat \"$LO_TARGET/package-lock.json\"; echo; }\n" +
        "echo '@@LO-END'\n";

    /// <summary>Разбор вывода скрипта: секции @@LO-PIP / @@LO-DEPS путь / @@LO-NPM путь.</summary>
    internal static (List<DepItem> Items, string Note) Parse(string output, string where)
    {
        var items = new List<DepItem>();
        var notes = new List<string>();
        var sections = new List<(string Kind, string Path, StringBuilder Body)>();
        foreach (var line in output.Replace("\r", "").Split('\n'))
        {
            if (line.StartsWith(Mark, StringComparison.Ordinal))
            {
                var head = line[Mark.Length..];
                var sp = head.IndexOf(' ');
                sections.Add((sp < 0 ? head : head[..sp], sp < 0 ? "" : head[(sp + 1)..].Trim(), new StringBuilder()));
                continue;
            }
            if (sections.Count > 0) sections[^1].Body.AppendLine(line);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, path, body) in sections)
        {
            var text = body.ToString().Trim();
            if (text.Length == 0) continue;
            try
            {
                var found = kind switch
                {
                    "PIP" => ParsePip(text, where),
                    "DEPS" => ParseDeps(text, FileWhere(where, path)),
                    "NPM" => DepParsers.ParsePackageLock(FileWhere(where, path), text),
                    _ => new List<DepItem>()
                };
                foreach (var i in found)
                {
                    i.FromHost = true;
                    i.Direct = false;
                    if (i.Eco == "npm") i.Where = FileWhere(where, path);
                    if (seen.Add(i.Eco + "|" + i.Name.ToLowerInvariant() + "|" + i.Version)) items.Add(i);
                }
            }
            catch (JsonException ex) { notes.Add($"{(path.Length > 0 ? path : kind)} не разобран ({ex.Message.Split('\n')[0]})"); }
        }
        if (items.Count == 0 && notes.Count == 0) notes.Add("пакетов Python / .NET / Node не найдено");
        return (items, string.Join("; ", notes));
    }

    /// <summary>«stand · /opt/app» + файл «/opt/app/current/App.deps.json» → «stand · /opt/app/current/App.deps.json».</summary>
    private static string FileWhere(string where, string path)
    {
        var host = where.Split(" · ", 2)[0];
        return path.Length > 0 ? host + " · " + path : where;
    }

    private static List<DepItem> ParsePip(string json, string where)
    {
        var list = new List<DepItem>();
        // до JSON pip может напечатать предупреждения — берём с первой «[»
        var at = json.IndexOf('[');
        if (at < 0) return list;
        using var doc = JsonDocument.Parse(json[at..]);
        foreach (var p in doc.RootElement.EnumerateArray())
        {
            var name = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var ver = p.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            if (name.Length > 0 && ver.Length > 0)
                list.Add(new DepItem { Eco = "PyPI", Name = DepParsers.PyNorm(name), Version = ver, Where = where });
        }
        return list;
    }

    /// <summary>*.deps.json приложения .NET: пакеты NuGet из targets (type = package).</summary>
    private static List<DepItem> ParseDeps(string json, string where)
    {
        var list = new List<DepItem>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("libraries", out var libs)) return list;
        foreach (var l in libs.EnumerateObject())
        {
            if (!l.Value.TryGetProperty("type", out var t) || t.GetString() != "package") continue;
            var slash = l.Name.IndexOf('/');
            if (slash <= 0) continue;
            var name = l.Name[..slash];
            if (name.StartsWith("runtimepack.", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new DepItem { Eco = "NuGet", Name = name, Version = l.Name[(slash + 1)..], Where = where });
        }
        return list;
    }
}
