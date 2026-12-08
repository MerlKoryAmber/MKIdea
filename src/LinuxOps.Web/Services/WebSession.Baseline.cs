using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services;

/// <summary>Эталон хоста: снять / обновить / удалить / сравнить (Actions → «Эталон»).</summary>
public sealed partial class WebSession
{
    /// <summary>Кнопка «Эталон» — есть Dry-run хоть где-нибудь.</summary>
    public bool CanOpenBaseline => Can(Perm.RunCheck);

    /// <summary>Снять / обновить / удалить — «Применить» на всё (как базовые пользователи).</summary>
    public bool CanManageBaselines => CanOnFolder(Perm.RunApply, "");

    public List<BaselineRecord> ListBaselines() => _store.LoadBaselines();

    /// <summary>Снять снимок с хоста и сохранить эталон. replaceId — обновить существующий. null Error — ок.</summary>
    public async Task<(BaselineRecord? Rec, string? Error)> CaptureBaselineAsync(StoredHost host, string name, string? replaceId = null)
    {
        if (!CanManageBaselines)
            return (null, "Нужно право «Применить» на всё.");
        if (host.IsWindows || host.IsNetwork)
            return (null, "Хосты Windows пропускаются — эталон только для Linux.");
        name = name.Trim();
        if (name.Length == 0) return (null, "Укажите имя эталона.");

        WebPrompts.Channel.Value = Prompts;
        var key = HostLocks.Key(host.Config.Host, host.Config.Port);
        var got = _locks.TryLock([key], Who, "эталон: снять", out var busy);
        if (busy.Count > 0)
        {
            var by = busy[0].By;
            return (null, $"занят другим запуском: {by.Who}, {by.What}, с {by.Since:HH:mm:ss}");
        }
        try
        {
            var cfg = _store.ForConnect(host);
            var (snap, err) = await Task.Run(() => CollectSnapshot(cfg));
            if (err is not null) return (null, err);
            var rec = replaceId is null ? null : _store.GetBaseline(replaceId);
            if (replaceId is not null && rec is null) return (null, "Эталон уже удалён.");
            rec ??= new BaselineRecord { Id = Guid.NewGuid().ToString("N") };
            rec.Name = name;
            rec.SourceHostId = host.Id;
            rec.SourceHostTitle = host.Config.Title;
            rec.AtUtc = DateTime.UtcNow;
            rec.Who = Who;
            rec.SnapshotJson = Baseline.ToJson(snap!);
            _store.SaveBaseline(rec);
            var verb = replaceId is null ? "снят" : "обновлён";
            _audit.Write(Who, "эталон: " + verb, $"{rec.Name}, хост {rec.SourceHostTitle}");
            return (rec, null);
        }
        finally
        {
            _locks.Release(got);
        }
    }

    /// <summary>null — удалён; иначе текст ошибки.</summary>
    public string? DeleteBaseline(string id)
    {
        if (!CanManageBaselines) return "Нужно право «Применить» на всё.";
        var rec = _store.GetBaseline(id);
        if (rec is null) return "Эталон уже удалён.";
        _store.DeleteBaseline(id);
        _audit.Write(Who, "эталон: удалён", $"{rec.Name}, хост {rec.SourceHostTitle}");
        return null;
    }

