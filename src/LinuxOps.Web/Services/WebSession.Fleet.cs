namespace LinuxOps.Web.Services;

/// <summary>Vulnerabilities: отметки «Не касается нас» — с правом на хост, причиной и записью в аудит.</summary>
public sealed partial class WebSession
{
    public bool CanAccept(string hostId) =>
        Hosts.FirstOrDefault(h => h.Id == hostId) is { } h && CanOn(Auth.Perm.FleetAccept, h);

    /// <summary>Отметить CVE строки (пустая строка в списке — вся строка). false — нет права или причины.</summary>
    public bool Accept(FleetSnapshot s, FleetItem i, IReadOnlyList<string> cves, string reason)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length == 0 || cves.Count == 0 || !CanAccept(s.HostId)) return false;
        _store.AddAccepts(s.HostId, i, cves, reason, Who);
        var what = string.Join(", ", cves.Select(c => c.Length == 0 ? "вся строка" : c));
        _audit.Write(Who, "Vulnerabilities: не касается нас",
            $"{s.Host}: {(i.Where == "хост" ? "" : i.Where + ": ")}{i.Product} {i.Version} — {what}; причина: {reason}");
        return true;
    }

    public bool Unaccept(FleetSnapshot s, FleetAccept a)
    {
        if (a.HostId != s.HostId || !CanAccept(s.HostId)) return false;
        _store.DeleteAccept(a.Id);
        _audit.Write(Who, "Vulnerabilities: отметка снята",
            $"{s.Host}: {(a.Where == "хост" ? "" : a.Where + ": ")}{a.Product} {a.Version} — {(a.Cve.Length == 0 ? "вся строка" : a.Cve)} (отмечал {a.Who} {a.At:dd.MM.yyyy HH:mm}: {a.Reason})");
        return true;
    }
}
