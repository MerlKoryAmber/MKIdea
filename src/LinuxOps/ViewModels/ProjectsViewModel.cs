using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Services;
using LinuxOps.Services.Projects;
using LinuxOps.Views;

namespace LinuxOps.ViewModels;

/// <summary>Проект в списке слева: настройки, последний отчёт и состояние проверки.</summary>
public partial class ProjectRow : ObservableObject
{
    public ProjectRow(ProjectConfig config, ProjectReport? report)
    {
        Config = config;
        this.report = report;
    }

    public ProjectConfig Config { get; }
    public string Repo => Config.Repo;
    public string Key => Config.Key;
    /// <summary>У проектов GitLab — с какого сервера; GitHub не подписывается, чтобы не шуметь.</summary>
    public string SourceText => RepoSources.IsGitLab(Config.Source) ? Config.SourceName : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(Severity))]
    private ProjectReport? report;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string progress = "";

    public string DeploysText => Config.Deploys.Count == 0 ? "" : "развёрнут: " + string.Join(", ", Config.Deploys.Select(d => d.Host).Distinct());

    public string StatusText => Progress.Length > 0 ? Progress
        : Report is null ? "не проверялся"
        : $"{Report.CheckedAt:dd.MM HH:mm} · " + (Report.SeriousPackages > 0 ? $"серьёзно: {Report.SeriousPackages}"
            : Report.VulnPackages > 0 ? $"уязвимы: {Report.VulnPackages}" : Report.Items.Count == 0 ? "зависимостей нет" : "уязвимостей нет");

    /// <summary>bad / warn / ok / none — цвет полоски слева.</summary>
    public string Severity => Report is null ? "none"
        : Report.SeriousPackages > 0 || Report.BadImages > 0 ? "bad"
        : Report.VulnPackages > 0 ? "warn" : Report.Items.Count == 0 ? "none" : "ok";

    public void RefreshDeploys() => OnPropertyChanged(nameof(DeploysText));

    public override string ToString() => Repo;
}

/// <summary>
/// Вкладка «Проекты»: репозитории GitHub и GitLab, проверка их зависимостей (уязвимости, устаревшие пакеты, базовые образы)
/// и развёртываний на хостах Inventory. Проверка — кнопкой; последний результат хранится и показывается с датой.
/// </summary>
public partial class ProjectsViewModel : ObservableObject
{
    private readonly AppSession _session;
    private CancellationTokenSource? _cts;

    public ProjectsViewModel(AppSession session)
    {
        _session = session;
        foreach (var p in DefaultsStore.Projects.OrderBy(p => p.Repo, StringComparer.OrdinalIgnoreCase))
            Projects.Add(new ProjectRow(p, ProjectReportStore.Load(p.Key)));
        Selected = Projects.FirstOrDefault();
        // «Проверить все» доступна, только когда список не пуст — пересчитать при добавлении и удалении
        Projects.CollectionChanged += (_, _) => CheckAllCommand.NotifyCanExecuteChanged();
    }

    public Func<Window?>? Owner { get; set; }
    private Window OwnerWin() => Owner?.Invoke() ?? Application.Current.MainWindow!;

