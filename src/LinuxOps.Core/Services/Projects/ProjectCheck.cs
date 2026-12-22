using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxOps.Models;

namespace LinuxOps.Services.Projects;

/// <summary>
/// Проверка проекта: файлы зависимостей основной ветки репозитория (GitHub или GitLab) и, если указаны, развёртывания на хостах →
/// уязвимости по OSV.dev (NuGet / PyPI / npm), последняя версия в реестре (NuGet, PyPI, npm), базовые образы Docker —
/// поддержка ветки и выпуск новее. С ПК оператора, через его прокси; наружу уходят только имена пакетов и версии.
/// Ответы баз хранятся сутки (тот же кэш, что у сверки «Версий ПО»).
/// </summary>
public static partial class ProjectCheck
{
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(6);
    private const int MaxFiles = 200;

    public static async Task<ProjectReport> Run(ProjectConfig project, RepoAccess access, IReadOnlyList<HostConfig> hosts, Action<string>? progress, CancellationToken ct)
    {
        var report = new ProjectReport { Repo = project.Repo, Key = project.Key, CheckedAt = DateTime.Now };
        var source = access.For(project);

        // ---------- репозиторий ----------
        progress?.Invoke("чтение репозитория");
        var repo = await source.GetRepo(project.Repo, ct);
        report.Branch = repo.DefaultBranch;
        try { report.Commit = (await source.BranchHead(project.Repo, repo.DefaultBranch, ct)).Sha; }
        catch (RepoException) { /* без хэша коммита отчёт всё равно полезен */ }
        var (all, truncated) = await source.Tree(project.Repo, repo.DefaultBranch, ct);
        if (truncated) report.Problems.Add($"{source.Name} отдал не всё дерево репозитория (слишком большое) — часть файлов могла не попасть");
        var manifests = all.Where(DepParsers.IsManifest).OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (manifests.Count > MaxFiles)
        {
            report.Problems.Add($"файлов зависимостей {manifests.Count}, разобраны первые {MaxFiles}");
            manifests = manifests.Take(MaxFiles).ToList();
        }
        report.Files = manifests;

        progress?.Invoke($"файлов зависимостей: {manifests.Count}");
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var gate = new SemaphoreSlim(6))
        {
            var loaded = await Task.WhenAll(manifests.Select(async path =>
            {
                await gate.WaitAsync(ct);
                try { return (path, text: await source.File(project.Repo, repo.DefaultBranch, path, ct), error: ""); }
                catch (Exception ex) when (ex is RepoException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                { return (path, text: "", error: ex.Message); }
                finally { gate.Release(); }
            }));
            foreach (var (path, text, error) in loaded)
                if (error.Length > 0) report.Problems.Add($"{path} не прочитан ({error})");
                else texts[path] = text;
        }
        report.Items.AddRange(DepParsers.ParseAll(texts, report.Problems)
            .GroupBy(i => (i.Eco, i.Name, i.Version, i.Spec, i.Where)).Select(g => g.First()));

        // ---------- развёртывания ----------
        foreach (var d in project.Deploys)
        {
            var host = hosts.FirstOrDefault(h => string.Equals(h.Title, d.Host, StringComparison.OrdinalIgnoreCase))
                       ?? hosts.FirstOrDefault(h => string.Equals(h.Host, d.Host, StringComparison.OrdinalIgnoreCase));
            if (host is null) { report.Problems.Add($"{d.Display}: хоста нет в Inventory"); continue; }
            progress?.Invoke($"развёртывание {d.Display}");
            try
            {
                var (found, note) = await Task.Run(() => ProjectHostScan.Scan(host, d, ct), ct);
                report.Items.AddRange(found);
                if (note.Length > 0) report.Problems.Add($"{d.Display}: {note}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                report.Problems.Add($"{d.Display}: {ex.Message}");
            }
        }

        // прямые зависимости репозитория — по ним и на хосте спрашиваем последнюю версию
        var directNames = report.Items.Where(i => !i.FromHost && i.Direct).Select(i => Key(i.Eco, i.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var i in report.Items.Where(i => i.FromHost)) i.Direct = directNames.Contains(Key(i.Eco, i.Name));

        // ---------- базы ----------
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var ctx = CveCheck.NewSession(cts.Token);
        try
        {
            progress?.Invoke("уязвимости (OSV.dev)");
            await Vulns(report.Items, ctx);
            progress?.Invoke("последние версии в реестрах");
            await Latest(report.Items, ctx);
            progress?.Invoke("базовые образы Docker");
            await Images(report.Items, ctx);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            report.Problems.Add($"не уложились в {Budget.TotalMinutes:0} мин — часть пакетов не сверена");
        }
        foreach (var i in report.Items) Grade(i);
        CrossCheck(report.Items);
        report.Problems.AddRange(ctx.Errors.Distinct());
        report.StaleSince = ctx.Stale.IsEmpty ? null : ctx.Stale.Min();
        report.Items = report.Items
            .OrderBy(i => i.Severity switch { "bad" => 0, "warn" => 1, "ok" => 2, _ => 3 })
            .ThenBy(i => i.FromHost).ThenBy(i => i.Eco == "Docker").ThenBy(i => !i.Direct)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        report.CheckedAt = DateTime.Now;
        return report;
    }

    internal static string Key(string eco, string name) => eco + "|" + (eco == "PyPI" ? DepParsers.PyNorm(name) : name.ToLowerInvariant());

    // ---------- OSV.dev ----------

    private static readonly Dictionary<string, string> OsvEco = new(StringComparer.Ordinal) { ["NuGet"] = "NuGet", ["PyPI"] = "PyPI", ["npm"] = "npm" };

    internal static async Task Vulns(List<DepItem> items, CveCheck.Ctx ctx)
    {
        var groups = items.Where(i => OsvEco.ContainsKey(i.Eco) && i.Version.Length > 0)
            .GroupBy(i => Key(i.Eco, i.Name) + "|" + i.Version).ToList();
        if (groups.Count == 0) return;
        var ids = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var chunk in groups.Chunk(500))
        {
            var sb = new StringBuilder("{\"queries\":[");
            var first = true;
            foreach (var g in chunk)
            {
                var i = g.First();
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"package\":{\"name\":").Append(CveCheck.JsonString(i.Eco == "PyPI" ? DepParsers.PyNorm(i.Name) : i.Name))
                  .Append(",\"ecosystem\":").Append(CveCheck.JsonString(OsvEco[i.Eco])).Append("},\"version\":")
                  .Append(CveCheck.JsonString(i.Version)).Append('}');
            }
            sb.Append("]}");
            var body = sb.ToString();
            var (resp, error) = await CveCheck.Fetch(ctx, "osvb-" + Hash(body), "https://api.osv.dev/v1/querybatch", body);
            if (resp is null)
            {
                ctx.Errors.Add($"OSV.dev недоступна: {error}");
                foreach (var g in chunk) foreach (var i in g) i.Note = Append(i.Note, "уязвимости не проверены: OSV.dev не ответила");
                continue;
            }
            using var doc = JsonDocument.Parse(resp);
            if (!doc.RootElement.TryGetProperty("results", out var results)) continue;
            var k = 0;
            foreach (var res in results.EnumerateArray())
            {
                if (k >= chunk.Length) break;
                var list = new List<string>();
                if (res.TryGetProperty("vulns", out var vs))
                    foreach (var v in vs.EnumerateArray())
                        if (v.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } s) list.Add(s);
                ids[chunk[k].Key] = list;
                k++;
            }
        }

