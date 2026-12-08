using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>Actions → «Сменить IP…»: проверка и смена IPv4 одного Linux-хоста.</summary>
public sealed partial class WebSession
{
    /// <summary>«Проверить» — только чтение (+ занятость нового адреса). Нужно Dry-run на хосте.</summary>
    public async Task<ChangeIpProbe?> ProbeChangeIpAsync(StoredHost host, string? newAddress, CancellationToken ct = default)
    {
        if (!AllowedOn(Perm.RunCheck, host, "смена IP: проверка")) return null;
        if (host.IsWindows || host.IsNetwork)
        {
            Warn("Смена IP — только для хостов Linux.");
            return null;
        }
        WebPrompts.Channel.Value = Prompts;
        var cfg = _store.ForConnect(host);
        return await ChangeIp.ProbeAsync(cfg, newAddress, ct);
    }

    /// <summary>«Применить» — право RunApply, хост под замком на всё время, включая переподключение.</summary>
    public async Task ChangeIpAsync(StoredHost host, ChangeIpProbe probe, ChangeIpRequest request)
    {
        const string what = "смена IP";
        if (!AllowedOn(Perm.RunApply, host, what)) return;
        if (host.IsWindows || host.IsNetwork) { Warn("Смена IP — только для хостов Linux."); return; }

        var inventory = Hosts.Where(h => !ReferenceEquals(h, host)).Select(h => h.Config.Host);
        var err = ChangeIp.ValidateRequest(request, probe, inventory);
        if (err is not null) { Warn(err); return; }

        Results.Clear();
        Selected = null;
        StartRunning("смена IP…");
        var oldIp = host.Config.Host;
        var newIp = request.NewAddress.Trim();
        _audit.Write(Who, "хост: смена IP", $"{host.Config.Title}: {oldIp} → {newIp}");

        WebPrompts.Channel.Value = Prompts;
        var key = HostLocks.Key(host.Config.Host, host.Config.Port);
        var got = _locks.TryLock([key], Who, what, out var busy);
        try
        {
            if (busy.Count > 0)
            {
                var by = busy[0].By;
                Results.Add(PlanRunner.MakeRow("WARN", host.Config.Title + " · занят",
                    $"занят: {by.Who}, {by.What}, с {by.Since:HH:mm:ss}", "", ok: true));
                RunStatus = "хост занят";
                return;
            }

            var cfg = _store.ForConnect(host);
            var progress = new Progress<string>(s =>
            {
                _statusBase = s;
                RunStatus = s;
                Notify();
            });

            ChangeIpOutcome outcome;
            try
            {
                outcome = await ChangeIp.ApplyAsync(cfg, probe, request, progress, _runCts!.Token);
            }
            catch (OperationCanceledException)
            {
                RunStatus = "отменено";
                return;
            }
            catch (Exception ex)
            {
                outcome = new ChangeIpOutcome
                {
                    Ok = false,
                    OldAddress = oldIp,
                    NewAddress = newIp,
                    Summary = ex.Message,
                    Detail = ChangeIp.Reminder
                };
            }

            if (outcome.Ok)
            {
                host.Config.Host = newIp;
                _store.SaveHost(host);
                KnownHostsStore.Move(oldIp, host.Config.Port <= 0 ? 22 : host.Config.Port,
                    newIp, host.Config.Port <= 0 ? 22 : host.Config.Port);
            }

            var status = outcome.Ok ? "OK" : "FAIL";
            var preview = outcome.Summary;
            var detail = string.Join("\n", outcome.Changed) + "\n" + outcome.Detail;
            Results.Add(PlanRunner.MakeRow(status, host.Config.Title + " · смена IP", preview, detail, outcome.Ok));
            _store.AppendHistory([
                new HistoryEntry
                {
                    AtUtc = DateTime.UtcNow,
                    Mode = "change-ip",
                    Host = host.Config.Title,
                    Action = $"смена IP {oldIp} → {newIp}",
                    Status = status,
                    Preview = preview,
                    Detail = detail
                }
            ], Who);

            _audit.Write(Who, "хост: смена IP",
                $"{host.Config.Title}: {oldIp} → {newIp}; " +
                (outcome.Ok ? "удалось; " + string.Join(", ", outcome.Changed)
                    : outcome.RolledBack ? "откат на старый адрес" : "не удалось") +
                "; " + ChangeIp.Reminder);

            RunStatus = outcome.Ok ? "смена IP: готово" : "смена IP: " + outcome.Summary;
            await Dialogs.Info(outcome.Summary + "\n\n" + ChangeIp.Reminder, "Смена IP");
        }
        finally
        {
            _locks.Release(got);
            StopRunning();
            Notify();
        }
    }
}
