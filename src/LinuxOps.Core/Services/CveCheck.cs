using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxOps.Services;

/// <summary>Незакрытая CVE продукта: Level = now — закрыть сейчас; plan — срочная по оценке, но программа недоступна из сети.</summary>
public sealed record CveHit(string Id, double Score, bool Network, bool Kev, double? Epss, string Level, string Fix, string Title)
{
    public string ScoreText => Score > 0 ? Score.ToString("0.0", CultureInfo.InvariantCulture) : "—";

    /// <summary>Одна строка: CVE-… · 8.1 · атакуют · исправления нет.</summary>
    public string Line
    {
        get
        {
            var parts = new List<string> { Id, ScoreText };
            if (Kev) parts.Add("атакуют");
            else if (Epss is { } e && e >= CveCheck.EpssNow) parts.Add($"атака {e * 100:0}%");
            if (Fix.Length > 0) parts.Add(Fix);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Сверка «Версий ПО» с базами уязвимостей — с ПК оператора (через его системный прокси), на хосты ничего не ставится.
/// Пакеты RHEL / CentOS (в т. ч. Stream) / Rocky / Alma / Oracle — база Red Hat: исправления переносятся в старые номера,
/// поэтому сравнивается сборка rpm с той, где Red Hat закрыл CVE. Пакеты Alpine / Debian / Ubuntu — OSV.dev (данные
/// дистрибутивов). Сборки разработчика (контейнеры без пакета дистрибутива, nginx.org, вручную) — NVD по номеру версии.
/// Срочность — CISA KEV (атакуют на практике) и EPSS (вероятность атаки за 30 дней).
/// Наружу уходят только имена пакетов, номера версий и CVE; адреса и имена хостов — нет. Ответы хранятся сутки.
/// </summary>
public static partial class CveCheck
{
    /// <summary>Параметр-галка действия «Версии ПО». По умолчанию «да».</summary>
    public const string Param = "UPD_CVE";

    public const double EpssNow = 0.10;
    public const double ScoreNow = 9.0;

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(24);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(4);

    public static string CacheDir { get; } = Path.Combine(
        Path.GetDirectoryName(DefaultsStore.DefaultsPath) ?? AppContext.BaseDirectory, "LinuxOps.cve-cache");

    /// <summary>Ключ NVD (50 запросов за 30 с вместо 5): переменная LINUXOPS_NVD_API_KEY или файл LinuxOps.nvd-key.txt рядом с exe.</summary>
    private static string NvdKey
    {
        get
        {
            var k = Environment.GetEnvironmentVariable("LINUXOPS_NVD_API_KEY");
            if (!string.IsNullOrWhiteSpace(k)) return k.Trim();
            try
            {
                var f = Path.Combine(Path.GetDirectoryName(DefaultsStore.DefaultsPath) ?? AppContext.BaseDirectory, "LinuxOps.nvd-key.txt");
                return File.Exists(f) ? File.ReadAllText(f).Trim() : "";
            }
            catch { return ""; }
        }
    }

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = OutProxy.Dynamic,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LinuxOps-CveCheck/1.0");
        return c;
    }

    // ---------- точка входа ----------

    /// <summary>Сверяет все строки отчёта; блокирует поток (PlanRunner работает в фоновом).</summary>
    public static void Run(VersionReport r, CancellationToken ct) => RunAsync(r, ct).GetAwaiter().GetResult();

    public static async Task RunAsync(VersionReport r, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var ctx = new Ctx(cts.Token);
        var started = DateTime.Now;
        try
        {
            var kev = await Kev(ctx);
            // одинаковые продукты (php и php-fpm из одного srpm, один образ в нескольких контейнерах) — один разбор
            var memo = new Dictionary<string, Task<Eval>>(StringComparer.Ordinal);
            var rows = new List<(VersionItem, PlanInfo)>();
            foreach (var item in r.Items)
            {
                var plan = Plan(r, item);
                rows.Add((item, plan));
                item.CveSource = plan.Source;
                if (plan.Kind == "none")
                {
                    item.SetCve("none", new List<CveHit>(), plan.Why);
                    continue;
                }
                if (!memo.TryGetValue(plan.Key, out var task)) memo[plan.Key] = task = Evaluate(plan, item, kev, ctx);
                try
                {
                    var ev = await task;
                    // до программы не достать из сети (не запущена, только 127.0.0.1, порты контейнера закрыты) — в план;
                    // атакуемые на практике (KEV) — всё равно сейчас. Разбор общий (memo), понижение — по месту.
                    var hits = ev.Hits.Select(h => h with
                    {
                        Fix = WithRepoUpdate(h, ev, item),
                        Level = h.Level == "now" && !h.Kev && item.NotExposed ? "plan" : h.Level
                    }).ToList();
                    var failed = ev.Error.Length > 0 && hits.Count == 0;
                    item.SetCve(failed ? "none" : hits.Count == 0 ? "ok" : hits.Any(h => h.Level == "now") ? "now" : "plan", hits, ev.Error, failed);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    item.SetCve("none", new List<CveHit>(), TimeoutText(ctx), true);
                }
            }
            await Releases(r, ctx);
            // второй проход: записи, которые NVD ещё не привязала к версиям. Не успели — основной итог уже есть
            try { await Pending(rows, kev, ctx); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ctx.Errors.Add($"{PendingName}: {TimeoutText(ctx)}"); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var why = TimeoutText(ctx);
            ctx.Errors.Add(why);
            foreach (var i in r.Items.Where(i => i.CveLevel.Length == 0)) i.SetCve("none", new List<CveHit>(), why, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Errors.Add(ex.Message);
            CrashLog.Write("Сверка CVE", ex);
            foreach (var i in r.Items.Where(i => i.CveLevel.Length == 0)) i.SetCve("none", new List<CveHit>(), ex.Message, true);
        }

        // сбой связи — сказать, через что шли (веб: прокси из ⚙ или «не задан»)
        if ((ctx.Errors.Count > 0 || r.Items.Any(i => i.CveFailed)) && OutProxy.Note.Length > 0) ctx.Errors.Add(OutProxy.Note);
        r.CveDone = true;
        r.CveErrors = string.Join("; ", ctx.Errors.Distinct());
        r.CveStale = ctx.Stale.Count > 0 ? ctx.Stale.Min() : null;
        r.CveSeconds = (int)(DateTime.Now - started).TotalSeconds;
    }

    // ---------- как сверять строку ----------

    private sealed record PlanInfo(string Kind, string Key, string Source, string Why, string Src = "", int El = 0,
        Evr Installed = default, string Product = "", string Version = "", string Eco = "");

    private static readonly string[] RhVendors = { "Red Hat", "CentOS", "Rocky", "AlmaLinux", "Oracle", "CloudLinux" };

    private static PlanInfo Plan(VersionReport r, VersionItem i)
    {
        if (i.FromPackage && i.SourcePackage.EndsWith(".src.rpm", StringComparison.Ordinal))
        {
            var el = ElMajor(i.PackageVersion);
            var rhVendor = RhVendors.Any(v => i.Vendor.Contains(v, StringComparison.OrdinalIgnoreCase));
            if (rhVendor && el > 0)
            {
                if (i.PackageVersion.Contains("module+", StringComparison.Ordinal))
                    return new PlanInfo("none", "", "", "пакет из модуля dnf — сверка с базой Red Hat для модулей не сделана");
                var src = SrpmName(i.SourcePackage);
                var inst = Evr.ParseFull(i.PackageVersion) with { Epoch = 0 }; // эпоха у Stream и RHEL расходится (nginx 2: и 1:) — сравниваем версию и сборку
                return new PlanInfo("rh", $"rh|{src}|{el}|{inst}", $"база Red Hat (RHEL {el}), исходный пакет {src}", "", src, el, inst);
            }
            if (rhVendor || el == 0 && i.Vendor.Length > 0 && !LooksUpstreamVendor(i.Vendor))
                return new PlanInfo("none", "", "", $"пакет дистрибутива {OsText(r, i)} — база уязвимостей для него не подключена");
            // nginx.org, remi и т. п. — версия разработчика
        }
        else if (i.FromPackage && IsOsvDistroPackage(i))
        {
            if (TryOsvPlan(r, i, out var osv)) return osv;
            return new PlanInfo("none", "", "",
                $"пакет {OsText(r, i)} ({PkgVer(i)}) — не удалось сопоставить с базой OSV (нет ID/VERSION_ID дистрибутива или имени исходного пакета)");
        }

        if (!NvdCpes.ContainsKey(i.Product))
            return new PlanInfo("none", "", "", "нет соответствия в NVD");
        var v = NvdVersion(i.Product, i.Version);
        if (v.Length == 0) return new PlanInfo("none", "", "", "версия не распознана");
        var p = i.Product == "php-fpm" ? "php" : i.Product;
        return new PlanInfo("nvd", $"nvd|{p}|{v}", $"NVD по версии разработчика {i.Version}", "", Product: p, Version: v);
    }

    /// <summary>Пакет Debian/Ubuntu (debNu / ubuntu в версии) или Alpine (-rN).</summary>
    private static bool IsOsvDistroPackage(VersionItem i)
    {
        var ver = PkgVer(i);
        if (ver.Length == 0) return false;
        return DebianBackport().IsMatch(ver) || AlpineRelease().IsMatch(ver);
    }

    private static string PkgVer(VersionItem i) =>
        i.PackageVersion.Length > 0 ? i.PackageVersion : i.Package;

    private static bool LooksUpstreamVendor(string vendor) =>
        vendor.Contains("nginx", StringComparison.OrdinalIgnoreCase) || vendor.Contains("Remi", StringComparison.OrdinalIgnoreCase)
        || vendor.Contains("PostgreSQL", StringComparison.OrdinalIgnoreCase) || vendor.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
        || vendor.Contains("MySQL", StringComparison.OrdinalIgnoreCase) || vendor.Contains("Oracle and/or", StringComparison.OrdinalIgnoreCase)
        || vendor.Contains("NodeSource", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(deb\d|ubuntu)", RegexOptions.CultureInvariant)]
    private static partial Regex DebianBackport();

    private static string OsText(VersionReport r, VersionItem i) =>
        r.Os.TryGetValue(i.Container, out var os) && os.Length > 0 ? os : "дистрибутива";

    // ---------- вычисление ----------

    private sealed record Eval(List<CveHit> Hits, string Error, Dictionary<string, Evr> Fixes);

    private static async Task<Eval> Evaluate(PlanInfo p, VersionItem item, HashSet<string> kev, Ctx ctx)
    {
        var open = new List<(string Id, double Score, bool Net, string Title, string Fix, Evr FixEvr)>();
        string error;
        if (p.Kind == "rh") error = await RedHat(p, open, ctx);
        else if (p.Kind == "osv") error = await Osv(p, open, ctx);
        else error = await Nvd(p, open, ctx);
        var (hits, fixes) = await Rank(open, kev, ctx);
        return new Eval(hits, error, fixes);
    }

    /// <summary>Срочные из незакрытых: атакуют (KEV), вероятность атаки (EPSS) или по сети с оценкой от 9.</summary>
    private static async Task<(List<CveHit> Hits, Dictionary<string, Evr> Fixes)> Rank(
        List<(string Id, double Score, bool Net, string Title, string Fix, Evr FixEvr)> open, HashSet<string> kev, Ctx ctx)
    {
        var epss = await Epss(open.Where(o => !kev.Contains(o.Id) && !(o.Net && o.Score >= ScoreNow)).Select(o => o.Id), ctx);
        var hits = new List<CveHit>();
        var fixes = new Dictionary<string, Evr>(StringComparer.Ordinal);
        foreach (var o in open)
        {
            var inKev = kev.Contains(o.Id);
            double? e = epss.TryGetValue(o.Id, out var ev) ? ev : null;
            var level = inKev || e >= EpssNow || (o.Net && o.Score >= ScoreNow) ? "now"
                      : "";
            if (level.Length == 0) continue;
            hits.Add(new CveHit(o.Id, o.Score, o.Net, inKev, e, level, o.Fix, o.Title));
            if (o.FixEvr.Version is { Length: > 0 }) fixes[o.Id] = o.FixEvr;
        }
        return (Sort(hits), fixes);
    }

    private static List<CveHit> Sort(IEnumerable<CveHit> hits) =>
        hits.OrderBy(h => h.Level == "now" ? 0 : 1).ThenByDescending(h => h.Kev).ThenByDescending(h => h.Epss ?? 0)
            .ThenByDescending(h => h.Score).ThenByDescending(h => h.Id, StringComparer.Ordinal).ToList();

    /// <summary>Закроет ли CVE обновление, которое уже предлагает репозиторий хоста.</summary>
    private static string WithRepoUpdate(CveHit h, Eval ev, VersionItem item)
    {
        if (!ev.Fixes.TryGetValue(h.Id, out var fix) || item.Container.Length > 0) return h.Fix;
        if (item.Update.Length == 0) return h.Fix + ", в репо хоста нет";
        var upd = Evr.ParseFull(item.Update) with { Epoch = 0 };
        return Evr.Compare(upd, fix) >= 0
            ? h.Fix + $", закроет обновление {item.Update}"
            : h.Fix + ", в репо хоста нет";
    }

    // ---------- Red Hat ----------

    private static async Task<string> RedHat(PlanInfo p, List<(string, double, bool, string, string, Evr)> open, Ctx ctx)
    {
        var list = new List<JsonElement>();
        for (var page = 1; page <= 10; page++)
        {
            var url = $"https://access.redhat.com/hydra/rest/securitydata/cve.json?package={Uri.EscapeDataString(p.Src)}&per_page=1000&page={page}";
            var f = await Get($"rh-{p.Src}-{page}", url, ctx);
            if (f.Body is null) return list.Count == 0 ? $"база Red Hat недоступна: {f.Error}" : "";
            using var doc = JsonDocument.Parse(f.Body);
            var n = 0;
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list.Count == 0 ? "ответ базы Red Hat не разобран" : "";
            foreach (var e in Arr(doc.RootElement)) { list.Add(e.Clone()); n++; }
            if (n < 1000) break;
        }

        // CVE без исправления для этой версии RHEL — уточнить по карточке CVE (не затронуто / не будет исправлено…)
        var kevSet = await Kev(ctx);
        var unclear = new List<(string Id, double Score, bool Net, string Title)>();
        foreach (var e in list)
        {
            var id = Str(e, "CVE");
            if (id.Length == 0) continue;
            var (score, net) = RhScore(e);
            var title = RhTitle(Str(e, "bugzilla_description"), p.Src);
            var fixes = new List<Evr>();
            var fixedInOlderEl = false;
            if (e.ValueKind == JsonValueKind.Object && Prop(e, "affected_packages", out var ap) && ap.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in Arr(ap))
                {
                    if (Nevra.TryParse(s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "", out var nv) && nv.Name == p.Src)
                    {
                        var el = ElMajor(nv.Evr.Release);
                        if (el == p.El) fixes.Add(nv.Evr with { Epoch = 0 });
                        else if (el > 0 && el < p.El) fixedInOlderEl = true;
                    }
                }
            }

            if (fixes.Count > 0)
            {
                var max = fixes.Aggregate((a, b) => Evr.Compare(a, b) >= 0 ? a : b);
                if (Evr.Compare(p.Installed, max) < 0)
                    open.Add((id, score, net, title, $"есть в RHEL {max.Text}", max));
                continue;
            }

            // Опубликована до выхода этой RHEL, а исправления для неё нет — эта вышла уже с исправлением (или её не касается).
            // Исключение — атакуемые (KEV): по ним карточку смотрим всегда.
            if (DateTime.TryParse(Str(e, "public_date"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var pub)
                && ElGa.TryGetValue(p.El, out var ga) && pub < ga && (fixedInOlderEl || !kevSet.Contains(id)))
                continue;
            unclear.Add((id, score, net, title));
        }

        if (unclear.Count == 0) return "";
        // карточку смотрим только у тех, что по оценке, KEV или EPSS попали бы в «сейчас» / «в план»
        var kev = kevSet;
        var epss = await Epss(unclear.Where(u => !kev.Contains(u.Id) && !(u.Net && u.Score >= ScoreNow)).Select(u => u.Id), ctx);
        var need = unclear.Where(u => kev.Contains(u.Id) || (u.Net && u.Score >= ScoreNow) || (epss.TryGetValue(u.Id, out var x) && x >= EpssNow)).ToList();
        using var gate = new SemaphoreSlim(4);
        var details = await Task.WhenAll(need.Select(async u =>
        {
            await gate.WaitAsync(ctx.Token);
            try { return (u, f: await Get($"rhcve-{u.Id}", $"https://access.redhat.com/hydra/rest/securitydata/cve/{u.Id}.json", ctx)); }
            finally { gate.Release(); }
        }));
        foreach (var (u, f) in details)
        {
            if (f.Body is null) { open.Add((u.Id, u.Score, u.Net, u.Title, "нет ответа Red Hat — проверить вручную", default)); continue; }
            using var doc = JsonDocument.Parse(f.Body);
            var root = doc.RootElement;
            // карточка не объект (испорченный ответ или кэш) — не валить проверку хоста, а показать CVE к ручной проверке
            if (root.ValueKind != JsonValueKind.Object) { open.Add((u.Id, u.Score, u.Net, u.Title, "ответ Red Hat не разобран — проверить вручную", default)); continue; }
            var product = $"Red Hat Enterprise Linux {p.El}";
            // исправление в карточке (в списке бывает не всё)
            var fixes = new List<Evr>();
            if (Prop(root, "affected_release", out var ar) && ar.ValueKind == JsonValueKind.Array)
                foreach (var rel in Arr(ar))
                    if (Str(rel, "product_name").StartsWith(product, StringComparison.Ordinal)
                        && Nevra.TryParse(Str(rel, "package"), out var nv) && nv.Name == p.Src && ElMajor(nv.Evr.Release) == p.El)
                        fixes.Add(nv.Evr with { Epoch = 0 });
            if (fixes.Count > 0)
            {
                var max = fixes.Aggregate((a, b) => Evr.Compare(a, b) >= 0 ? a : b);
                if (Evr.Compare(p.Installed, max) < 0) open.Add((u.Id, u.Score, u.Net, u.Title, $"есть в RHEL {max.Text}", max));
                continue;
            }
            string? state = null;
            if (Prop(root, "package_state", out var ps) && ps.ValueKind == JsonValueKind.Array)
                foreach (var s in Arr(ps))
                {
                    var pn = Str(s, "package_name");
                    if (Str(s, "product_name") == product && (pn == p.Src || pn.StartsWith(p.Src + ":", StringComparison.Ordinal)))
                    {
                        state = Str(s, "fix_state");
                        break;
                    }
                }
            var fixText = state switch
            {
                null or "Not affected" or "" => null,
                "Affected" => "исправления нет",
                "Fix deferred" => "исправление отложено",
                "Will not fix" => "Red Hat не будет исправлять",
                "Under investigation" => "исправления нет (изучается)",
                "Out of support scope" => "вне поддержки Red Hat",
                _ => $"Red Hat: {state}"
            };
            if (fixText is not null) open.Add((u.Id, u.Score, u.Net, u.Title, fixText, default));
        }
        return "";
    }

    /// <summary>Выход RHEL: CVE, опубликованная раньше и исправленная в прошлых версиях, в этой уже закрыта.</summary>
    private static readonly Dictionary<int, DateTime> ElGa = new()
    {
        [6] = new DateTime(2010, 11, 10), [7] = new DateTime(2014, 6, 10), [8] = new DateTime(2019, 5, 7),
        [9] = new DateTime(2022, 5, 17), [10] = new DateTime(2025, 5, 20)
    };

    private static (double Score, bool Net) RhScore(JsonElement e)
    {
        var s = Str(e, "cvss3_score");
        var v = Str(e, "cvss3_scoring_vector");
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var score);
        return (score, v.Contains("AV:N", StringComparison.Ordinal));
    }

    private static string RhTitle(string d, string src)
    {
        // «openssh: openssh: текст» → «текст»
        var t = d;
        for (var k = 0; k < 2; k++)
        {
            var c = t.IndexOf(": ", StringComparison.Ordinal);
            if (c > 0 && c < 40 && !t[..c].Contains(' ')) t = t[(c + 2)..];
        }
        return Trim(t);
    }

    // ---------- NVD ----------

    /// <summary>
    /// CPE для NVD: значение — «vendor:product» (часть a) или «o:vendor:product» / «a:vendor:product».
    /// Прошивки сетевых устройств — o:…; модули F5 — a:f5:big-ip_….
    /// </summary>
    private static readonly Dictionary<string, string[]> NvdCpes = new()
    {
        ["nginx"] = new[] { "f5:nginx", "f5:nginx_open_source", "nginx:nginx" },
        ["apache"] = new[] { "apache:http_server" },
        ["php"] = new[] { "php:php" },
        ["php-fpm"] = new[] { "php:php" },
        ["openssl"] = new[] { "openssl:openssl" },
        ["openssh"] = new[] { "openbsd:openssh" },
        ["mysql"] = new[] { "oracle:mysql", "oracle:mysql_server" },
        ["mariadb"] = new[] { "mariadb:mariadb" },
        ["postgresql"] = new[] { "postgresql:postgresql" },
        ["redis"] = new[] { "redis:redis" },
        ["node"] = new[] { "nodejs:node.js" },
        ["java"] = new[] { "oracle:openjdk" },
        ["python"] = new[] { "python:python" },
        // сетевые устройства (0.7.36)
        ["cisco-ios"] = new[] { "o:cisco:ios" },
        ["cisco-ios-xe"] = new[] { "o:cisco:ios_xe" },
        ["cisco-nx-os"] = new[] { "o:cisco:nx-os" },
        ["f5-big-ip-ltm"] = new[] { "a:f5:big-ip_local_traffic_manager" },
        ["f5-big-ip-asm"] = new[] { "a:f5:big-ip_application_security_manager" },
        ["f5-big-ip-apm"] = new[] { "a:f5:big-ip_access_policy_manager" },
        ["f5-big-ip-afm"] = new[] { "a:f5:big-ip_advanced_firewall_manager" },
        ["f5-big-ip-gtm"] = new[] { "a:f5:big-ip_global_traffic_manager" },
        ["checkpoint-gaia"] = new[] { "o:checkpoint:gaia_os" }
    };

    /// <summary>Версия в виде CPE: OpenSSH 9.6p1 → 9.6:p1, Java 1.8.0_392 → 1.8.0:update392; Cisco 15.2(4)M7 → 15.2\(4\)M7.</summary>
    private static string NvdVersion(string product, string v)
    {
        v = v.Trim();
        if (v.Length == 0) return "";
        if (product.StartsWith("cisco-", StringComparison.Ordinal))
            return CpeEscapeVersion(v.ToLowerInvariant()); // в NVD версии Cisco строчными: 15.2\(4\)m7
        if (product == "checkpoint-gaia")
            return v.TrimStart('R', 'r').Length > 0 ? "r" + v.TrimStart('R', 'r') : "";
        if (v.Length == 0 || !char.IsDigit(v[0])) return "";
        if (product == "openssh")
        {
            var m = Regex.Match(v, @"^(\d+\.\d+)(p\d+)?");
            return m.Success ? m.Groups[1].Value + (m.Groups[2].Success ? ":" + m.Groups[2].Value : "") : "";
        }
        if (product == "java")
        {
            var m = Regex.Match(v, @"^1\.8\.0_(\d+)");
            if (m.Success) return "1.8.0:update" + m.Groups[1].Value;
        }
        return Regex.Match(v, @"^[0-9][0-9A-Za-z.]*").Value.TrimEnd('.');
    }

    /// <summary>Экранирование спецсимволов CPE 2.3 в версии (скобки Cisco и т. п.).</summary>
    internal static string CpeEscapeVersion(string v)
    {
        var sb = new System.Text.StringBuilder(v.Length + 4);
        foreach (var ch in v.Trim().TrimEnd(','))
        {
            if (ch is '\\' or ':' or '?' or '*' or '(' or ')') sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static string CpeUnescapeVersion(string v) =>
        v.Replace("\\", "", StringComparison.Ordinal);

    private static (string Part, string VendorProduct) SplitCpe(string cpe)
    {
        if (cpe.StartsWith("o:", StringComparison.Ordinal) || cpe.StartsWith("a:", StringComparison.Ordinal))
            return (cpe[..1], cpe[2..]);
        return ("a", cpe);
    }

    private static async Task<string> Nvd(PlanInfo p, List<(string, double, bool, string, string, Evr)> open, Ctx ctx)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var plainVersion = CpeUnescapeVersion(p.Version.Split(':')[0]);
        var errors = new List<string>();
        foreach (var cpeRaw in NvdCpes[p.Product])
        {
            var (part, cpe) = SplitCpe(cpeRaw);
            var url = "https://services.nvd.nist.gov/rest/json/cves/2.0?virtualMatchString="
                      + Uri.EscapeDataString($"cpe:2.3:{part}:{cpe}:{p.Version}") + "&resultsPerPage=2000";
            var f = await Get($"nvd-{part}-{cpe.Replace(':', '_')}-{p.Version.Replace(':', '_').Replace('\\', '_')}", url, ctx, nvd: true);
            if (f.Body is null) { errors.Add(f.Error); continue; }
            using var doc = JsonDocument.Parse(f.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !Prop(doc.RootElement, "vulnerabilities", out var vs)) continue;
            var product = cpe.Split(':')[1];
            foreach (var v in Arr(vs))
            {
                if (v.ValueKind != JsonValueKind.Object || !Prop(v, "cve", out var c) || c.ValueKind != JsonValueKind.Object) continue;
                var id = Str(c, "id");
                if (id.Length == 0 || !seen.Add(id) || Str(c, "vulnStatus") == "Rejected") continue;
                var (score, net) = NvdScore(c);
                var title = "";
                if (Prop(c, "descriptions", out var ds))
                    foreach (var d in Arr(ds))
                        if (Str(d, "lang") == "en") { title = Trim(Str(d, "value")); break; }
                // CVE чужого продукта, где наш только «среда» (Odoo «на Python») — не наша
                if (!VulnerableFor(c, cpe)) continue;
                // ответу поиска NVD не верим на слово: версия должна попасть в диапазон уязвимых из самой записи
                // (замечание владельца 01.12.2026: nginx 1.30.8 — 5 CVE, исправленных в 1.30.7; диапазоны «<1.30.7» и «1.31.0–<1.31.9»)
                if (!VersionInRange(c, cpe, plainVersion)) continue;
                var fixIn = NvdFixedIn(c, product, plainVersion);
                open.Add((id, score, net, title, fixIn.Length > 0 ? $"исправлено в {fixIn}" : "исправления нет", default));
            }
        }
        return errors.Count == NvdCpes[p.Product].Length && errors.Count > 0 ? $"NVD недоступна: {errors[0]}" : "";
    }

    private static (double Score, bool Net) NvdScore(JsonElement c)
    {
        if (!Prop(c, "metrics", out var m)) return (0, false);
        foreach (var key in new[] { "cvssMetricV31", "cvssMetricV30", "cvssMetricV40" })
        {
            if (!Prop(m, key, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            JsonElement? pick = null;
            foreach (var x in Arr(arr))
            {
                if (pick is null || Str(x, "type") == "Primary") pick = x;
                if (Str(x, "type") == "Primary") break;
            }
            if (pick is { } px && Prop(px, "cvssData", out var cd))
            {
                var score = Prop(cd, "baseScore", out var bs) && bs.TryGetDouble(out var d) ? d : 0;
                return (score, Str(cd, "vectorString").Contains("AV:N", StringComparison.Ordinal));
            }
        }
        return (0, false);
    }

    /// <summary>
    /// Конфигурация NVD применима к сборке разработчика на Linux. «Продукт И работает на ОС» (operator AND), где все
    /// условия — конкретные ОС (Windows, Debian, Ubuntu, RHEL…), а не ядро Linux, — уязвимость сборки под эту ОС или
    /// пакета дистрибутива (Redis: CVE-2022-0543 — Lua в пакете Debian/Ubuntu, CVE-2022-3734 — Redis для Windows;
    /// замечание владельца 15.12.2026). Пакеты дистрибутивов сверяются по их базам, не по NVD — тут их нет.
    /// </summary>
    internal static bool ConfigApplies(JsonElement cfg)
    {
        if (Str(cfg, "operator") != "AND" || !Prop(cfg, "nodes", out var nodes)) return true;
        var platform = new List<string>();
        foreach (var n in Arr(nodes))
            if (Prop(n, "cpeMatch", out var ms))
                foreach (var m in Arr(ms))
                    if (!(Prop(m, "vulnerable", out var v) && v.ValueKind == JsonValueKind.True)) platform.Add(Str(m, "criteria"));
        if (platform.Count == 0) return true;
        return platform.Any(p => !p.StartsWith("cpe:2.3:o:", StringComparison.Ordinal) || p.Contains(":linux:linux_kernel:", StringComparison.Ordinal));
    }

    /// <summary>Уязвим именно этот продукт (vulnerable = true), а не другой, работающий на нём.</summary>
    internal static bool VulnerableFor(JsonElement c, string vendorProduct)
    {
        if (!Prop(c, "configurations", out var cfgs)) return true;
        foreach (var cfg in Arr(cfgs))
        {
            if (!ConfigApplies(cfg)) continue;
            if (!Prop(cfg, "nodes", out var nodes)) continue;
            foreach (var n in Arr(nodes))
            {
                if (!Prop(n, "cpeMatch", out var ms)) continue;
                foreach (var m in Arr(ms))
                    if (Prop(m, "vulnerable", out var v) && v.ValueKind == JsonValueKind.True
                        && Str(m, "criteria").Contains($":{vendorProduct}:", StringComparison.Ordinal))
                        return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Версия попадает хотя бы в один уязвимый cpeMatch нашего продукта: точная версия в criteria
    /// или «*» с границами versionStart/End(Including|Excluding). Записи без разбора (нет configurations) — как раньше, уязвима.
    /// </summary>
    internal static bool VersionInRange(JsonElement c, string vendorProduct, string version)
    {
        if (!Prop(c, "configurations", out var cfgs)) return true;
        var any = false;
        foreach (var cfg in Arr(cfgs))
        {
            if (!ConfigApplies(cfg)) continue;
            if (!Prop(cfg, "nodes", out var nodes)) continue;
            foreach (var n in Arr(nodes))
            {
                if (!Prop(n, "cpeMatch", out var ms)) continue;
                foreach (var m in Arr(ms))
                {
                    if (!(Prop(m, "vulnerable", out var vu) && vu.ValueKind == JsonValueKind.True)) continue;
                    var criteria = Str(m, "criteria");
                    if (!criteria.Contains($":{vendorProduct}:", StringComparison.Ordinal)) continue;
                    any = true;
                    var parts = criteria.Split(':');
                    var exact = parts.Length > 5 ? CpeUnescapeVersion(parts[5]) : "*";
                    if (exact is not ("*" or "-"))
                    {
                        if (Rpm.VerCmp(version, exact) == 0) return true;
                        continue;
                    }
                    if (Str(m, "versionStartIncluding") is { Length: > 0 } si && Rpm.VerCmp(version, CpeUnescapeVersion(si)) < 0) continue;
                    if (Str(m, "versionStartExcluding") is { Length: > 0 } se && Rpm.VerCmp(version, CpeUnescapeVersion(se)) <= 0) continue;
                    if (Str(m, "versionEndExcluding") is { Length: > 0 } ee && Rpm.VerCmp(version, CpeUnescapeVersion(ee)) >= 0) continue;
                    if (Str(m, "versionEndIncluding") is { Length: > 0 } ei && Rpm.VerCmp(version, CpeUnescapeVersion(ei)) > 0) continue;
                    return true;
                }
            }
        }
        // нашего продукта в разборе нет — решает VulnerableFor; здесь не отсекаем
        return !any;
    }

    /// <summary>Наименьшая «versionEndExcluding» из диапазонов, куда попадает наша версия, — где разработчик исправил.</summary>
    private static string NvdFixedIn(JsonElement c, string product, string version)
    {
        string? best = null;
        if (!Prop(c, "configurations", out var cfgs)) return "";
        foreach (var cfg in Arr(cfgs))
        {
            if (!ConfigApplies(cfg)) continue;
            if (!Prop(cfg, "nodes", out var nodes)) continue;
            foreach (var n in Arr(nodes))
            {
                if (!Prop(n, "cpeMatch", out var ms)) continue;
                foreach (var m in Arr(ms))
                {
                    if (!Str(m, "criteria").Contains($":{product}:", StringComparison.Ordinal)) continue;
                    var end = Str(m, "versionEndExcluding");
                    if (end.Length == 0 || Rpm.VerCmp(version, end) >= 0) continue;
                    var start = Str(m, "versionStartIncluding");
                    if (start.Length > 0 && Rpm.VerCmp(version, start) < 0) continue;
                    if (best is null || Rpm.VerCmp(end, best) < 0) best = end;
                }
            }
        }
        return best ?? "";
    }

    // ---------- KEV и EPSS ----------

    private static async Task<HashSet<string>> Kev(Ctx ctx)
    {
        if (ctx.KevSet is not null) return ctx.KevSet;
        var set = new HashSet<string>(StringComparer.Ordinal);
        var f = await Get("kev", "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json", ctx);
        if (f.Body is null) ctx.Errors.Add($"список CISA KEV не получен ({f.Error}) — срочность только по оценке и EPSS");
        else
        {
            using var doc = JsonDocument.Parse(f.Body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && Prop(doc.RootElement, "vulnerabilities", out var vs))
                foreach (var v in Arr(vs))
                    if (Str(v, "cveID") is { Length: > 0 } id) set.Add(id);
        }
        return ctx.KevSet = set;
    }

    private static readonly ConcurrentDictionary<string, (DateTime At, double Value)> EpssMem = new(StringComparer.Ordinal);

    private static async Task<Dictionary<string, double>> Epss(IEnumerable<string> ids, Ctx ctx)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        var need = new List<string>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (EpssMem.TryGetValue(id, out var v) && DateTime.UtcNow - v.At < Ttl) result[id] = v.Value;
            else need.Add(id);
        }
        foreach (var chunk in need.Chunk(60))
        {
            var url = "https://api.first.org/data/v1/epss?cve=" + string.Join(",", chunk) + "&limit=100";
            var src = SourceName(url);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ok = false;
            ctx.InFlight.AddOrUpdate(src, 1, (_, n) => n + 1);
            try
            {
                string text;
                try
                {
                    using var resp = await Http.GetAsync(url, ctx.Token);
                    resp.EnsureSuccessStatusCode();
                    text = await resp.Content.ReadAsStringAsync(ctx.Token);
                    ok = true;
                }
                finally
                {
                    ctx.InFlight.AddOrUpdate(src, 0, (_, n) => Math.Max(0, n - 1));
                    if (!ok && ctx.Token.IsCancellationRequested) ctx.CutOff[src] = 0;
                    ctx.Account(src, sw.Elapsed.TotalSeconds, !ok);
                }
                using var doc = JsonDocument.Parse(text);
                foreach (var d in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    if (double.TryParse(Str(d, "epss"), NumberStyles.Float, CultureInfo.InvariantCulture, out var e))
                    {
                        var id = Str(d, "cve");
                        result[id] = e;
                        EpssMem[id] = (DateTime.UtcNow, e);
                    }
                }
                // нет в EPSS — 0, чтобы не спрашивать снова
                foreach (var id in chunk.Where(c => !result.ContainsKey(c))) EpssMem[id] = (DateTime.UtcNow, 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ctx.Token.IsCancellationRequested)
            {
                ctx.Errors.Add($"EPSS не получен ({Reason(ex)}, api.first.org) — срочность по KEV и оценке");
                break;
            }
        }
        return result;
    }

    // ---------- загрузка с кэшем ----------

    internal sealed class Ctx(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public ConcurrentBag<string> Errors { get; } = new();
        public ConcurrentBag<DateTime> Stale { get; } = new();
        public HashSet<string>? KevSet { get; set; }

        /// <summary>Сколько запросов и времени ушло на каждую базу (по сети, без кэша) — чтобы сказать, кого ждали.</summary>
        public ConcurrentDictionary<string, (int Count, double Seconds, int Failed)> Spent { get; } = new(StringComparer.Ordinal);
        /// <summary>Запросы, которые идут прямо сейчас (база → число): на них и кончилось время.</summary>
        public ConcurrentDictionary<string, int> InFlight { get; } = new(StringComparer.Ordinal);
        /// <summary>Базы, чьи запросы оборвал общий лимит времени.</summary>
        public ConcurrentDictionary<string, byte> CutOff { get; } = new(StringComparer.Ordinal);

        public void Account(string source, double seconds, bool failed) =>
            Spent.AddOrUpdate(source, (1, seconds, failed ? 1 : 0), (_, v) => (v.Count + 1, v.Seconds + seconds, v.Failed + (failed ? 1 : 0)));
    }

    /// <summary>Понятное имя базы по адресу запроса.</summary>
    internal static string SourceName(string url)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
        return host switch
        {
            "services.nvd.nist.gov" => "NVD (services.nvd.nist.gov)",
            "api.osv.dev" => "OSV.dev (api.osv.dev)",
            "access.redhat.com" => "Red Hat (access.redhat.com)",
            "www.cisa.gov" => "CISA KEV (www.cisa.gov)",
            "api.first.org" => "EPSS (api.first.org)",
            _ => host
        };
    }

    /// <summary>
    /// «Не уложились в N мин»: кого ждали в этот момент и на кого ушло больше всего времени. Для NVD без ключа —
    /// подсказка: без ключа NVD отдаёт не чаще запроса в 6,5 с.
    /// </summary>
    internal static string TimeoutText(Ctx ctx)
    {
        var parts = new List<string>();
        var waiting = ctx.InFlight.Where(kv => kv.Value > 0).Select(kv => kv.Key).Concat(ctx.CutOff.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (waiting.Count > 0) parts.Add("ждали ответа от " + string.Join(", ", waiting));
        var top = ctx.Spent.OrderByDescending(kv => kv.Value.Seconds).Take(3)
            .Select(kv => $"{kv.Key} — {kv.Value.Count} запр., {Dur(kv.Value.Seconds)}" + (kv.Value.Failed > 0 ? $", без ответа {kv.Value.Failed}" : "")).ToList();
        if (top.Count > 0) parts.Add("дольше всего: " + string.Join("; ", top));
        var nvdBusy = waiting.Any(w => w.StartsWith("NVD", StringComparison.Ordinal))
                      || ctx.Spent.OrderByDescending(kv => kv.Value.Seconds).FirstOrDefault().Key?.StartsWith("NVD", StringComparison.Ordinal) == true;
        if (nvdBusy && NvdKey.Length == 0)
            parts.Add("без ключа NVD — не чаще 1 запроса в 6,5 с; ключ (бесплатный, nvd.nist.gov/developers/request-an-api-key): переменная LINUXOPS_NVD_API_KEY или файл LinuxOps.nvd-key.txt рядом с настройками");
        return $"не уложились в {Budget.TotalMinutes:0} мин" + (parts.Count > 0 ? ": " + string.Join("; ", parts) : "");
    }

    private static string Dur(double s) => s >= 90 ? $"{s / 60:0.#} мин".Replace(',', '.') : $"{s:0} с";

    private sealed record Fetched(string? Body, string Error);

    private static readonly SemaphoreSlim NvdGate = new(1);
    private static DateTime _nvdLast = DateTime.MinValue;

    /// <summary>Ответ из кэша (не старше суток) или из сети; сеть не ответила — устаревший кэш с пометкой. postBody — POST (OSV querybatch).</summary>
    private static async Task<Fetched> Get(string key, string url, Ctx ctx, bool nvd = false, string? postBody = null, TimeSpan? ttl = null)
    {
        var file = Path.Combine(CacheDir, Safe(key) + ".json");
        var fi = new FileInfo(file);
        if (fi.Exists && DateTime.Now - fi.LastWriteTime < (ttl ?? Ttl))
        {
            // испорченный кэш (не JSON) — как будто его нет: спросить базу заново
            try { var cached = await File.ReadAllTextAsync(file, ctx.Token); if (IsJson(cached)) return new Fetched(cached, ""); } catch (IOException) { }
        }

        string error;
        var source = SourceName(url);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = false;
        ctx.InFlight.AddOrUpdate(source, 1, (_, n) => n + 1);
        try
        {
            var body = nvd ? await GetNvd(url, ctx.Token, yields: ttl is not null)
                : postBody is not null ? await PostText(url, postBody, ctx.Token)
                : await GetText(url, ctx.Token);
            ok = true;
            // ответ не JSON (страница прокси, ошибка шлюза с кодом 200) — это сбой связи, в кэш на сутки не класть
            if (!IsJson(body)) throw new IOException("ответ базы не JSON (прокси или страница ошибки)");
            try
            {
                Directory.CreateDirectory(CacheDir);
                await File.WriteAllTextAsync(file, body, ctx.Token);
            }
            catch (IOException) { }
            return new Fetched(body, "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ctx.Token.IsCancellationRequested)
        {
            // куда не достучались — в самом тексте ошибки
            error = $"{Reason(ex)} ({(Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url)})";
        }
        finally
        {
            ctx.InFlight.AddOrUpdate(source, 0, (_, n) => Math.Max(0, n - 1));
            if (!ok && ctx.Token.IsCancellationRequested) ctx.CutOff[source] = 0;
            ctx.Account(source, sw.Elapsed.TotalSeconds, !ok);
        }

        if (fi.Exists)
        {
            try
            {
                var stale = await File.ReadAllTextAsync(file, ctx.Token);
                if (IsJson(stale)) { ctx.Stale.Add(fi.LastWriteTime); return new Fetched(stale, ""); }
            }
            catch (IOException) { }
        }
        return new Fetched(null, error);
    }

    private static async Task<string> GetText(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<string> PostText(string url, string json, CancellationToken ct)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>NVD без ключа — 5 запросов за 30 с: один запрос за раз и пауза; 403/429/503 — повтор после паузы.</summary>
    /// <remarks>yields — запрос второго прохода: пропускает вперёд основную сверку других хостов, чтобы та уложилась во время.</remarks>
    private static async Task<string> GetNvd(string url, CancellationToken ct, bool yields = false)
    {
        if (yields)
            while (Volatile.Read(ref _nvdMain) > 0) await Task.Delay(250, ct);
        else Interlocked.Increment(ref _nvdMain);
        try { return await GetNvdQueued(url, ct); }
        finally { if (!yields) Interlocked.Decrement(ref _nvdMain); }
    }

    private static int _nvdMain;

    private static async Task<string> GetNvdQueued(string url, CancellationToken ct)
    {
        var key = NvdKey;
        var gap = TimeSpan.FromMilliseconds(key.Length > 0 ? 700 : 6500);
        await NvdGate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var wait = _nvdLast + gap - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                _nvdLast = DateTime.UtcNow;
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (key.Length > 0) req.Headers.TryAddWithoutValidation("apiKey", key);
                using var resp = await Http.SendAsync(req, ct);
                if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct);
            }
        }
        finally
        {
            NvdGate.Release();
        }
    }

    internal static string Reason(Exception ex) => ex switch
    {
        HttpRequestException p when ProxyRefused().Match(p.Message + " " + p.InnerException?.Message) is { Success: true } m =>
            m.Groups[1].Value == "407" ? "прокси требует вход (407)" : $"прокси не пропустил запрос ({m.Groups[1].Value}) — разрешён ли на нём этот адрес?",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "адрес не найден (DNS)",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } t => "ошибка TLS: " + (t.InnerException?.Message ?? t.Message),
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "нет соединения (закрыто или не отвечает)",
        HttpRequestException { StatusCode: { } s } => $"HTTP {(int)s}",
        HttpRequestException h => h.InnerException?.Message ?? h.Message,
        TaskCanceledException => "нет ответа за 60 с",
        _ => ex.Message
    };

    [GeneratedRegex(@"proxy tunnel request.*?status code '(\d+)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProxyRefused();

    private static string Safe(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key) sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        return sb.ToString();
    }

    // ---------- мелочи ----------

    // обход ответов баз: не тот вид JSON (строка вместо объекта, объект вместо массива) — как будто поля нет, без исключения
    private static bool Prop(JsonElement e, string name, out JsonElement v)
    {
        v = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v);
    }

    private static IEnumerable<JsonElement> Arr(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static bool IsJson(string s)
    {
        try { using var _ = JsonDocument.Parse(s); return true; }
        catch (JsonException) { return false; }
    }

    private static string Str(JsonElement e, string name) =>
        Prop(e, name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" }
            : "";

    private static string Trim(string s)
    {
        s = s.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return s.Length > 140 ? s[..137] + "…" : s;
    }

    /// <summary>Мажор RHEL по сборке: 38.el9_4.1 → 9; не RHEL — 0.</summary>
    public static int ElMajor(string release)
    {
        var m = ElRx().Match(release);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    [GeneratedRegex(@"\.el(\d+)")]
    private static partial Regex ElRx();

    /// <summary>nginx-1.20.1-32.el9.src.rpm → nginx.</summary>
    public static string SrpmName(string srpm)
    {
        var s = srpm.EndsWith(".src.rpm", StringComparison.Ordinal) ? srpm[..^8] : srpm;
        for (var k = 0; k < 2; k++)
        {
            var d = s.LastIndexOf('-');
            if (d <= 0) break;
            s = s[..d];
        }
        return s;
    }
}

/// <summary>Эпоха, версия, сборка rpm.</summary>
public readonly record struct Evr(int Epoch, string Version, string Release)
{
    public string Text => (Epoch > 0 ? $"{Epoch}:" : "") + Version + (Release.Length > 0 ? "-" + Release : "");
    public override string ToString() => Text;

    /// <summary>Эпоха отдельно («(none)» — 0), «версия-сборка».</summary>
    public static Evr Parse(string epoch, string versionRelease)
    {
        var e = int.TryParse(epoch, out var x) ? x : 0;
        var full = ParseFull(versionRelease);
        return full with { Epoch = Math.Max(e, full.Epoch) };
    }

    /// <summary>«[эпоха:]версия[-сборка]».</summary>
    public static Evr ParseFull(string s)
    {
        s = s.Trim();
        var e = 0;
        var c = s.IndexOf(':');
        if (c > 0 && int.TryParse(s[..c], out var x)) { e = x; s = s[(c + 1)..]; }
        var d = s.LastIndexOf('-');
        return d > 0 ? new Evr(e, s[..d], s[(d + 1)..]) : new Evr(e, s, "");
    }

    public static int Compare(Evr a, Evr b)
    {
        if (a.Epoch != b.Epoch) return a.Epoch < b.Epoch ? -1 : 1;
        var v = Rpm.VerCmp(a.Version, b.Version);
        if (v != 0) return v;
        if (a.Release.Length == 0 || b.Release.Length == 0) return 0;
        return Rpm.VerCmp(a.Release, b.Release);
    }
}

/// <summary>«имя-[эпоха:]версия-сборка» из базы Red Hat (openssh-0:8.7p1-38.el9_4.1).</summary>
public readonly record struct Nevra(string Name, Evr Evr)
{
    public static bool TryParse(string s, out Nevra n)
    {
        n = default;
        var d1 = s.LastIndexOf('-');
        if (d1 <= 0) return false;
        var d2 = s.LastIndexOf('-', d1 - 1);
        if (d2 <= 0) return false;
        var name = s[..d2];
        var ev = s[(d2 + 1)..d1];
        if (name.Contains('/') || name.Contains(':') || ev.Length == 0 || !char.IsDigit(ev[0])) return false;
        n = new Nevra(name, Evr.ParseFull(ev + "-" + s[(d1 + 1)..]));
        return true;
    }
}

/// <summary>Сравнение версий по правилам rpm (rpmvercmp): цифры — числом, буквы — строкой, «~» — раньше всего.</summary>
public static class Rpm
{
    public static int VerCmp(string a, string b)
    {
        if (a == b) return 0;
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && !IsAlnum(a[i]) && a[i] != '~' && a[i] != '^') i++;
            while (j < b.Length && !IsAlnum(b[j]) && b[j] != '~' && b[j] != '^') j++;

            bool ta = i < a.Length && a[i] == '~', tb = j < b.Length && b[j] == '~';
            if (ta || tb)
            {
                if (!ta) return 1;
                if (!tb) return -1;
                i++; j++;
                continue;
            }
            bool ca = i < a.Length && a[i] == '^', cb = j < b.Length && b[j] == '^';
            if (ca || cb)
            {
                if (i >= a.Length) return -1;
                if (j >= b.Length) return 1;
                if (!ca) return 1;
                if (!cb) return -1;
                i++; j++;
                continue;
            }
            if (i >= a.Length || j >= b.Length) break;

            int si = i, sj = j;
            var num = IsDigit(a[i]);
            if (num)
            {
                while (i < a.Length && IsDigit(a[i])) i++;
                while (j < b.Length && IsDigit(b[j])) j++;
            }
            else
            {
                while (i < a.Length && IsAlpha(a[i])) i++;
                while (j < b.Length && IsAlpha(b[j])) j++;
            }
            var sa = a[si..i];
            var sb = b[sj..j];
            if (sb.Length == 0) return num ? 1 : -1;
            if (num)
            {
                sa = sa.TrimStart('0');
                sb = sb.TrimStart('0');
                if (sa.Length != sb.Length) return sa.Length > sb.Length ? 1 : -1;
            }
            var c = string.CompareOrdinal(sa, sb);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        if (i >= a.Length && j >= b.Length) return 0;
        return i >= a.Length ? -1 : 1;
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsAlpha(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsAlnum(char c) => IsDigit(c) || IsAlpha(c);
}
