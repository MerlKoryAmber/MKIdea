using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Services.Projects;

namespace LinuxOps.Web.Services;

/// <summary>
/// Проверки проектов — одна очередь на сервис: идёт на сервере и не зависит от открытой вкладки, ход видят все.
/// Развёртывания читаются только на хостах, где у запустившего есть право на опрос; ключи хостов — уже подтверждённые.
/// </summary>
public sealed class ProjectChecks(WebStore store, AuditLog audit, ILogger<ProjectChecks> log)
{
    private sealed record Job(string Key, string Repo, string Who, HashSet<string> HostIds);

    private readonly object _gate = new();
    private readonly LinkedList<Job> _queue = new();
    private Job? _current;
    private string _step = "";
    private CancellationTokenSource? _cts;
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ход или список изменились (из фонового потока).</summary>
    public event Action? Changed;

    public bool Busy { get { lock (_gate) return _current is not null; } }

    public string Status
    {
        get
        {
            lock (_gate)
                return _current is null ? "" : $"{_current.Repo}: {_step}" + (_queue.Count > 0 ? $" · в очереди: {_queue.Count}" : "");
        }
    }

    /// <summary>Ход по проекту: шаг, «в очереди» или пусто.</summary>
    public string Progress(string key)
    {
        lock (_gate)
            return Same(_current?.Key, key) ? _step : _queue.Any(j => Same(j.Key, key)) ? "в очереди" : "";
    }

    /// <summary>Почему последняя проверка не удалась; пусто — удалась или не было (хранится до перезапуска службы).</summary>
    public string Error(string key) { lock (_gate) return _errors.GetValueOrDefault(key, ""); }

    /// <summary>Поставить в очередь; уже стоящие и проверяемый не дублируются. Возвращает, сколько добавлено.</summary>
    public int Enqueue(IEnumerable<ProjectConfig> projects, string who, IEnumerable<string> hostIds)
    {
        var hosts = hostIds.ToHashSet(StringComparer.Ordinal);
        var added = new List<string>();
        lock (_gate)
        {
            foreach (var p in projects)
            {
                if (Same(_current?.Key, p.Key) || _queue.Any(j => Same(j.Key, p.Key))) continue;
                _queue.AddLast(new Job(p.Key, p.Repo, who, hosts));
                added.Add(p.Repo);
            }
            if (added.Count == 0) return 0;
            if (_cts is null)
            {
                _cts = new CancellationTokenSource();
                Next();
                _ = Task.Run(Work);
            }
        }
        audit.Write(who, "проекты: проверка", string.Join(", ", added));
        Changed?.Invoke();
        return added.Count;
    }

    /// <summary>Остановить текущую и очистить очередь.</summary>
    public void Cancel(string who)
    {
        lock (_gate)
        {
            if (_cts is null) return;
            _queue.Clear();
            _cts.Cancel();
        }
        audit.Write(who, "проекты: проверка остановлена", "");
        Changed?.Invoke();
    }

    /// <summary>Взять следующий из очереди (под замком).</summary>
    private void Next()
    {
        _current = _queue.First?.Value;
        if (_current is not null) _queue.RemoveFirst();
        _step = "проверка…";
    }

    private async Task Work()
    {
        while (true)
        {
            Job job;
            CancellationToken ct;
            lock (_gate)
            {
                // «Стоп», а следом новая проверка: очередь уже новая — ей нужен свой признак отмены
                if (_cts!.IsCancellationRequested) { _cts.Dispose(); _cts = new CancellationTokenSource(); }
                if (_current is null) { _cts.Dispose(); _cts = null; break; }
                job = _current;
                ct = _cts.Token;
            }
            Changed?.Invoke();
            string? error = "";
            try { await Check(job, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { error = null; }
            catch (Exception ex)
            {
                error = RepoSources.Why(ex, job.Key.StartsWith("gitlab:", StringComparison.Ordinal) ? "GitLab" : "GitHub");
                if (ex is not (RepoException or InvalidOperationException or HttpRequestException)) log.LogError(ex, "проверка проекта {Repo}", job.Repo);
            }
            lock (_gate)
            {
                // остановили — прежний итог проекта остаётся как был
                if (error is { Length: > 0 }) _errors[job.Key] = error; else if (error is not null) _errors.Remove(job.Key);
                Next();
            }
        }
        Changed?.Invoke();
    }

    private async Task Check(Job job, CancellationToken ct)
    {
        if (store.LoadProject(job.Key) is not { } p) return; // убрали, пока стоял в очереди
        var all = store.LoadHosts().Where(h => !h.IsWindows && !h.IsNetwork).ToList();
        var allowed = all.Where(h => job.HostIds.Contains(h.Id)).ToList();
        static bool Is(StoredHost h, ProjectDeploy d) =>
            string.Equals(h.Config.Title, d.Host, StringComparison.OrdinalIgnoreCase) || string.Equals(h.Config.Host, d.Host, StringComparison.OrdinalIgnoreCase);
        // хост есть, но у запустившего нет на него права — не читаем и говорим почему
        var denied = p.Config.Deploys.Where(d => !allowed.Any(h => Is(h, d)) && all.Any(h => Is(h, d))).ToList();
        var config = new ProjectConfig { Repo = p.Config.Repo, Source = p.Config.Source, Server = p.Config.Server, Deploys = p.Config.Deploys.Except(denied).ToList() };
        var connect = allowed.Where(h => config.Deploys.Any(d => Is(h, d))).Select(store.ForConnect).ToList();

        var report = await ProjectCheck.Run(config, store.LoadRepoAccess(), connect, m =>
        {
            lock (_gate) _step = m;
            Changed?.Invoke();
        }, ct);
        // в фоне спросить о ключе хоста некого
        for (var i = 0; i < report.Problems.Count; i++)
            report.Problems[i] = report.Problems[i].Replace("Host key could not be verified.", "ключ хоста ещё не подтверждён — откройте «Развёртывания…» → «Контейнеры хоста» и подтвердите");
        report.Problems.AddRange(denied.Select(d => $"{d.Display}: у {job.Who} нет права на опрос этого хоста — развёртывание не прочитано"));
        store.SaveProjectReport(job.Key, report, job.Who);
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
