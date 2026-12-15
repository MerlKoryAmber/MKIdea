using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LinuxOps.Services.Projects;

/// <summary>
/// Разбор файлов зависимостей репозитория: .csproj / Directory.Packages.props / packages.lock.json (NuGet),
/// requirements*.txt / pyproject.toml (PyPI), package-lock.json / package.json (npm), Dockerfile и compose (базовые образы).
/// Версия-диапазон («&gt;=», «^», «~=») — проверяется нижняя граница с пометкой Range.
/// </summary>
public static partial class DepParsers
{
    /// <summary>Файл, который умеем разбирать (в т. ч. чтобы не качать лишнее из репозитория).</summary>
    public static bool IsManifest(string path)
    {
        if (Skipped().IsMatch(path)) return false;
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
               || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
               || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)
               || ReqName().IsMatch(name)
               || name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)
               || name.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase)
               || ComposeName().IsMatch(name);
    }

    [GeneratedRegex(@"(^|/)(node_modules|vendor|bin|obj|\.git|\.worktrees|site-packages|dist|build/lib)/", RegexOptions.IgnoreCase)]
    private static partial Regex Skipped();

    [GeneratedRegex(@"^requirements[^/]*\.txt$", RegexOptions.IgnoreCase)]
    private static partial Regex ReqName();

    [GeneratedRegex(@"^(docker-)?compose[^/]*\.ya?ml$", RegexOptions.IgnoreCase)]
    private static partial Regex ComposeName();

    /// <summary>
    /// Разобрать набор файлов одного репозитория. files: путь → текст. Пакеты, которые уже есть в lock-файле той же папки,
    /// из .csproj / package.json не дублируются: lock точнее.
    /// </summary>
    public static List<DepItem> ParseAll(IReadOnlyDictionary<string, string> files, List<string> problems)
    {
        var items = new List<DepItem>();
        var central = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in files.Where(f => FileName(f.Key).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)))
            Try(path, problems, () => { foreach (var (k, v) in ParseCentralVersions(text)) central[k] = v; });

        var npmLockDirs = files.Keys.Where(p => FileName(p).Equals("package-lock.json", StringComparison.OrdinalIgnoreCase)).Select(Dir).ToHashSet();
        var nugetLockDirs = files.Keys.Where(p => FileName(p).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)).Select(Dir).ToHashSet();

        foreach (var (path, text) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var name = FileName(path);
            Try(path, problems, () =>
            {
                if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    if (!nugetLockDirs.Contains(Dir(path))) items.AddRange(ParseCsproj(path, text, central));
                }
                else if (name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)) items.AddRange(ParseNuGetLock(path, text));
                else if (ReqName().IsMatch(name)) items.AddRange(ParseRequirements(path, text));
                else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)) items.AddRange(ParsePyproject(path, text));
                else if (name.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase)) items.AddRange(ParsePackageLock(path, text));
                else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (!npmLockDirs.Contains(Dir(path))) items.AddRange(ParsePackageJson(path, text));
                }
                else if (ComposeName().IsMatch(name)) items.AddRange(ParseCompose(path, text));
                else if (name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase))
                    items.AddRange(ParseDockerfile(path, text));
            });
        }
        return items;
    }

    private static void Try(string path, List<string> problems, Action a)
    {
        try { a(); }
        catch (Exception ex) when (ex is JsonException or System.Xml.XmlException or FormatException or InvalidOperationException)
        {
            problems.Add($"{path} не разобран ({ex.Message.Split('\n')[0]})");
        }
    }

    private static string FileName(string p) => p[(p.LastIndexOf('/') + 1)..];
    private static string Dir(string p) => p.LastIndexOf('/') is var i and >= 0 ? p[..i] : "";

    // ---------- NuGet ----------

    public static Dictionary<string, string> ParseCentralVersions(string xml)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "PackageVersion"))
        {
            var id = (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update") ?? "";
            var v = (string?)e.Attribute("Version") ?? e.Elements().FirstOrDefault(x => x.Name.LocalName == "Version")?.Value ?? "";
            if (id.Length > 0 && v.Length > 0) d[id] = v.Trim();
        }
        return d;
    }

    public static List<DepItem> ParseCsproj(string path, string xml, IReadOnlyDictionary<string, string>? central = null)
    {
        var list = new List<DepItem>();
        foreach (var e in XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "PackageReference"))
        {
            var id = (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update") ?? "";
            if (id.Length == 0) continue;
            var v = ((string?)e.Attribute("Version") ?? (string?)e.Attribute("VersionOverride")
                     ?? e.Elements().FirstOrDefault(x => x.Name.LocalName is "Version" or "VersionOverride")?.Value ?? "").Trim();
            if (v.Length == 0 && central is not null && central.TryGetValue(id, out var cv)) v = cv;
            var dev = ((string?)e.Attribute("PrivateAssets") ?? e.Elements().FirstOrDefault(x => x.Name.LocalName == "PrivateAssets")?.Value ?? "")
                .Equals("all", StringComparison.OrdinalIgnoreCase);
            list.Add(NuGetItem(path, id, v, dev));
        }
        return list;
    }

    private static DepItem NuGetItem(string path, string id, string v, bool dev)
    {
        var item = new DepItem { Eco = "NuGet", Name = id, Where = path, Dev = dev };
        if (v.Length == 0) { item.Note = "версия не указана"; return item; }
        if (v.Contains("$(")) { item.Spec = v; item.Note = "версия задана свойством MSBuild — не раскрыта"; return item; }
        // NuGet: «1.2.3» — минимум (на практике ставится он же), «[1.2.3]» — точно, «[1.0,2.0)» — диапазон
        var m = NuGetRange().Match(v);
        if (m.Success)
        {
            item.Spec = v;
            item.Version = m.Groups[1].Value;
            item.Range = !v.StartsWith('[') || v.Contains(',');
            if (!item.Range) item.Spec = "";
        }
        else if (v.Contains('*')) { item.Spec = v; item.Version = v.Replace(".*", ".0").Replace("*", "0"); item.Range = true; }
        else item.Version = v;
        return item;
    }

    [GeneratedRegex(@"^[\[\(]\s*([0-9][^,\]\)\s]*)")]
    private static partial Regex NuGetRange();

    public static List<DepItem> ParseNuGetLock(string path, string json)
    {
        var map = new Dictionary<string, DepItem>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!doc.RootElement.TryGetProperty("dependencies", out var tfms)) return new();
        foreach (var tfm in tfms.EnumerateObject())
            foreach (var p in tfm.Value.EnumerateObject())
            {
                var type = Str(p.Value, "type");
                if (type == "Project") continue;
                var ver = Str(p.Value, "resolved");
                if (ver.Length == 0) continue;
                var key = p.Name + "@" + ver;
                if (map.ContainsKey(key)) continue;
                map[key] = new DepItem { Eco = "NuGet", Name = p.Name, Version = ver, Where = path, Direct = type == "Direct" };
            }
        return map.Values.ToList();
    }

    // ---------- PyPI ----------

    public static List<DepItem> ParseRequirements(string path, string text)
    {
        var list = new List<DepItem>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var hash = line.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) line = line[..hash].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('-')) continue;   // -r, -e, --index-url
            if (line.Contains("://") || line.StartsWith("git+")) continue;
            if (PyItem(path, line, dev: FileName(path).Contains("dev", StringComparison.OrdinalIgnoreCase)) is { } item) list.Add(item);
        }
        return list;
    }

    /// <summary>«uvicorn[standard]==0.54.0», «fastapi&gt;=0.115.0,&lt;1», «ldap3~=2.9 ; python_version&gt;'3'».</summary>
    internal static DepItem? PyItem(string path, string spec, bool dev = false)
    {
        var s = spec.Split(';', 2)[0].Trim();
        var m = PySpec().Match(s);
        if (!m.Success) return null;
        var name = PyNorm(m.Groups[1].Value);
        var cons = m.Groups[2].Value.Replace(" ", "").Trim('(', ')');
        var item = new DepItem { Eco = "PyPI", Name = name, Where = path, Dev = dev };
        if (cons.Length == 0) { item.Note = "версия не закреплена — проверить можно только по развёртыванию на хосте"; return item; }
        string? exact = null, lower = null;
        foreach (var c in cons.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var cm = PyCons().Match(c);
            if (!cm.Success) continue;
            var op = cm.Groups[1].Value;
            var ver = cm.Groups[2].Value;
            if (op is "==" or "===" && !ver.Contains('*')) exact = ver;
            else if (op is "==" && ver.Contains('*')) lower ??= ver.Replace(".*", ".0");
            else if (op is ">=" or "~=") lower = ver;
            else if (op == ">" ) lower ??= ver;
        }
        if (exact is not null) item.Version = exact;
        else if (lower is not null) { item.Version = lower; item.Range = true; item.Spec = cons; }
        else { item.Spec = cons; item.Note = "только верхняя граница версии — проверить можно по развёртыванию на хосте"; }
        return item;
    }

    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9._-]*)\s*(?:\[[^\]]*\])?\s*(.*)$")]
    private static partial Regex PySpec();

    [GeneratedRegex(@"^(===|==|>=|<=|~=|!=|>|<)(.+)$")]
    private static partial Regex PyCons();

    /// <summary>PEP 503: регистр и «_ .» не различаются.</summary>
    public static string PyNorm(string name) => Regex.Replace(name.Trim(), @"[-_.]+", "-").ToLowerInvariant();

    /// <summary>pyproject.toml: [project] dependencies и optional-dependencies (группа dev/test — как dev), Poetry [tool.poetry.dependencies].</summary>
    public static List<DepItem> ParsePyproject(string path, string text)
    {
        var list = new List<DepItem>();
        string section = "";
        string? arrayKey = null;
        var buf = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = StripTomlComment(raw).Trim();
            if (arrayKey is not null)
            {
                buf.AddRange(TomlStrings(line));
                if (line.Contains(']') && !InsideQuotes(line, line.LastIndexOf(']')))
                {
                    var dev = section == "project.optional-dependencies" && IsDevGroup(arrayKey) || section.Contains("dependency-groups") && IsDevGroup(arrayKey);
                    foreach (var s in buf) if (PyItem(path + GroupSuffix(section, arrayKey), s, dev) is { } it) list.Add(it);
                    arrayKey = null; buf.Clear();
                }
                continue;
            }
            if (line.StartsWith('[') && !line.StartsWith("[[")) { section = line.Trim('[', ']', ' '); continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim().Trim('"');
            var val = line[(eq + 1)..].Trim();
            var isDeps = section == "project" && key == "dependencies" || section is "project.optional-dependencies" or "dependency-groups";
            if (isDeps && val.StartsWith('['))
            {
                buf.AddRange(TomlStrings(val));
                if (val.Contains(']') && !InsideQuotes(val, val.LastIndexOf(']')))
                {
                    var dev = section != "project" && IsDevGroup(key);
                    foreach (var s in buf) if (PyItem(path + GroupSuffix(section, key), s, dev) is { } it) list.Add(it);
                    buf.Clear();
                }
                else arrayKey = key;
                continue;
            }
            // Poetry: name = "^1.2" или name = { version = "^1.2", ... }
            if (section is "tool.poetry.dependencies" or "tool.poetry.dev-dependencies" || section.StartsWith("tool.poetry.group.", StringComparison.Ordinal))
            {
                if (key.Equals("python", StringComparison.OrdinalIgnoreCase)) continue;
                var ver = val.StartsWith('{') ? Regex.Match(val, "version\\s*=\\s*\"([^\"]+)\"").Groups[1].Value : val.Trim('"', '\'');
                var dev = !section.EndsWith(".dependencies", StringComparison.Ordinal) || section.Contains(".group.dev") || section.Contains(".group.test");
                if (section.StartsWith("tool.poetry.group.", StringComparison.Ordinal)) dev = IsDevGroup(section.Split('.')[3]);
                if (PoetryItem(path, key, ver, dev) is { } it) list.Add(it);
            }
        }
        return list;
    }

    private static string GroupSuffix(string section, string key) => section == "project" ? "" : $" [{key}]";

    private static bool IsDevGroup(string g) => g is "dev" or "test" or "tests" or "lint" or "docs" or "typing";

    private static DepItem? PoetryItem(string path, string name, string spec, bool dev)
    {
        if (spec.Length == 0 || spec == "*") return PyItem(path, name, dev);
        var s = spec.Trim();
        if (s.StartsWith('^') || s.StartsWith('~') && !s.StartsWith("~=")) s = ">=" + s.TrimStart('^', '~');
        else if (char.IsDigit(s[0])) s = "==" + s;
        var item = PyItem(path, name + s, dev);
        if (item is not null && item.Range) item.Spec = spec;
        return item;
    }

    private static string StripTomlComment(string line)
    {
        var inQ = false; var q = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQ) { if (c == q) inQ = false; }
            else if (c is '"' or '\'') { inQ = true; q = c; }
            else if (c == '#') return line[..i];
        }
        return line;
    }

    private static bool InsideQuotes(string line, int pos)
    {
        var n = 0;
        for (var i = 0; i < pos; i++) if (line[i] == '"') n++;
        return n % 2 == 1;
    }

    private static IEnumerable<string> TomlStrings(string s) =>
        Regex.Matches(s, "\"([^\"]*)\"|'([^']*)'").Select(m => m.Groups[1].Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : m.Groups[2].Value)
            .Where(x => x.Length > 0);

    // ---------- npm ----------

    /// <summary>package-lock.json v2/v3 (packages) и v1 (dependencies): все пакеты с точными версиями, прямые — из корня.</summary>
    public static List<DepItem> ParsePackageLock(string path, string json)
    {
        var list = new List<DepItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var direct = new HashSet<string>(StringComparer.Ordinal);
        var directDev = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("packages", out var pkgs) && pkgs.ValueKind == JsonValueKind.Object)
        {
            if (pkgs.TryGetProperty("", out var self))
            {
                foreach (var k in new[] { "dependencies", "optionalDependencies", "peerDependencies" })
                    if (self.TryGetProperty(k, out var d) && d.ValueKind == JsonValueKind.Object) foreach (var p in d.EnumerateObject()) direct.Add(p.Name);
                if (self.TryGetProperty("devDependencies", out var dd) && dd.ValueKind == JsonValueKind.Object) foreach (var p in dd.EnumerateObject()) directDev.Add(p.Name);
            }
            foreach (var p in pkgs.EnumerateObject())
            {
                if (p.Name.Length == 0) continue;
                var at = p.Name.LastIndexOf("node_modules/", StringComparison.Ordinal);
                if (at < 0) continue;  // пакет рабочей области (workspace) — свой код
                var name = Str(p.Value, "name") is { Length: > 0 } n ? n : p.Name[(at + "node_modules/".Length)..];
                var ver = Str(p.Value, "version");
                if (ver.Length == 0 || p.Value.TryGetProperty("link", out _)) continue;
                if (!seen.Add(name + "@" + ver)) continue;
                var top = at == 0;
                list.Add(new DepItem
                {
                    Eco = "npm", Name = name, Version = ver, Where = path,
                    Direct = top && (direct.Contains(name) || directDev.Contains(name)),
                    Dev = p.Value.TryGetProperty("dev", out var dv) && dv.ValueKind == JsonValueKind.True
                });
            }
            return list;
        }
        if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
            WalkV1(path, deps, list, seen, top: true);
        return list;
    }

    private static void WalkV1(string path, JsonElement deps, List<DepItem> list, HashSet<string> seen, bool top)
    {
        foreach (var p in deps.EnumerateObject())
        {
            var ver = Str(p.Value, "version");
            if (ver.Length > 0 && char.IsDigit(ver[0]) && seen.Add(p.Name + "@" + ver))
                list.Add(new DepItem
                {
                    Eco = "npm", Name = p.Name, Version = ver, Where = path, Direct = top,
                    Dev = p.Value.TryGetProperty("dev", out var dv) && dv.ValueKind == JsonValueKind.True
                });
            if (p.Value.TryGetProperty("dependencies", out var sub) && sub.ValueKind == JsonValueKind.Object) WalkV1(path, sub, list, seen, false);
        }
    }

    /// <summary>package.json без lock-файла: только прямые, диапазон «^1.2.3» — нижняя граница.</summary>
    public static List<DepItem> ParsePackageJson(string path, string json)
    {
        var list = new List<DepItem>();
        using var doc = JsonDocument.Parse(json);
        foreach (var (key, dev) in new[] { ("dependencies", false), ("devDependencies", true), ("optionalDependencies", false) })
        {
            if (!doc.RootElement.TryGetProperty(key, out var d) || d.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in d.EnumerateObject())
            {
                var spec = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : "";
                var item = new DepItem { Eco = "npm", Name = p.Name, Where = path, Dev = dev };
                var m = NpmLower().Match(spec.Trim());
                if (m.Success)
                {
                    item.Version = NormalizeSemver(m.Groups[2].Value);
                    item.Range = m.Groups[1].Value.Length > 0 || !FullSemver().IsMatch(m.Groups[2].Value);
                    if (item.Range) item.Spec = spec;
                }
                else { item.Spec = spec; item.Note = "версия не закреплена (нет package-lock.json)"; }
                list.Add(item);
            }
        }
        return list;
    }

    [GeneratedRegex(@"^(\^|~|>=|=)?v?(\d+(?:\.(?:\d+|x|\*))*)([-+][0-9A-Za-z.-]+)?(\s|$)")]
    private static partial Regex NpmLower();

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex FullSemver();

    private static string NormalizeSemver(string v)
    {
        var parts = v.Split('.').Select(p => p is "x" or "*" ? "0" : p).ToList();
        while (parts.Count < 3) parts.Add("0");
        return string.Join(".", parts.Take(3));
    }

    // ---------- Docker ----------

    /// <summary>Базовые образы из FROM: стадии, на которые ссылаются по имени, пропускаются; ARG в теге — помечается.</summary>
    public static List<DepItem> ParseDockerfile(string path, string text)
    {
        var list = new List<DepItem>();
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in JoinContinuations(text))
        {
            var line = raw.Trim();
            var am = Regex.Match(line, @"^ARG\s+([A-Za-z_][A-Za-z0-9_]*)=(""?)([^""\s]+)\2", RegexOptions.IgnoreCase);
            if (am.Success) { args[am.Groups[1].Value] = am.Groups[3].Value; continue; }
            var m = Regex.Match(line, @"^FROM\s+(?:--platform=\S+\s+)?(\S+)(?:\s+AS\s+(\S+))?", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var image = Regex.Replace(m.Groups[1].Value, @"\$\{?([A-Za-z_][A-Za-z0-9_]*)\}?", x => args.TryGetValue(x.Groups[1].Value, out var v) ? v : x.Value);
            if (m.Groups[2].Success) stages.Add(m.Groups[2].Value);
            if (stages.Contains(image) && !(m.Groups[2].Success && m.Groups[2].Value.Equals(image, StringComparison.OrdinalIgnoreCase))) continue;
            if (image.Equals("scratch", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(ImageItem(path, image));
        }
        return list;
    }

    private static IEnumerable<string> JoinContinuations(string text)
    {
        var cur = "";
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var l = raw.TrimEnd();
            if (l.EndsWith('\\')) { cur += l[..^1] + " "; continue; }
            yield return cur + l;
            cur = "";
        }
        if (cur.Length > 0) yield return cur;
    }

    /// <summary>compose: «image:» сервисов (postgres:16, redis:7-alpine…).</summary>
    public static List<DepItem> ParseCompose(string path, string text)
    {
        var list = new List<DepItem>();
        foreach (Match m in Regex.Matches(text, @"^\s*image:\s*[""']?([^""'\s#]+)", RegexOptions.Multiline))
        {
            // ${DNS_NGINX_IMAGE:-nginx:1.30-alpine} — берём значение по умолчанию
            var image = Regex.Replace(m.Groups[1].Value, @"\$\{[A-Za-z_][A-Za-z0-9_]*:?-([^}]*)\}", x => x.Groups[1].Value);
            if (image.Contains("${")) { list.Add(new DepItem { Eco = "Docker", Name = image, Where = path, Note = "образ задан переменной — не раскрыт" }); continue; }
            list.Add(ImageItem(path, image));
        }
        return list;
    }

    /// <summary>«docker.io/library/python:3.12-slim@sha256:…» → Name python, Version 3.12-slim.</summary>
    internal static DepItem ImageItem(string path, string image)
    {
        var item = new DepItem { Eco = "Docker", Where = path };
        var digest = "";
        var at = image.IndexOf('@');
        if (at >= 0) { digest = image[(at + 1)..]; image = image[..at]; }
        var slash = image.LastIndexOf('/');
        var colon = image.LastIndexOf(':');
        var tag = colon > slash ? image[(colon + 1)..] : "";
        var repo = colon > slash ? image[..colon] : image;
        foreach (var prefix in new[] { "docker.io/library/", "index.docker.io/library/", "library/", "docker.io/" })
            if (repo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { repo = repo[prefix.Length..]; break; }
        item.Name = repo;
        item.Version = tag;
        if (tag.Contains("${") || tag.Contains('$')) item.Note = "тег задан переменной сборки — не раскрыт";
        else if (tag.Length == 0 || tag == "latest") item.Note = "тег без версии (latest) — образ не закреплён, при каждой сборке может быть другим";
        if (digest.Length > 0) item.Note = (item.Note.Length > 0 ? item.Note + "; " : "") + "закреплён по digest — обновится только правкой Dockerfile";
        return item;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
