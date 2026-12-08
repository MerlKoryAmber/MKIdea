using LinuxOps.Models;
using LinuxOps.Services;

namespace LinuxOps.Web.Services.Net;

/// <summary>Проверка прошивки сетевого устройства → VersionReport + CVE через CveCheck.</summary>
public static class NetFirmwareCheck
{
    public static VersionReport Run(HostConfig cfg, string vendor, CancellationToken ct)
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
                StateText = info.Display + (info.CveCaveat.Length > 0 ? " · " + info.CveCaveat : ""),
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
        CveCheck.Run(report, ct);
        // подсказка про ограничение NVD на строках F5 / Check Point
        if (info.CveCaveat.Length > 0)
            foreach (var i in report.Items)
                if (i.Note.Length == 0) i.Note = info.CveCaveat;
        return report;
    }

    public static FleetSnapshot ToFleet(StoredHost h, VersionReport r, string who, string osLabel)
    {
        var snap = FleetSnapshot.From(h, r, who);
        // в Summary уже продукты; для вкладки OS-подпись — через Host title не трогаем
        if (osLabel.Length > 0 && snap.Summary.Length > 0)
            snap.Summary = osLabel + " · " + snap.Summary;
        else if (osLabel.Length > 0)
            snap.Summary = osLabel;
        return snap;
    }
}
