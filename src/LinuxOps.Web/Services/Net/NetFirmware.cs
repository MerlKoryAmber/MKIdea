using System.Text.RegularExpressions;

namespace LinuxOps.Web.Services.Net;

/// <summary>Разобранная версия прошивки сетевого устройства.</summary>
public sealed class NetFirmwareInfo
{
    public string Vendor { get; init; } = "";
    /// <summary>ios / ios-xe / nx-os / big-ip / gaia.</summary>
    public string OsFamily { get; init; } = "";
    public string Version { get; init; } = "";
    /// <summary>Jumbo Hotfix Check Point (число), иначе пусто.</summary>
    public string Hotfix { get; init; } = "";
    /// <summary>Включённые модули F5 (ltm, asm, …) — для CPE.</summary>
    public List<string> Modules { get; init; } = new();
    /// <summary>Строка для UI и Fleet: «Cisco IOS XE 17.9.4a».</summary>
    public string Display { get; init; } = "";
    /// <summary>Ключ продукта для CveCheck / NvdCpes.</summary>
    public string CveProduct { get; init; } = "";
    /// <summary>Подсказка: NVD не учитывает Jumbo / инженерные сборки.</summary>
    public string CveCaveat { get; init; } = "";
}

/// <summary>Разбор вывода show version / tmsh / clish — unit-тесты на образцах.</summary>
public static class NetFirmware
{
    public static NetFirmwareInfo? Parse(string vendor, string versionText, string? provisionText = null)
    {
        vendor = vendor.Trim().ToLowerInvariant();
        return vendor switch
        {
            "cisco" => ParseCisco(versionText),
            "f5" => ParseF5(versionText, provisionText ?? ""),
            "checkpoint" => ParseCheckpoint(versionText),
            _ => null
        };
    }

    public static NetFirmwareInfo? ParseCisco(string text)
    {
        var isNx = text.Contains("NXOS", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("Nexus Operating System", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("kickstart:", StringComparison.OrdinalIgnoreCase);
        if (isNx)
        {
            var nx = Regex.Match(text, @"(?:system:\s*version|System version:|NXOS:\s*version)\s+(\S+)", RegexOptions.IgnoreCase);
            if (nx.Success)
            {
                var v = nx.Groups[1].Value.Trim().TrimEnd(',');
                return Info("cisco", "nx-os", v, "Cisco NX-OS " + v, "cisco-nx-os");
            }
        }

        var xe = Regex.Match(text, @"Cisco IOS XE Software[^\r\n]*Version\s+(\S+)", RegexOptions.IgnoreCase);
        if (!xe.Success)
            xe = Regex.Match(text, @"IOS[- ]?XE[^\r\n]*Version\s+(\S+)", RegexOptions.IgnoreCase);
        if (!xe.Success && text.Contains("IOS-XE", StringComparison.OrdinalIgnoreCase))
            xe = Regex.Match(text, @"Version\s+(\d+\.\d+\.\d+[A-Za-z0-9]*)", RegexOptions.IgnoreCase);
        if (xe.Success)
        {
            var v = xe.Groups[1].Value.Trim().TrimEnd(',');
            return Info("cisco", "ios-xe", v, "Cisco IOS XE " + v, "cisco-ios-xe");
        }

        var ios = Regex.Match(text, @"Cisco IOS Software[^\r\n]*Version\s+(\S+)", RegexOptions.IgnoreCase);
        if (!ios.Success)
            ios = Regex.Match(text, @"IOS\s+\(tm\).*?Version\s+(\S+)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (ios.Success)
        {
            var v = ios.Groups[1].Value.Trim().TrimEnd(',');
            return Info("cisco", "ios", v, "Cisco IOS " + v, "cisco-ios");
        }

        return null;
    }

    public static NetFirmwareInfo? ParseF5(string versionText, string provisionText)
    {
        var m = Regex.Match(versionText, @"Version\s+(\d+\.\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(versionText, @"BIG-IP\s+(\d+\.\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var v = m.Groups[1].Value.Trim();
        var modules = new List<string>();
        foreach (Match pm in Regex.Matches(provisionText, @"sys provision (\w+)\s*\{[^}]*level\s+(\w+)", RegexOptions.IgnoreCase))
        {
            var mod = pm.Groups[1].Value.ToLowerInvariant();
            var level = pm.Groups[2].Value.ToLowerInvariant();
            if (level is "nominal" or "dedicated" or "minimum") modules.Add(mod);
        }
        if (modules.Count == 0) modules.Add("ltm");
        return new NetFirmwareInfo
        {
            Vendor = "f5", OsFamily = "big-ip", Version = v, Modules = modules,
            Display = "F5 BIG-IP " + v,
            CveProduct = "f5-big-ip-" + modules[0],
            CveCaveat = "NVD не различает инженерные сборки F5 — возможны ложные срабатывания."
        };
    }

    public static NetFirmwareInfo? ParseCheckpoint(string text)
    {
        var m = Regex.Match(text, @"Product version\s*[:=]\s*(R?\d+(?:\.\d+)*)", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(text, @"\b(R\d+(?:\.\d+)*)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var major = m.Groups[1].Value;
        var ver = major.StartsWith("R", StringComparison.OrdinalIgnoreCase) ? major : "R" + major;
        var hot = "";
        var jm = Regex.Match(text, @"Jumbo Hotfix[^\r\n]*?\bTake\s+(\d+)|\bTake_(\d+)\b|Hotfix\s+(\d+)", RegexOptions.IgnoreCase);
        if (jm.Success)
            hot = jm.Groups[1].Success ? jm.Groups[1].Value : jm.Groups[2].Success ? jm.Groups[2].Value : jm.Groups[3].Value;
        var display = "Check Point Gaia " + ver + (hot.Length > 0 ? " (Jumbo " + hot + ")" : "");
        return new NetFirmwareInfo
        {
            Vendor = "checkpoint", OsFamily = "gaia", Version = ver.ToLowerInvariant(), Hotfix = hot,
            Display = display, CveProduct = "checkpoint-gaia",
            CveCaveat = "NVD не учитывает Jumbo Hotfix Check Point — возможны ложные срабатывания."
        };
    }

    /// <summary>Продукты для CveCheck: основной + модули F5.</summary>
    public static IEnumerable<(string Product, string Version)> CveTargets(NetFirmwareInfo info)
    {
        if (info.Vendor == "f5")
        {
            foreach (var mod in info.Modules.Distinct(StringComparer.OrdinalIgnoreCase))
                yield return ("f5-big-ip-" + mod.ToLowerInvariant(), info.Version);
            yield break;
        }
        yield return (info.CveProduct, info.Version);
    }

    private static NetFirmwareInfo Info(string vendor, string family, string version, string display, string product) => new()
    {
        Vendor = vendor, OsFamily = family, Version = version, Display = display, CveProduct = product
    };
}
