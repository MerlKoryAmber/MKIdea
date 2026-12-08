using LinuxOps.Services.Net;

namespace LinuxOps.Web.Services;

/// <summary>Расписание снимков конфигураций сетевых устройств.</summary>
public sealed record NetConfigSchedule(bool Enabled, string Time, int KeepDays);

/// <summary>Фон: раз в сутки снимает конфиги всех сетевых хостов; чистит старые версии.</summary>
public sealed class NetConfigCheck(WebStore store, HostLocks locks, AuditLog audit, ILogger<NetConfigCheck> log) : BackgroundService
{
    public const string Who = "расписание";
    private int _running;

    public bool Running => Volatile.Read(ref _running) == 1;
    public string LastText => store.GetSetting("netcfg.last") ?? "";

    public NetConfigSchedule Load() => new(
        store.GetSetting("netcfg.enabled") == "1",
        FleetCheck.ValidTime(store.GetSetting("netcfg.time")) ?? "04:00",
        int.TryParse(store.GetSetting("netcfg.days"), out var d) ? Math.Clamp(d, 1, 3650) : 365);

    public void Save(NetConfigSchedule s, string who)
    {
        store.PutSetting("netcfg.enabled", s.Enabled ? "1" : "0");
        store.PutSetting("netcfg.time", FleetCheck.ValidTime(s.Time) ?? "04:00");
        store.PutSetting("netcfg.days", Math.Clamp(s.KeepDays, 1, 3650).ToString());
        if (s.Enabled && FleetCheck.ValidTime(s.Time) is { } t && DateTime.Now >= DateTime.Now.Date + TimeOnly.ParseExact(t, "HH:mm").ToTimeSpan())
            store.PutSetting("netcfg.day", DateTime.Now.ToString("yyyy-MM-dd"));
        audit.Write(who, "настройки: конфиги устройств",
            s.Enabled ? $"ежедневно в {s.Time}, хранить {s.KeepDays} дн." : "выключено");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                var s = Load();
                if (!s.Enabled) continue;
                var now = DateTime.Now;
                var due = now.Date + TimeOnly.ParseExact(s.Time, "HH:mm").ToTimeSpan();
                var today = now.ToString("yyyy-MM-dd");
                if (now < due || store.GetSetting("netcfg.day") == today) continue;
                store.PutSetting("netcfg.day", today);
                await Run(Who, s.KeepDays, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.LogError(ex, "снимки конфигов по расписанию"); }
        }
    }

    public bool RunNow(string pressedBy)
    {
        if (Running) return false;
        audit.Write(pressedBy, "конфиги устройств: запущены вручную", "снимки идут от имени «" + Who + "»");
        var s = Load();
        _ = Task.Run(async () =>
        {
            try { await Run(Who, s.KeepDays, CancellationToken.None); }
            catch (Exception ex) { log.LogError(ex, "снимки конфигов"); }
        });
        return true;
    }

    private async Task Run(string who, int keepDays, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        var got = new List<string>();
        try
        {
            var hosts = store.LoadHosts().Where(h => h.IsNetwork).ToList();
            if (hosts.Count == 0) { Finish(who, "сетевых устройств нет"); return; }
            var keys = hosts.GroupBy(h => HostLocks.Key(h.Config.Host, h.Config.Port), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            got = locks.TryLock(keys.Keys, who, "Снимок конфигов устройств", out var busy);
            var free = hosts.Where(h => got.Contains(HostLocks.Key(h.Config.Host, h.Config.Port), StringComparer.OrdinalIgnoreCase)).ToList();
            int neu = 0, same = 0, fail = 0;
            string? lastStateKey = null;
            foreach (var h in free)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var cfg = store.ForConnect(h);
                    var enable = store.SecretOf(h.Id, "enable");
                    var body = await Task.Run(() => NetSsh.ReadConfig(cfg, h.NetVendor, enable), ct);
                    var norm = NetConfigNorm.Normalize(h.NetVendor, body);
                    var hash = NetConfigNorm.Hash(norm);
                    var snap = store.AddNetConfigIfChanged(h.Id, who, body, hash);
                    if (snap is null) same++;
                    else
                    {
                        neu++;
                        audit.Write(who, "конфиг: снимок", $"{h.Config.Title}: версия {snap.Id}");
                    }
                    // смена состояния «ошибка ↔ ок» — в аудит; ежедневное «без изменений» — нет
                    lastStateKey = "netcfg.state:" + h.Id;
                    var prev = store.GetSetting(lastStateKey) ?? "";
                    if (prev == "err") audit.Write(who, "конфиг: снова ок", h.Config.Title);
                    store.PutSetting(lastStateKey, "ok");
                }
                catch (Exception ex)
                {
                    fail++;
                    store.SetNetConfigError(h.Id, ex.Message);
                    var prev = store.GetSetting("netcfg.state:" + h.Id) ?? "";
                    if (prev != "err")
                        audit.Write(who, "конфиг: ошибка снимка", $"{h.Config.Title}: {ex.Message}");
                    store.PutSetting("netcfg.state:" + h.Id, "err");
                }
            }
            var purged = store.PurgeNetConfigs(keepDays);
            Finish(who, $"новых {neu}, без изменений {same}" + (fail > 0 ? $", ошибок {fail}" : "")
                + (busy.Count > 0 ? $", заняты {busy.Count}" : "")
                + (purged > 0 ? $", удалено старых {purged}" : ""));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Finish(who, "ошибка: " + ex.Message);
        }
        finally
        {
            if (got.Count > 0) locks.Release(got);
            Volatile.Write(ref _running, 0);
        }
    }

    private void Finish(string who, string text)
    {
        store.PutSetting("netcfg.last", $"{DateTime.Now:yyyy-MM-dd HH:mm} · {who} · {text}");
        audit.Write(who, "конфиги устройств: итог", text);
    }
}
