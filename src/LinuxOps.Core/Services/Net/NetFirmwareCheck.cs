using LinuxOps.Models;

namespace LinuxOps.Services.Net;

/// <summary>Проверка прошивки сетевого устройства → VersionReport + CVE через CveCheck.</summary>
public static class NetFirmwareCheck
{
    /// <param name="cve">false — галка «Сверить с базами CVE» снята: в NVD не ходить, как и для Linux.</param>
    public static VersionReport Run(HostConfig cfg, string vendor, CancellationToken ct, bool cve = true)
    {
        var info = NetSsh.ReadFirmware(cfg, vendor);
        var report = new VersionReport
        {
            Host = cfg.Title,
            PackageManager = "firmware",
            Os = { [""] = info.Display }
        };
        foreach (var (product, version) in NetFirmware.CveTargets(info))
        {
            var item = new VersionItem
            {
                Product = product,
                Version = version,
                Path = "firmware",
                StateText = "прошивка" + (info.CveCaveat.Length > 0 ? " · " + info.CveCaveat : ""), // имя и версия уже в строке
                Note = info.CveCaveat,
                Severity = "ok"
            };
            report.Items.Add(item);
        }
        if (report.Items.Count == 0)
        {
            report.Items.Add(new VersionItem
            {
                Product = info.CveProduct, Version = info.Version, Path = "firmware",
                StateText = info.Display, Severity = "none"
            });
        }
        if (!cve)
        {
            report.CveOff = true;
            return report;
        }
        CveCheck.Run(report, ct);
        if (info.CveCaveat.Length > 0)
            foreach (var i in report.Items)
                if (i.Note.Length == 0) i.Note = info.CveCaveat;
        return report;
    }
}