        var allIds = ids.Values.SelectMany(x => x).Distinct(StringComparer.Ordinal).ToList();
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var gate = new SemaphoreSlim(8))
        {
            var got = await Task.WhenAll(allIds.Select(async id =>
            {
                await gate.WaitAsync(ctx.Token);
                try { return (id, r: await CveCheck.Fetch(ctx, "osv-v-" + id, "https://api.osv.dev/v1/vulns/" + Uri.EscapeDataString(id))); }
                finally { gate.Release(); }
            }));
            foreach (var (id, r) in got) if (r.Body is not null) details[id] = r.Body;
            var missed = got.Count(g => g.r.Body is null);
            if (missed > 0) ctx.Errors.Add($"OSV.dev: не получено описаний уязвимостей: {missed}");
        }

        var kev = await CveCheck.KevSet(ctx);
        foreach (var g in groups)
        {
            if (!ids.TryGetValue(g.Key, out var list)) continue;
            var sample = g.First();
            var vulns = new Dictionary<string, DepVuln>(StringComparer.Ordinal);
            foreach (var id in list)
            {
                var v = details.TryGetValue(id, out var body) ? ParseVuln(body, sample, kev) : new DepVuln(id, "", "", 0, "описание не получено", "", false);
                if (v is null) continue;  // отозвана (withdrawn)
                var key = v.Cve.Length > 0 ? v.Cve : v.Id;
                vulns[key] = vulns.TryGetValue(key, out var have) ? Merge(have, v) : v;
            }
            var sorted = vulns.Values.OrderByDescending(v => v.Kev).ThenByDescending(v => SevRank(v)).ThenByDescending(v => v.Score)
                .ThenByDescending(v => v.Cve, StringComparer.Ordinal).ToList();
            var fixTo = sorted.All(v => v.Fixed.Length > 0) && sorted.Count > 0
                ? sorted.Select(v => v.Fixed).Aggregate((a, b) => CompareVer(a, b) >= 0 ? a : b) : "";
            foreach (var i in g) { i.Vulns = sorted; i.FixTo = fixTo; }
        }
    }

    private static DepVuln Merge(DepVuln a, DepVuln b)
    {
        // GHSA и PYSEC об одной CVE: оценка — у кого есть, исправление — большее (надёжнее закроет)
        var best = SevRank(b) > SevRank(a) || SevRank(b) == SevRank(a) && b.Score > a.Score ? b : a;
        var other = ReferenceEquals(best, a) ? b : a;
        var fixedVer = a.Fixed.Length == 0 ? b.Fixed : b.Fixed.Length == 0 ? a.Fixed : CompareVer(a.Fixed, b.Fixed) >= 0 ? a.Fixed : b.Fixed;
        return best with
        {
            Fixed = fixedVer, Kev = a.Kev || b.Kev,
            Summary = best.Summary.Length > 0 ? best.Summary : other.Summary,
            Id = best.Id.StartsWith("GHSA-", StringComparison.Ordinal) || !other.Id.StartsWith("GHSA-", StringComparison.Ordinal) ? best.Id : other.Id
        };
    }

    private static int SevRank(DepVuln v) => v.Severity switch
    {
        "CRITICAL" => 4, "HIGH" => 3, "MODERATE" or "MEDIUM" => 2, "LOW" => 1,
        _ => v.Score >= 9 ? 4 : v.Score >= 7 ? 3 : v.Score >= 4 ? 2 : v.Score > 0 ? 1 : 0
    };

    internal static DepVuln? ParseVuln(string body, DepItem item, HashSet<string> kev)
    {
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return null;
        if (r.TryGetProperty("withdrawn", out var w) && w.ValueKind == JsonValueKind.String) return null;
        var id = S(r, "id");
        // В aliases бывает несколько CVE: новая запись об обходе старого исправления ссылается и на старую CVE
        // (python-jose: CVE-2026-85394 и закрытая в 3.4.0 CVE-2024-33663). Главная — самая свежая, остальные — «также».
        var cves = new List<string>();
        if (id.StartsWith("CVE-", StringComparison.Ordinal)) cves.Add(id);
        if (r.TryGetProperty("aliases", out var al))
            foreach (var a in al.EnumerateArray())
                if (a.GetString() is { } s && s.StartsWith("CVE-", StringComparison.Ordinal) && !cves.Contains(s)) cves.Add(s);
        cves = cves.OrderByDescending(CveOrder).ToList();
        var cve = cves.FirstOrDefault() ?? "";
        var also = string.Join(", ", cves.Skip(1));
        var sev = r.TryGetProperty("database_specific", out var ds) ? S(ds, "severity").ToUpperInvariant() : "";
        double score = 0;
        if (r.TryGetProperty("severity", out var sv))
            foreach (var s in sv.EnumerateArray())
            {
                var vec = S(s, "score");
                if (vec.StartsWith("CVSS:3.", StringComparison.Ordinal) && CveCheck.Cvss3Score(vec) is { } x && x > score) score = x;
            }
        var summary = S(r, "summary");
        if (summary.Length == 0) summary = S(r, "details").Split('\n')[0];
        if (summary.Length > 160) summary = summary[..157] + "…";
        return new DepVuln(id, cve, sev, score, summary.Trim(), FixedFor(r, item), cves.Any(kev.Contains), also);
    }

    /// <summary>CVE-2026-85394 → (2026, 85394) для выбора самой свежей.</summary>
    private static (int, long) CveOrder(string cve)
    {
        var p = cve.Split('-');
        return p.Length == 3 && int.TryParse(p[1], out var y) && long.TryParse(p[2], out var n) ? (y, n) : (0, 0);
    }

    /// <summary>«Исправлено в» для диапазона, куда попадает версия пакета (у одной уязвимости бывает несколько веток).</summary>
    internal static string FixedFor(JsonElement root, DepItem item)
    {
        if (!root.TryGetProperty("affected", out var aff)) return "";
        var want = Key(item.Eco, item.Name);
        var any = "";
        foreach (var a in aff.EnumerateArray())
        {
            if (!a.TryGetProperty("package", out var p) || S(p, "ecosystem") != OsvEco[item.Eco] || Key(item.Eco, S(p, "name")) != want) continue;
            if (!a.TryGetProperty("ranges", out var ranges)) continue;
            foreach (var rg in ranges.EnumerateArray())
            {
                if (S(rg, "type") is "GIT") continue;
                if (!rg.TryGetProperty("events", out var evs)) continue;
                string? intro = null;
                foreach (var ev in evs.EnumerateArray())
                {
                    if (S(ev, "introduced") is { Length: > 0 } i) intro = i;
                    var fx = S(ev, "fixed");
                    if (fx.Length == 0) continue;
                    if (any.Length == 0) any = fx;
                    var inside = (intro is null or "0" || CompareVer(item.Version, intro) >= 0) && CompareVer(item.Version, fx) < 0;
                    if (inside) return fx;
                    intro = null;
                }
            }
        }
        return any;
    }

    // ---------- последние версии ----------

    internal static async Task Latest(List<DepItem> items, CveCheck.Ctx ctx)
    {
        var want = items.Where(i => i.Direct && i.Version.Length > 0 && i.Eco is "NuGet" or "PyPI" or "npm")
            .GroupBy(i => Key(i.Eco, i.Name)).ToList();
        var failed = new System.Collections.Concurrent.ConcurrentBag<(string Eco, string Error)>();
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(want.Select(async g =>
        {
            await gate.WaitAsync(ctx.Token);
            try
            {
                var i = g.First();
                var (latest, all, error) = await LatestOf(i.Eco, i.Name, ctx);
                if (latest is null) { failed.Add((i.Eco, error)); return; }
                foreach (var x in g)
                {
                    if (latest.Length > 0 && CompareVer(latest, x.Version) > 0) x.Latest = latest;
                    // выпуск новее в той же «мажорной» ветке (NuGet отдаёт весь список): 8.0.1 → 8.0.36, когда новейшая уже 11.x
                    if (all is not null && x.Latest.Length > 0 && MajorChanged(x.Version, x.Latest))
                    {
                        var same = all.Where(v => !MajorChanged(x.Version, v) && CompareVer(v, x.Version) > 0)
                            .Aggregate("", (a, b) => a.Length == 0 || CompareVer(b, a) > 0 ? b : a);
                        x.LatestSame = same;
                    }
                }
            }
            finally { gate.Release(); }
        }));
        if (FailedText(failed) is { Length: > 0 } text) ctx.Errors.Add(text);
    }

    /// <summary>Какой реестр, по скольким пакетам и почему: «NuGet — 16: HTTP 403 (api.nuget.org)». Причин несколько — по убыванию, до двух на реестр.</summary>
    internal static string FailedText(IEnumerable<(string Eco, string Error)> failed)
    {
        var list = failed.ToList();
        if (list.Count == 0) return "";
        var parts = list.GroupBy(f => f.Eco).OrderByDescending(g => g.Count()).Select(g =>
        {
            var why = g.GroupBy(f => f.Error.Length > 0 ? f.Error : "нет ответа").OrderByDescending(x => x.Count()).ToList();
            return $"{g.Key} — {g.Count()}: " + string.Join(", ", why.Take(2).Select(x => x.Key)) + (why.Count > 2 ? " и др." : "");
        });
        return $"последняя версия не получена для пакетов: {list.Count} ({string.Join("; ", parts)}) — на поиск уязвимостей не влияет";
    }

    /// <summary>Latest: null — реестр не ответил (почему — Error); "" — пакета нет в реестре или нет стабильных версий.</summary>
    private static async Task<(string? Latest, List<string>? All, string Error)> LatestOf(string eco, string name, CveCheck.Ctx ctx)
    {
        switch (eco)
        {
            case "NuGet":
            {
                var lower = name.ToLowerInvariant();
                var (body, error) = await CveCheck.Fetch(ctx, "nuget-" + lower, $"https://api.nuget.org/v3-flatcontainer/{Uri.EscapeDataString(lower)}/index.json");
                if (body is null) return (null, null, error);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("versions", out var vs)) return ("", null, "");
                var stable = vs.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0 && !v.Contains('-')).ToList();
                return (stable.Aggregate("", (a, b) => a.Length == 0 || CompareVer(b, a) > 0 ? b : a), stable, "");
            }
            case "PyPI":
            {
                var n = DepParsers.PyNorm(name);
                var (body, error) = await CveCheck.Fetch(ctx, "pypi-" + n, $"https://pypi.org/pypi/{Uri.EscapeDataString(n)}/json");
                if (body is null) return (null, null, error);
                using var doc = JsonDocument.Parse(body);
                return (doc.RootElement.TryGetProperty("info", out var info) ? S(info, "version") : "", null, "");
            }
            case "npm":
            {
                var path = name.StartsWith('@') ? "@" + Uri.EscapeDataString(name[1..]) : Uri.EscapeDataString(name);
                var (body, error) = await CveCheck.Fetch(ctx, "npm-" + name.Replace('/', '_'), $"https://registry.npmjs.org/{path}/latest");
                if (body is null) return (null, null, error);
                using var doc = JsonDocument.Parse(body);
                return (S(doc.RootElement, "version"), null, "");
            }
        }
        return ("", null, "");
    }

    // ---------- образы Docker ----------

    private static readonly Dictionary<string, (string Product, string Slug)> ImageProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = ("python", "python"), ["node"] = ("node", "nodejs"), ["nginx"] = ("nginx", "nginx"),
        ["postgres"] = ("postgresql", "postgresql"), ["redis"] = ("redis", "redis"), ["mariadb"] = ("mariadb", "mariadb"),
        ["mysql"] = ("mysql", "mysql"), ["php"] = ("php", "php"), ["httpd"] = ("apache", "apache-http-server"),
        ["mcr.microsoft.com/dotnet/aspnet"] = ("dotnet", "dotnet"), ["mcr.microsoft.com/dotnet/runtime"] = ("dotnet", "dotnet"),
        ["mcr.microsoft.com/dotnet/sdk"] = ("dotnet", "dotnet"), ["alpine"] = ("alpine", "alpine"), ["debian"] = ("debian", "debian"),
        ["ubuntu"] = ("ubuntu", "ubuntu")
    };

    /// <summary>Выпуски Debian в тегах образов (bookworm, bullseye…) — окончание поддержки (LTS включительно).</summary>
    private static readonly Dictionary<string, (string Name, DateTime End)> DebianTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["stretch"] = ("Debian 9", new DateTime(2022, 6, 30)), ["buster"] = ("Debian 10", new DateTime(2024, 6, 30)),
        ["bullseye"] = ("Debian 11", new DateTime(2026, 8, 31)), ["bookworm"] = ("Debian 12", new DateTime(2028, 6, 30)),
        ["trixie"] = ("Debian 13", new DateTime(2030, 6, 30))
    };

    internal static async Task Images(List<DepItem> items, CveCheck.Ctx ctx)
    {
        foreach (var g in items.Where(i => i.Eco == "Docker" && i.Version.Length > 0 && !i.Version.Contains('$')).GroupBy(i => i.Name.ToLowerInvariant()))
        {
            if (g.Key.StartsWith("localhost/", StringComparison.Ordinal))
            {
                foreach (var i in g) { i.StateText = "свой образ проекта — проверяется по его Dockerfile"; i.Note = ""; }
                continue;
            }
            if (!ImageProducts.TryGetValue(g.Key, out var prod))
            {
                foreach (var i in g) i.StateText = "сроки поддержки этого образа неизвестны";
                continue;
            }
            var cycles = await Cycles(prod.Slug, ctx);
            foreach (var i in g) GradeImage(i, prod.Product, cycles);
        }
    }

    internal sealed record Cycle(string Name, string Latest, DateTime? Eol, bool EolKnown);

    private static async Task<List<Cycle>?> Cycles(string slug, CveCheck.Ctx ctx)
    {
        var (body, error) = await CveCheck.Fetch(ctx, "eol-" + slug, $"https://endoflife.date/api/{slug}.json");
        if (body is null) { ctx.Errors.Add($"endoflife.date ({slug}) не ответил: {error}"); return null; }
        var list = new List<Cycle>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var name = S(c, "cycle");
            if (name.Length == 0) continue;
            DateTime? eol = null;
            var known = false;
            if (c.TryGetProperty("eol", out var e))
            {
                if (e.ValueKind == JsonValueKind.String && DateTime.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) { eol = d; known = true; }
                else if (e.ValueKind == JsonValueKind.False) known = true;
                else if (e.ValueKind == JsonValueKind.True) { eol = DateTime.MinValue; known = true; }
            }
            list.Add(new Cycle(name, S(c, "latest"), eol, known));
        }
        return list;
    }

    internal static void GradeImage(DepItem i, string product, List<Cycle>? cycles)
    {
        var m = Regex.Match(i.Version, @"^v?(\d+(?:\.\d+){0,2})");
        var notes = new List<string>();
        foreach (var (tag, deb) in DebianTags)
            if (i.Version.Contains(tag, StringComparison.OrdinalIgnoreCase))
            {
                if (deb.End < DateTime.Today) { i.Severity = "bad"; notes.Add($"основа {deb.Name} ({tag}) без поддержки с {deb.End:dd.MM.yyyy}"); }
                else notes.Add($"основа {deb.Name} ({tag}), поддержка до {deb.End:MM.yyyy}");
            }
        if (!m.Success)
        {
            i.StateText = string.Join("; ", new[] { "версия в теге не указана" }.Concat(notes));
            return;
        }
        var ver = m.Groups[1].Value;
        if (cycles is null || cycles.Count == 0)
        {
            var info = Eol.Lookup(product, ver);
            if (info.Ended) { i.Severity = "bad"; notes.Insert(0, $"ветка {info.Branch} без поддержки с {info.DateText}"); }
            else if (info.Known) notes.Insert(0, info.Date is null ? $"ветка {info.Branch} поддерживается" : $"ветка {info.Branch} поддерживается до {info.DateText}");
            i.StateText = string.Join("; ", notes);
            return;
        }
        // самая длинная ветка, с которой начинается версия: 3.12.4 → «3.12», 24 → «24»
        var cycle = cycles.Where(c => ver == c.Name || ver.StartsWith(c.Name + ".", StringComparison.Ordinal))
            .OrderByDescending(c => c.Name.Length).FirstOrDefault();
        // тег только мажором, а ветки «мажор.минор» (redis:7 → 7.4): тег указывает на новейшую ветку этого мажора
        var floating = false;
        if (cycle is null && !ver.Contains('.'))
        {
            cycle = cycles.FirstOrDefault(c => c.Name.StartsWith(ver + ".", StringComparison.Ordinal));
            floating = cycle is not null;
        }
        var newest = cycles.FirstOrDefault()?.Name ?? "";
        if (cycle is null)
        {
            i.StateText = string.Join("; ", new[] { $"ветка {ver} не найдена в endoflife.date" }.Concat(notes));
            return;
        }
        if (cycle.Eol is { } end && end < DateTime.Today)
        {
            i.Severity = "bad";
            notes.Insert(0, end == DateTime.MinValue ? $"ветка {cycle.Name} без поддержки" : $"ветка {cycle.Name} без поддержки с {end:dd.MM.yyyy}");
        }
        else if (cycle.Eol is { } soon)
        {
            notes.Insert(0, $"ветка {cycle.Name} поддерживается до {soon:dd.MM.yyyy}");
            if (soon < DateTime.Today.AddDays(180) && i.Severity != "bad") i.Severity = "warn";
        }
        else notes.Insert(0, $"ветка {cycle.Name} поддерживается");
        var exact = !floating && ver.Count(c => c == '.') >= cycle.Name.Count(c => c == '.') + 1;
        if (exact && cycle.Latest.Length > 0 && CompareVer(cycle.Latest, ver) > 0)
        {
            i.Latest = cycle.Latest;
            notes.Add($"есть {cycle.Latest}");
            if (i.Severity is "none" or "ok") i.Severity = "warn";
        }
        else if (!exact) notes.Add($"тег ветки: при пересборке берётся последний выпуск {cycle.Name}" + (cycle.Latest.Length > 0 ? $" ({cycle.Latest})" : ""));
        if (newest.Length > 0 && newest != cycle.Name) notes.Add($"новейшая ветка {newest}");
        if (i.Severity == "none") i.Severity = "ok";
        i.StateText = string.Join("; ", notes);
    }

    // ---------- итог строки ----------

    internal static void Grade(DepItem i)
    {
        if (i.Eco == "Docker")
        {
            if (i.StateText.Length == 0) i.StateText = "не проверено";
            return;
        }
        if (i.Version.Length == 0)
        {
            i.Severity = "none";
            i.StateText = "не проверено";
            return;
        }
        var parts = new List<string>();
        if (i.Vulns.Count > 0)
        {
            i.Severity = i.Vulns.Any(v => v.Serious) ? "bad" : "warn";
            var serious = i.Vulns.Count(v => v.Serious);
            parts.Add($"{i.Vulns.Count} уязв." + (serious > 0 ? $" (серьёзных {serious})" : ""));
            parts.Add(i.FixTo.Length > 0 ? $"обновить до {i.FixTo}" : i.Vulns.Any(v => v.Fixed.Length > 0) ? "часть без исправления" : "исправления нет");
        }
        else if (i.Note.Contains("не проверены", StringComparison.Ordinal))
        {
            i.Severity = "none";
            parts.Add("не проверено");
        }
        else
        {
            i.Severity = "ok";
            parts.Add("уязвимостей нет");
        }
        if (i.Latest.Length > 0)
        {
            var major = MajorChanged(i.Version, i.Latest);
            // Microsoft.* / System.*: мажор = версия .NET; новый мажор — это переход проекта на новую .NET, а не «устарел»
            var platform = i.Eco == "NuGet" && major && (i.Name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                                                         || i.Name.StartsWith("System.", StringComparison.OrdinalIgnoreCase));
            i.NextPlatform = platform;
            if (i.LatestSame.Length > 0) parts.Add($"есть {i.LatestSame} в своей ветке");
            if (platform) parts.Add($"новейшая {i.Latest} — для новой версии .NET");
            else parts.Add(major ? $"устарел: есть {i.Latest}" : $"есть {i.Latest}");
            if (major && !platform && i.Severity == "ok") i.Severity = "warn";
        }
        if (i.Range) parts.Add("диапазон — по нижней границе");
        i.StateText = string.Join(" · ", parts);
    }

    /// <summary>
    /// Строка репозитория с диапазоном или без закреплённой версии, а на развёртывании видно, что стоит на самом деле:
    /// показать это в строке репозитория. Уязвима только нижняя граница, а на хосте версия чистая — не «bad», а «warn»:
    /// риск в том, что диапазон допускает уязвимую версию при пересборке.
    /// </summary>
    internal static void CrossCheck(List<DepItem> items)
    {
        var host = items.Where(i => i.FromHost && i.Version.Length > 0).ToLookup(i => Key(i.Eco, i.Name));
        foreach (var i in items.Where(i => !i.FromHost && (i.Range || i.Version.Length == 0) && i.Eco != "Docker"))
        {
            var deployed = host[Key(i.Eco, i.Name)].ToList();
            if (deployed.Count == 0) continue;
            var text = string.Join("; ", deployed.Select(d => $"{d.Where.Split(" · ", 2)[0]}: {d.Version}" + (d.HasVulns ? $" — {d.Vulns.Count} уязв." : " — уязвимостей нет")));
            i.Note = Append(i.Note, "на развёртывании " + text);
            if (i.Severity == "bad" && deployed.All(d => !d.HasVulns))
            {
                i.Severity = "warn";
                i.StateText += " · на развёртывании версия без уязвимостей";
            }
            else if (i.Version.Length == 0 && deployed.Any(d => d.HasVulns)) i.Severity = "bad";
        }
    }

    /// <summary>Сменилась «мажорная» часть: первая, а у 0.x — вторая.</summary>
    internal static bool MajorChanged(string current, string latest)
    {
        static int[] P(string v) => v.Split('.', '-', '+').Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out var n) ? n : -1)
            .TakeWhile(n => n >= 0).ToArray();
        var a = P(current); var b = P(latest);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a[0] != b[0]) return true;
        return a[0] == 0 && a.Length > 1 && b.Length > 1 && a[1] != b[1];
    }

    /// <summary>Сравнение версий по числам; пре-релиз (1.2.0rc1, 1.2.0-beta) младше выпуска.</summary>
    internal static int CompareVer(string a, string b)
    {
        var c = CveCheck.CompareVersions(a, b);
        if (c != 0) return c;
        var pa = IsPre(a); var pb = IsPre(b);
        return pa == pb ? 0 : pa ? -1 : 1;
    }

    private static bool IsPre(string v) => Regex.IsMatch(v, @"(\d)(a|b|rc|dev|alpha|beta|pre|preview)\d*|[-](alpha|beta|rc|pre|preview|dev)", RegexOptions.IgnoreCase);

    private static string Append(string a, string b) => a.Length == 0 ? b : a + "; " + b;

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    private static string S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