    /// <summary>
    /// Сравнить эталон с хостами. Без права Dry-run — пропуск с пометкой.
    /// Последнее сравнение по хостам не храним: итог живёт в окне до закрытия.
    /// </summary>
    public async Task<List<HostCompareRow>> CompareBaselineAsync(
        string baselineId, IReadOnlyList<StoredHost> hosts, bool packagesIgnoreVersions,
        IProgress<string>? progress, CancellationToken ct)
    {
        var rows = new List<HostCompareRow>();
        var rec = _store.GetBaseline(baselineId);
        if (rec is null)
        {
            rows.Add(new HostCompareRow { HostTitle = "—", Error = "Эталон не найден." });
            return rows;
        }
        var baseline = Baseline.FromJson(rec.SnapshotJson);
        if (baseline is null)
        {
            rows.Add(new HostCompareRow { HostTitle = "—", Error = "Снимок эталона повреждён." });
            return rows;
        }

        var todo = new List<StoredHost>();
        foreach (var h in hosts)
        {
            if (h.IsWindows || h.IsNetwork)
            {
                rows.Add(new HostCompareRow { HostTitle = h.Config.Title, Error = h.IsNetwork ? "сетевое устройство — пропущено" : "Windows — пропущен" });
                continue;
            }
            if (!CanOn(Perm.RunCheck, h))
            {
                rows.Add(new HostCompareRow { HostTitle = h.Config.Title, Error = "нет права Dry-run — пропущен" });
                continue;
            }
            todo.Add(h);
        }

        var keys = todo.Select(h => HostLocks.Key(h.Config.Host, h.Config.Port)).ToList();
        var got = _locks.TryLock(keys, Who, "эталон: сравнение " + rec.Name, out var busy);
        foreach (var (key, by) in busy)
        {
            var h = todo.FirstOrDefault(x => string.Equals(HostLocks.Key(x.Config.Host, x.Config.Port), key, StringComparison.OrdinalIgnoreCase));
            rows.Add(new HostCompareRow
            {
                HostTitle = h?.Config.Title ?? key,
                Error = $"занят другим запуском: {by.Who}, {by.What}, с {by.Since:HH:mm:ss}"
            });
        }
        var free = todo.Where(h => got.Contains(HostLocks.Key(h.Config.Host, h.Config.Port), StringComparer.OrdinalIgnoreCase)).ToList();

        WebPrompts.Channel.Value = Prompts;
        var done = 0;
        var total = free.Count;
        try
        {
            foreach (var h in free)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                progress?.Report($"хост {done} из {total}: {h.Config.Title}");
                try
                {
                    var cfg = _store.ForConnect(h);
                    var (snap, err) = await Task.Run(() => CollectSnapshot(cfg), ct);
                    if (err is not null)
                    {
                        rows.Add(new HostCompareRow { HostTitle = h.Config.Title, Error = err });
                        continue;
                    }
                    var cmp = Baseline.Compare(baseline, snap!, packagesIgnoreVersions);
                    rows.Add(new HostCompareRow
                    {
                        HostTitle = h.Config.Title,
                        DistroWarning = cmp.DistroWarning,
                        Diffs = cmp.Diffs
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    rows.Add(new HostCompareRow { HostTitle = h.Config.Title, Error = ex.Message });
                }
            }
        }
        finally
        {
            _locks.Release(got);
        }

        var mismatch = rows.Count(r => r.Diffs.Count > 0);
        _audit.Write(Who, "эталон: сравнение", $"{rec.Name}, хостов {rows.Count}, с расхождениями {mismatch}");
        return rows;
    }

    /// <summary>Хосты Linux в папке и во вложенных (пустой id — все видимые Linux).</summary>
    public List<StoredHost> LinuxHostsInFolder(string folderId)
        => folderId.Length == 0
            ? LinuxHosts.ToList()
            : LinuxHosts.Where(h => h.Config.FolderId == folderId || Under(h.Config.FolderId, folderId)).ToList();

    private static (HostSnapshot? Snap, string? Error) CollectSnapshot(HostConfig cfg)
    {
        try
        {
            using var ssh = SshRunner.Connect(cfg);
            var action = new ActionDefinition { Id = "baseline-collect", Privilege = "sudo/root", TimeoutSeconds = Baseline.TimeoutSeconds };
            var result = ssh.Run("baseline-collect", Baseline.CollectScript, Baseline.TimeoutSeconds,
                SshRunner.NeedsSudo(cfg, action), cfg);
            if (result.ExitCode != 0)
            {
                var msg = FirstLine(result.StdErr) ?? FirstLine(result.StdOut) ?? $"exit {result.ExitCode}";
                return (null, msg);
            }
            return (Baseline.Parse(result.StdOut), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
    }
}