    public ObservableCollection<ProjectRow> Projects { get; } = new();
    public ObservableCollection<DepItem> Items { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelected), nameof(Header), nameof(SourceText), nameof(Summary), nameof(ProblemsText), nameof(DeploysText), nameof(EmptyText))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(RemoveCommand), nameof(DeploysCommand))]
    private ProjectRow? selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Details))]
    private DepItem? selectedItem;

    /// <summary>Только требующие внимания: уязвимости, устаревшие, образы без поддержки, непроверенные.</summary>
    [ObservableProperty] private bool onlyIssues = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(CheckAllCommand), nameof(CancelCommand), nameof(AddCommand), nameof(RemoveCommand), nameof(DeploysCommand))]
    private bool busy;

    [ObservableProperty] private string status = "";

    public bool HasSelected => Selected is not null;
    public string Header => Selected is null ? "" : Selected.Repo + (Selected.SourceText.Length > 0 ? $"  ({Selected.SourceText})" : "");
    public string SourceText => Selected?.Report?.SourceText ?? (Selected is null ? "" : "Ещё не проверялся — «Проверить».");
    public string Summary => Selected?.Report?.Summary ?? "";
    public string ProblemsText => Selected?.Report?.ProblemsText ?? "";
    public string DeploysText => Selected is null ? ""
        : Selected.Config.Deploys.Count == 0 ? "Развёртывания не указаны — проверяются только файлы репозитория. Вложенные зависимости и версии из диапазонов видны по развёртыванию на хосте."
        : "Развёртывания: " + string.Join("; ", Selected.Config.Deploys.Select(d => d.Display));
    public string EmptyText => Selected is null
        ? (Projects.Count == 0 ? "Добавьте проекты кнопкой «+ Проект»: список репозиториев GitHub и GitLab, к которым есть доступ." : "Выберите проект слева.")
        : Selected.Report is null ? "Нажмите «Проверить»." : Items.Count == 0 && OnlyIssues ? "Требующих внимания нет. Снимите «только требующие внимания», чтобы увидеть все пакеты." : "";
    public string Details => SelectedItem?.Details ?? "Выберите пакет — здесь будут уязвимости и что обновить.";

    partial void OnSelectedChanged(ProjectRow? value) => Fill();
    partial void OnOnlyIssuesChanged(bool value) => Fill();

    private void Fill()
    {
        Items.Clear();
        if (Selected?.Report is { } r)
            foreach (var i in r.Items.Where(i => !OnlyIssues || i.Severity is "bad" or "warn" || i.Version.Length == 0 && i.Eco != "Docker" && !i.FromHost))
                Items.Add(i);
        SelectedItem = Items.FirstOrDefault();
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ProblemsText));
    }

    private bool NotBusy => !Busy;
    private bool CanSelected => !Busy && Selected is not null;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task Add()
    {
        var owner = OwnerWin();
        var sources = RepoSources.Configured();
        if (sources.Count == 0)
        {
            AppDialog.Info(owner, RepoSources.NoneConfigured, "Проекты");
            return;
        }
        var repos = new List<RepoInfo>();
        var problems = new List<string>();
        Busy = true;
        _cts = new CancellationTokenSource();
        Status = $"Список репозиториев {string.Join(" и ", sources.Select(s => s.Name))}…";
        try
        {
            var token = _cts.Token;
            // отказ одного источника не мешает добавить проекты из другого
            var lists = await Task.WhenAll(sources.Select(async s =>
            {
                try { return (s.Name, List: await s.ListRepos(token), Error: ""); }
                catch (Exception ex) when (ex is RepoException or HttpRequestException || ex is TaskCanceledException && !token.IsCancellationRequested)
                { return (s.Name, List: (Repos: new List<RepoInfo>(), Truncated: false), Error: RepoSources.Why(ex, s.Name)); }
            }));
            foreach (var (name, list, error) in lists)
            {
                repos.AddRange(list.Repos);
                if (error.Length > 0) problems.Add(error);
                if (list.Truncated) problems.Add($"{name}: проектов слишком много, показаны {list.Repos.Count}.");
            }
        }
        catch (OperationCanceledException) { return; }
        finally { Busy = false; Status = ""; _cts.Dispose(); _cts = null; }
        if (repos.Count == 0)
        {
            AppDialog.Info(owner, problems.Count > 0 ? string.Join("\n", problems) : "Репозиториев, доступных по этим токенам, нет.", "Проекты");
            return;
        }

        var have = Projects.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var picked = ProjectDialogs.PickRepos(owner, repos, have, problems);
        if (picked is null || picked.Count == 0) return;
        var configs = DefaultsStore.Projects;
        var added = new List<ProjectRow>();
        foreach (var r in picked.Where(r => !have.Contains(r.Key)))
        {
            var cfg = new ProjectConfig { Repo = r.FullName, Source = r.Source, Server = r.Server };
            configs.Add(cfg);
            var row = new ProjectRow(cfg, ProjectReportStore.Load(cfg.Key));
            Insert(row);
            added.Add(row);
        }
        DefaultsStore.Projects = configs;
        if (added.Count == 0) return;
        Selected = added[0];
        OnPropertyChanged(nameof(EmptyText));
        // новые проекты сразу проверяются; «Стоп» прерывает
        await RunChecks(added);
    }

    private void Insert(ProjectRow row)
    {
        var i = 0;
        while (i < Projects.Count && string.Compare(Projects[i].Repo, row.Repo, StringComparison.OrdinalIgnoreCase) < 0) i++;
        Projects.Insert(i, row);
    }

    [RelayCommand(CanExecute = nameof(CanSelected))]
    private void Remove()
    {
        if (Selected is not { } row) return;
        if (!AppDialog.Confirm(OwnerWin(), $"Убрать {row.Repo} из «Проектов»? В репозитории ничего не меняется.", "Проекты")) return;
        DefaultsStore.Projects = DefaultsStore.Projects.Where(p => !string.Equals(p.Key, row.Key, StringComparison.OrdinalIgnoreCase)).ToList();
        ProjectReportStore.Delete(row.Key);
        var idx = Projects.IndexOf(row);
        Projects.Remove(row);
        Selected = Projects.Count == 0 ? null : Projects[Math.Min(idx, Projects.Count - 1)];
        OnPropertyChanged(nameof(EmptyText));
    }

    [RelayCommand(CanExecute = nameof(CanSelected))]
    private void Deploys()
    {
        if (Selected is not { } row) return;
        var hosts = _session.LinuxHosts.ToList();
        var result = ProjectDialogs.EditDeploys(OwnerWin(), row.Repo, row.Config.Deploys, hosts);
        if (result is null) return;
        row.Config.Deploys = result;
        var configs = DefaultsStore.Projects;
        var cfg = configs.FirstOrDefault(p => string.Equals(p.Key, row.Key, StringComparison.OrdinalIgnoreCase));
        if (cfg is null) configs.Add(row.Config); else cfg.Deploys = result;
        DefaultsStore.Projects = configs;
        row.RefreshDeploys();
        OnPropertyChanged(nameof(DeploysText));
    }

    [RelayCommand(CanExecute = nameof(CanSelected))]
    private Task Check() => Selected is { } row ? RunChecks([row]) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanCheckAll))]
    private Task CheckAll() => RunChecks(Projects.ToList());

    private bool CanCheckAll => !Busy && Projects.Count > 0;

    [RelayCommand(CanExecute = nameof(Busy))]
    private void Cancel() => _cts?.Cancel();

    private async Task RunChecks(List<ProjectRow> rows)
    {
        var owner = OwnerWin();
        // ни один проект прочитать нельзя по одной и той же причине — одно сообщение вместо списка отказов
        var missing = rows.Select(r => RepoSources.Missing(r.Config)).Distinct().ToList();
        if (missing is [{ } why])
        {
            AppDialog.Info(owner, why, "Проекты");
            return;
        }
        Busy = true;
        _cts = new CancellationTokenSource();
        var hosts = _session.LinuxHosts.ToList();
        var failed = new List<string>();
        var n = 0;
        try
        {
            foreach (var row in rows)
            {
                if (_cts.IsCancellationRequested) break;
                n++;
                var prefix = rows.Count > 1 ? $"{n}/{rows.Count} {row.Repo}: " : $"{row.Repo}: ";
                row.Progress = "проверка…";
                Status = prefix + "начало";
                try
                {
                    var token = _cts.Token;
                    var report = await Task.Run(() => ProjectCheck.Run(row.Config, hosts,
                        m => Application.Current.Dispatcher.BeginInvoke(() => { Status = prefix + m; row.Progress = m; }), token), token);
                    ProjectReportStore.Save(report);
                    row.Report = report;
                    if (ReferenceEquals(row, Selected)) Fill();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    failed.Add($"{row.Repo}: {RepoSources.Why(ex, RepoSources.IsGitLab(row.Config.Source) ? "GitLab" : "GitHub")}");
                    if (ex is not (RepoException or InvalidOperationException or HttpRequestException)) CrashLog.Write($"Проверка проекта {row.Repo}", ex);
                }
                finally { row.Progress = ""; }
            }
        }
        finally
        {
            Busy = false;
            var cancelled = _cts.IsCancellationRequested;
            _cts.Dispose();
            _cts = null;
            Status = cancelled ? "Проверка остановлена." : failed.Count > 0 ? "" : rows.Count > 1 ? $"Проверено проектов: {rows.Count}." : "";
        }
        if (failed.Count > 0) AppDialog.Info(owner, "Не проверены:\n" + string.Join("\n", failed), "Проекты");
    }
}
