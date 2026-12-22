using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxOps.Services;

/// <summary>
/// Записи NVD, которые ещё не разобраны (Awaiting Analysis, Deferred…): к версиям (CPE) они не привязаны, и поиск по версии
/// их не отдаёт — CVE-2026-143945 в Node.js 26 (9.8) не находилась. Диапазон уязвимых версий от разработчика в записи уже
/// есть (affected) — ищем по названию продукта за последние ~8 месяцев и сверяем версию с ним. Только сборки разработчика
/// (сверка по NVD): у пакетов дистрибутивов свои базы. Второй проход — после основной сверки: не хватило времени или связи — основной итог цел.
/// </summary>
public static partial class CveCheck
{
    private sealed record PendingProduct(string Keyword, string[] Vendors, string[] Products, bool MajorBranches = false);

    /// <summary>Слова для поиска в описании и точные имена продукта в affected (у чужих «nginx-ui», «node-tar» — другие).</summary>
    private static readonly Dictionary<string, PendingProduct> PendingProducts = new(StringComparer.Ordinal)
    {
        ["node"] = new("Node.js", new[] { "nodejs", "node.js" }, new[] { "node", "node.js" }, MajorBranches: true),
        ["nginx"] = new("nginx", new[] { "f5", "nginx" }, new[] { "nginx open source", "nginx" }),
        ["apache"] = new("Apache HTTP Server", new[] { "apache software foundation", "apache" }, new[] { "apache http server" }),
        ["php"] = new("PHP", new[] { "php group", "php" }, new[] { "php" }),
        ["openssl"] = new("OpenSSL", new[] { "openssl" }, new[] { "openssl" }),
        ["openssh"] = new("OpenSSH", new[] { "openbsd", "openssh" }, new[] { "openssh" }),
        ["postgresql"] = new("PostgreSQL", new[] { "n/a", "postgresql" }, new[] { "postgresql" }, MajorBranches: true),
        ["mariadb"] = new("MariaDB", new[] { "mariadb", "mariadb foundation" }, new[] { "mariadb", "mariadb server", "server" }),
        ["redis"] = new("Redis", new[] { "redis" }, new[] { "redis" }),
        ["python"] = new("Python", new[] { "python software foundation", "python" }, new[] { "cpython", "python" })
    };

    /// <summary>
    /// NVD принимает период не длиннее 120 дней. Свежий — раз в сутки; прошлый — раз в неделю и с запасом внахлёст:
    /// пока его ответ лежит в кэше, между периодами не появляется дыра.
    /// </summary>
    private static readonly (string Key, int FromDays, int ToDays, TimeSpan Ttl)[] PendingWindows =
    {
        ("new", 119, 0, TimeSpan.FromHours(24)),
        ("prev", 229, 110, TimeSpan.FromDays(7))
    };

