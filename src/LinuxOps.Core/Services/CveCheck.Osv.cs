using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxOps.Services;

/// <summary>
/// Сверка пакетов Alpine / Debian / Ubuntu через OSV.dev (данные самих дистрибутивов).
/// Имя — исходный пакет (dpkg source / apk origin); ecosystem — с VERSION_ID ос.
/// </summary>
public static partial class CveCheck
{
    /// <summary>Собрать план OSV: ecosystem + имя исходного пакета + версия пакета.</summary>
    private static bool TryOsvPlan(VersionReport r, VersionItem i, out PlanInfo plan)
    {
        plan = default!;
        if (!TryOsvEcosystem(r, i, out var eco, out var label)) return false;
        var name = OsvPackageName(i);
        var ver = OsvPackageVersion(i);
        if (name.Length == 0 || ver.Length == 0) return false;
        plan = new PlanInfo("osv", $"osv|{eco}|{name}|{ver}", $"OSV (база {label})", "",
            Src: name, Product: name, Version: ver, Eco: eco);
        return true;
    }

    /// <summary>Alpine:v3.20 / Debian:12 / Ubuntu:22.04:LTS из строки Os («alpine 3.20.3»).</summary>
    private static bool TryOsvEcosystem(VersionReport r, VersionItem i, out string eco, out string label)
    {
        eco = ""; label = "";
        if (!r.Os.TryGetValue(i.Container, out var os) || os.Length == 0) return false;
        var sp = os.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (sp.Length < 2) return false;
        var id = sp[0].ToLowerInvariant();
        var ver = sp[1].Trim();
        switch (id)
        {
            case "alpine":
            {
                var m = Regex.Match(ver, @"^(\d+\.\d+)");
                if (!m.Success) return false;
                var branch = m.Groups[1].Value;
                eco = "Alpine:v" + branch;
                label = "Alpine v" + branch;
                return true;
            }
            case "debian":
            {
                // VERSION_ID — «12»; на всякий случай берём мажор
                var maj = ver.Split('.', 2)[0];
                if (maj.Length == 0 || !char.IsDigit(maj[0])) return false;
                eco = "Debian:" + maj;
                label = "Debian " + maj;
                return true;
            }
            case "ubuntu":
            {
                if (!Regex.IsMatch(ver, @"^\d+\.\d+")) return false;
                eco = UbuntuLts(ver) ? $"Ubuntu:{ver}:LTS" : $"Ubuntu:{ver}";
                label = "Ubuntu " + ver;
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>LTS Ubuntu: чётный год и месяц 04 (20.04, 22.04, 24.04…).</summary>
    private static bool UbuntuLts(string versionId)
    {
        var p = versionId.Split('.');
        return p.Length >= 2 && int.TryParse(p[0], out var y) && y % 2 == 0 && p[1] == "04";
    }

    /// <summary>Исходный пакет: dpkg source / apk origin; иначе имя бинарного (или отрезок до -версия-rN у старого Alpine).</summary>
    private static string OsvPackageName(VersionItem i)
    {
        if (i.SourcePackage.Length > 0 && !i.SourcePackage.EndsWith(".src.rpm", StringComparison.Ordinal))
            return i.SourcePackage;
        if (i.PackageVersion.Length > 0) return i.Package;
        // раньше apk писал в Package целиком «nginx-1.30.6-r1»
        var m = AlpineOwned().Match(i.Package);
        return m.Success ? m.Groups[1].Value : i.Package;
    }

    private static string OsvPackageVersion(VersionItem i)
    {
        if (i.PackageVersion.Length > 0) return i.PackageVersion;
        var m = AlpineOwned().Match(i.Package);
        return m.Success ? m.Groups[2].Value : "";
    }

    [GeneratedRegex(@"^(.+)-([0-9].*-r[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex AlpineOwned();

    private static async Task<string> Osv(PlanInfo p, List<(string Id, double Score, bool Net, string Title, string Fix, Evr FixEvr)> open, Ctx ctx)
    {
        var query = "{\"queries\":[{\"package\":{\"name\":" + JsonEsc(p.Src) + ",\"ecosystem\":" + JsonEsc(p.Eco)
                    + "},\"version\":" + JsonEsc(p.Version) + "}]}";
        var f = await Get($"osv-q-{p.Eco}-{p.Src}-{p.Version}", "https://api.osv.dev/v1/querybatch", ctx, postBody: query);
        if (f.Body is null) return $"OSV недоступна: {f.Error}";

        var ids = new List<string>();
        using (var doc = JsonDocument.Parse(f.Body))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !Prop(doc.RootElement, "results", out var results))
                return "ответ OSV не разобран";
            foreach (var res in Arr(results))
            {
                if (!Prop(res, "vulns", out var vulns)) continue;
                foreach (var v in Arr(vulns))
                {
                    var id = Str(v, "id");
                    if (id.Length > 0) ids.Add(id);
                }
            }
        }

        // *CVE-* — сразу; DSA/USN/DLA/GHSA — читаем запись и берём CVE из aliases (если такой CVE ещё нет в выдаче)
        ids = ids.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return "";

        using var gate = new SemaphoreSlim(4);
        var details = await Task.WhenAll(ids.Select(async id =>
        {
            await gate.WaitAsync(ctx.Token);
            try { return (Id: id, f: await Get($"osv-v-{id}", $"https://api.osv.dev/v1/vulns/{Uri.EscapeDataString(id)}", ctx)); }
            finally { gate.Release(); }
        }));

        var pendingNvd = new List<(string Cve, int Index)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // сначала записи *CVE-* (в них оценка и исправление по пакету дистрибутива), потом advisory с aliases
        foreach (var (id, fetched) in details.OrderBy(d => CveIdOf(d.Id).Length > 0 ? 0 : 1))
        {
            var direct = CveIdOf(id);
            if (fetched.Body is null)
            {
                if (direct.Length > 0 && seen.Add(direct)) open.Add((direct, 0, false, "", "нет ответа OSV — проверить вручную", default));
                continue;
            }

            using var doc = JsonDocument.Parse(fetched.Body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                if (direct.Length > 0 && seen.Add(direct)) open.Add((direct, 0, false, "", "ответ OSV не разобран — проверить вручную", default));
                continue;
            }

            var cves = direct.Length > 0 ? [direct] : OsvAliasCves(root);
            if (cves.Count == 0) continue;

            var title = Trim(Str(root, "summary"));
            if (title.Length == 0 && Prop(root, "details", out var det) && det.ValueKind == JsonValueKind.String)
                title = Trim(det.GetString() ?? "");

            var (score, net) = OsvSeverity(root);
            var fix = OsvFixedIn(root, p.Eco, p.Src);
            var fixText = fix.Length > 0 ? $"исправлено в {fix}" : "исправления нет";
            foreach (var cve in cves)
            {
                if (!seen.Add(cve)) continue;
                open.Add((cve, score, net, title, fixText, default));
                if (score <= 0) pendingNvd.Add((cve, open.Count - 1));
            }
        }

        // В OSV обычно только вектор CVSS без числа — число берём из NVD по CVE (тот же кэш Get)
        var noScore = 0;
        foreach (var (cve, idx) in pendingNvd)
        {
            var (score, net, got) = await NvdScoreById(cve, ctx);
            if (!got) { noScore++; continue; }
            if (score <= 0 && !net) continue;
            var cur = open[idx];
            open[idx] = (cur.Id, score > 0 ? score : cur.Score, net || cur.Net, cur.Title, cur.Fix, cur.FixEvr);
        }

        // без оценки срочность по CVSS не определить — честно сказать, а не считать 0
        return noScore > 0 ? $"оценка CVSS не получена для {noScore} CVE (NVD не ответила)" : "";
    }

    /// <summary>CVE из aliases/upstream записи OSV (для DSA/USN/DLA/GHSA).</summary>
    private static List<string> OsvAliasCves(JsonElement root)
    {
        var list = new List<string>();
        foreach (var key in new[] { "aliases", "upstream" })
        {
            if (!Prop(root, key, out var arr)) continue;
            foreach (var a in Arr(arr))
                if (a.ValueKind == JsonValueKind.String && a.GetString() is { } s && CveIdOf(s) is { Length: > 0 } c && !list.Contains(c))
                    list.Add(c);
        }
        return list;
    }

    /// <summary>ALPINE-CVE-2025-23419 / DEBIAN-CVE-… / UBUNTU-CVE-… / CVE-… → CVE-…; иначе пусто (DSA/USN).</summary>
    private static string CveIdOf(string osvId)
    {
        if (osvId.StartsWith("CVE-", StringComparison.Ordinal)) return osvId;
        var m = Regex.Match(osvId, @"(?:^|-)(CVE-\d{4}-\d+)$", RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value : "";
    }

    private static (double Score, bool Net) OsvSeverity(JsonElement root)
    {
        if (!Prop(root, "severity", out var sev)) return (0, false);
        double score = 0;
        var net = false;
        foreach (var s in Arr(sev))
        {
            var type = Str(s, "type");
            var raw = Str(s, "score");
            if (raw.Length == 0) continue;
            if (raw.StartsWith("CVSS:", StringComparison.OrdinalIgnoreCase))
            {
                if (raw.Contains("AV:N", StringComparison.Ordinal)) net = true;
                // число по вектору CVSS 3.x — без запроса в NVD (там 5 запросов за 30 с)
                if (raw.StartsWith("CVSS:3.", StringComparison.Ordinal) && Cvss3Score(raw) is { } v && v > score) score = v;
                continue;
            }
            if ((type.StartsWith("CVSS", StringComparison.OrdinalIgnoreCase) || type.Length == 0)
                && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > score)
                score = d;
        }
        return (score, net);
    }

    /// <summary>Базовая оценка CVSS 3.x по вектору (формула FIRST, спецификация 3.1); вектор не разобран — null.</summary>
    internal static double? Cvss3Score(string vector)
    {
        var m = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in vector.Split('/').Skip(1))
        {
            var kv = part.Split(':', 2);
            if (kv.Length == 2) m[kv[0]] = kv[1];
        }
        string G(string k) => m.TryGetValue(k, out var x) ? x : "";
        var changed = G("S") == "C";
        double? av = G("AV") switch { "N" => 0.85, "A" => 0.62, "L" => 0.55, "P" => 0.2, _ => null };
        double? ac = G("AC") switch { "L" => 0.77, "H" => 0.44, _ => null };
        double? pr = G("PR") switch { "N" => 0.85, "L" => changed ? 0.68 : 0.62, "H" => changed ? 0.5 : 0.27, _ => null };
        double? ui = G("UI") switch { "N" => 0.85, "R" => 0.62, _ => null };
        static double? Cia(string s) => s switch { "H" => 0.56, "L" => 0.22, "N" => 0, _ => null };
        var c = Cia(G("C")); var i = Cia(G("I")); var a = Cia(G("A"));
        if (av is null || ac is null || pr is null || ui is null || c is null || i is null || a is null || G("S") is not ("U" or "C"))
            return null;
        var iss = 1 - (1 - c.Value) * (1 - i.Value) * (1 - a.Value);
        var impact = changed ? 7.52 * (iss - 0.029) - 3.25 * Math.Pow(iss - 0.02, 15) : 6.42 * iss;
        if (impact <= 0) return 0;
        var expl = 8.22 * av.Value * ac.Value * pr.Value * ui.Value;
        var raw = changed ? Math.Min(1.08 * (impact + expl), 10) : Math.Min(impact + expl, 10);
        var n = (long)Math.Round(raw * 100000);
        return n % 10000 == 0 ? n / 100000.0 : (Math.Floor(n / 10000.0) + 1) / 10.0;
    }

    /// <summary>Версия, где дистрибутив закрыл CVE, из ranges[].events[].fixed для нашего ecosystem и пакета.</summary>
    private static string OsvFixedIn(JsonElement root, string eco, string pkg)
    {
        if (!Prop(root, "affected", out var aff)) return "";
        foreach (var a in Arr(aff))
        {
            if (!Prop(a, "package", out var package)) continue;
            if (!Str(package, "name").Equals(pkg, StringComparison.Ordinal)) continue;
            var aEco = Str(package, "ecosystem");
            if (aEco.Length > 0 && !aEco.Equals(eco, StringComparison.Ordinal)) continue;
            if (!Prop(a, "ranges", out var ranges)) continue;
            foreach (var rg in Arr(ranges))
            {
                if (!Prop(rg, "events", out var events)) continue;
                foreach (var ev in Arr(events))
                {
                    var fixedVer = Str(ev, "fixed");
                    if (fixedVer.Length > 0) return fixedVer;
                }
            }
        }
        return "";
    }

    /// <summary>Число CVSS и AV:N из NVD по номеру CVE (кэш nvd-id-CVE-…).</summary>
    /// <remarks>Got = false — NVD не ответила или ответ не разобран (оценки нет не потому, что её нет в базе).</remarks>
    private static async Task<(double Score, bool Net, bool Got)> NvdScoreById(string cveId, Ctx ctx)
    {
        var url = "https://services.nvd.nist.gov/rest/json/cves/2.0?cveId=" + Uri.EscapeDataString(cveId);
        var f = await Get("nvd-id-" + cveId, url, ctx, nvd: true);
        if (f.Body is null) return (0, false, false);
        try
        {
            using var doc = JsonDocument.Parse(f.Body);
            if (!Prop(doc.RootElement, "vulnerabilities", out var vs)) return (0, false, false);
            foreach (var v in Arr(vs))
            {
                if (!Prop(v, "cve", out var c)) continue;
                var (s, n) = NvdScore(c);
                return (s, n, true);
            }
            return (0, false, true);
        }
        catch (JsonException) { }
        return (0, false, false);
    }

    private static string JsonEsc(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