    private static async Task Pending(List<(VersionItem Item, PlanInfo Plan)> rows, HashSet<string> kev, Ctx ctx)
    {
        foreach (var g in rows.Where(r => r.Plan.Kind == "nvd" && PendingProducts.ContainsKey(r.Plan.Product)).GroupBy(r => r.Plan.Product))
        {
            var pp = PendingProducts[g.Key];
            // версия → незакрытые CVE
            var open = g.Select(r => PlainVersion(r.Plan)).Distinct().ToDictionary(v => v, _ => new List<(string Id, double Score, bool Net, string Title, string Fix, Evr FixEvr)>());
            foreach (var w in PendingWindows)
            {
                for (var start = 0; ;)
                {
                    var now = DateTime.UtcNow;
                    string D(int days) => Uri.EscapeDataString(now.AddDays(-days).ToString("yyyy-MM-dd'T'HH:mm:ss.000", CultureInfo.InvariantCulture));
                    var url = $"https://services.nvd.nist.gov/rest/json/cves/2.0?keywordSearch={Uri.EscapeDataString(pp.Keyword)}&pubStartDate={D(w.FromDays)}&pubEndDate={D(w.ToDays)}&resultsPerPage=2000&startIndex={start}";
                    // по одному: хосты проверяются параллельно, и второй возьмёт из кэша то, что уже скачал первый
                    Fetched f;
                    await PendingGate.WaitAsync(ctx.Token);
                    try { f = await Get($"nvd-pending-{g.Key}-{w.Key}-{start}", url, ctx, nvd: true, ttl: w.Ttl); }
                    finally { PendingGate.Release(); }
                    if (f.Body is null) { ctx.Errors.Add($"{PendingName}: {pp.Keyword} — {f.Error}"); break; }
                    using var doc = JsonDocument.Parse(f.Body);
                    if (!Prop(doc.RootElement, "vulnerabilities", out var vs)) break;
                    var count = 0;
                    foreach (var v in Arr(vs))
                    {
                        count++;
                        if (!Prop(v, "cve", out var c) || !IsPending(c)) continue;
                        var id = Str(c, "id");
                        foreach (var (version, list) in open)
                        {
                            if (list.Any(o => o.Id == id) || AffectedFix(c, g.Key, version) is not { } fix) continue;
                            var (score, net) = NvdScore(c);
                            var title = "";
                            if (Prop(c, "descriptions", out var ds))
                                foreach (var d in Arr(ds))
                                    if (Str(d, "lang") == "en") { title = Trim(Str(d, "value")); break; }
                            list.Add((id, score, net, title, (fix.Length > 0 ? fix : "исправления нет") + " · по данным разработчика", default));
                        }
                    }
                    var total = Prop(doc.RootElement, "totalResults", out var t) && t.TryGetInt32(out var n) ? n : 0;
                    start += count;
                    if (count == 0 || start >= total) break;
                }
            }
            foreach (var (version, list) in open)
            {
                if (list.Count == 0) continue;
                var (hits, _) = await Rank(list, kev, ctx);
                if (hits.Count == 0) continue;
                foreach (var (item, _) in g.Where(r => PlainVersion(r.Plan) == version))
                {
                    // то же понижение по доступности из сети, что и в основной сверке
                    var more = hits.Where(h => item.Cves.All(c => c.Id != h.Id))
                        .Select(h => h with { Level = h.Level == "now" && !h.Kev && item.NotExposed ? "plan" : h.Level });
                    var all = Sort(item.Cves.Concat(more));
                    item.SetCve(all.Any(h => h.Level == "now") ? "now" : "plan", all, item.CveNote);
                }
            }
        }
    }

    private static readonly SemaphoreSlim PendingGate = new(1);
    private const string PendingName = "записи NVD без разбора не проверены";

    private static string PlainVersion(PlanInfo p) => CpeUnescapeVersion(p.Version.Split(':')[0]);

    /// <summary>Запись не разобрана: привязки к версиям (configurations) нет, и она не отозвана.</summary>
    private static bool IsPending(JsonElement c) =>
        c.ValueKind == JsonValueKind.Object && Str(c, "id").Length > 0 && Str(c, "vulnStatus") != "Rejected"
        && !(Prop(c, "configurations", out var cfg) && Arr(cfg).Any());

    /// <summary>
    /// Версия уязвима по данным разработчика (affected записи CVE)? null — нет или неизвестно; иначе — где исправлено:
    /// «исправлено в 26.15.1», «исправлено после 24.22.0», пусто — исправления нет.
    /// </summary>
    public static string? AffectedFix(JsonElement cve, string product, string version)
    {
        if (!PendingProducts.TryGetValue(product, out var pp) || version.Length == 0 || !Prop(cve, "affected", out var sources)) return null;
        foreach (var src in Arr(sources))
        {
            if (!Prop(src, "affectedData", out var data)) continue;
            foreach (var a in Arr(data))
            {
                if (!pp.Vendors.Contains(Str(a, "vendor").Trim().ToLowerInvariant()) || !pp.Products.Contains(Str(a, "product").Trim().ToLowerInvariant())) continue;
                if (OtherPlatform(a) || !Prop(a, "versions", out var vs)) continue;
                if (Match(Arr(vs).SelectMany(Ranges).ToList(), version, pp.MajorBranches) is { } fix) return fix;
            }
        }
        return null;
    }

    /// <summary>Только Windows / macOS — не наши сборки.</summary>
    private static bool OtherPlatform(JsonElement a)
    {
        if (!Prop(a, "platforms", out var ps)) return false;
        var list = Arr(ps).Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!.ToLowerInvariant()).ToList();
        return list.Count > 0 && list.All(p => p.Contains("windows") || p.Contains("macos") || p.Contains("os x"));
    }

    /// <summary>Диапазон: From включительно; To — null, если верхней границы нет; Exact — названа одна версия.</summary>
    private sealed record Range(bool Affected, string From, string? To, bool Inclusive, bool Exact);

    private static IEnumerable<Range> Ranges(JsonElement v)
    {
        var status = Str(v, "status");
        if (status is not ("affected" or "unaffected")) yield break;
        var bad = status == "affected";
        var from = Str(v, "version").Trim();
        // GitHub: «>= 10.11.1, < 10.11.19»
        if (from.IndexOfAny(new[] { '<', '>', '=' }) >= 0)
        {
            string lo = "0";
            string? hi = null;
            var incl = false;
            foreach (Match m in Constraint().Matches(from))
            {
                var ver = m.Groups[2].Value;
                switch (m.Groups[1].Value)
                {
                    case ">=" or ">": lo = ver; break;
                    case "<": hi = ver; break;
                    case "<=": hi = ver; incl = true; break;
                    case "=": lo = ver; hi = ver; incl = true; break;
                }
            }
            yield return new Range(bad, lo, hi, incl, false);
            yield break;
        }
        var less = Str(v, "lessThan").Trim();
        var lessEq = Str(v, "lessThanOrEqual").Trim();
        if (from.Length == 0 || !char.IsDigit(from[0])) from = "0"; // «n/a», «unspecified»
        if (less.Length == 0 && lessEq.Length == 0)
        {
            if (from != "0") yield return new Range(bad, from, from, true, true);
            yield break;
        }
        var to = less.Length > 0 ? less : lessEq;
        // «*» и «18.*» — верхней границы нет
        yield return new Range(bad, from, to.Contains('*') ? null : to, less.Length == 0, false);
    }

    [GeneratedRegex(@"(>=|<=|>|<|=)\s*v?([0-9][0-9A-Za-z.\-]*)")]
    private static partial Regex Constraint();

    private static string? Match(List<Range> ranges, string version, bool majorBranches)
    {
        string Branch(string v) => string.Join('.', v.Split('.').Take(majorBranches ? 1 : 2));
        bool Below(Range r) => r.To is null || Rpm.VerCmp(version, r.To) is var c && (r.Inclusive ? c <= 0 : c < 0);

        // «8.2.9 — не затронута» у Redis значит «в ветке 8.2 исправлено в 8.2.9»: всё, что новее в той же ветке, — тоже
        foreach (var r in ranges.Where(r => !r.Affected))
            if (r.Exact ? Branch(r.From) == Branch(version) && Rpm.VerCmp(version, r.From) >= 0
                        : Rpm.VerCmp(version, r.From) >= 0 && Below(r)) return null;

        var bounded = ranges.Where(r => r.Affected && r.To is not null).ToList();
        foreach (var r in bounded)
        {
            // Node.js: «24.22.0 … ≤ 24.22.0» — названа последняя уязвимая версия ветки, а не единственная
            var lastOfBranch = majorBranches && !r.Exact && r.Inclusive && r.From == r.To;
            var from = lastOfBranch ? Branch(r.From) : r.From;
            if (Rpm.VerCmp(version, from) < 0 || !Below(r)) continue;
            var fixedIn = ranges.Where(x => x is { Affected: false, Exact: true } && Branch(x.From) == Branch(version)).Select(x => x.From).FirstOrDefault();
            return fixedIn is not null ? $"исправлено в {fixedIn}" : r.Inclusive ? $"исправлено после {r.To}" : $"исправлено в {r.To}";
        }
        // nginx: «1.21.4 и дальше без границы» — про старые ветки; там, где ветка исправлена, и новее всех исправлений — не уязвима
        foreach (var r in ranges.Where(r => r.Affected && r.To is null))
        {
            if (Rpm.VerCmp(version, r.From) < 0) continue;
            if (bounded.Any(b => Branch(b.To!) == Branch(version) || bounded.All(x => Rpm.VerCmp(version, x.To!) >= 0))) continue;
            var next = bounded.Where(b => !b.Inclusive && Rpm.VerCmp(version, b.To!) < 0).Select(b => b.To!).OrderBy(x => x, Comparer<string>.Create(Rpm.VerCmp)).FirstOrDefault();
            return next is null ? "" : $"исправлено в {next}";
        }
        return null;
    }
}