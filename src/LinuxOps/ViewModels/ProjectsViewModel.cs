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
/// Вкладка «Проекты»: репозитории GitHub, проверка их зависимостей (уязвимости, устаревшие пакеты, базовые образы)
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
            Projects.Add(new ProjectRow(p, ProjectReportStore.Load(p.Repo)));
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
    public string Header => Selected?.Repo ?? "";
    public string SourceText => Selected?.Report?.SourceText ?? (Selected is null ? "" : "Ещё не проверялся — «Проверить».");
    public string Summary => Selected?.Report?.Summary ?? "";
    public string ProblemsText => Selected?.Report?.ProblemsText ?? "";
    public string DeploysText => Selected is null ? ""
        : Selected.Config.Deploys.Count == 0 ? "Развёртывания не указаны — проверяются только файлы репозитория. Вложенные зависимости и версии из диапазонов видны по развёртыванию на хосте."
        : "Развёртывания: " + string.Join("; ", Selected.Config.Deploys.Select(d => d.Display));
    public string EmptyText => Selected is null
        ? (Projects.Count == 0 ? "Добавьте проекты кнопкой «+ Проект»: список репозиториев GitHub, к которым есть доступ." : "Выберите проект слева.")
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
        var gh = GitHubClient.FromSettings();
        if (gh is null)
        {
            AppDialog.Info(owner, "Задайте токен GitHub: ⚙ Настройки → «Проекты (GitHub)». Хватит токена только на чтение (Contents: Read-only).", "Проекты");
            return;
        }
        List<GitHubRepo> repos;
        Busy = true;
        Status = "Список репозиториев GitHub…";
        try { repos = await gh.ListRepos(CancellationToken.None); }
        catch (Exception ex) when (ex is GitHubException or HttpRequestException or TaskCanceledException)
        {
            AppDialog.Info(owner, ex is GitHubException ? ex.Message : "GitHub не ответил: " + CveCheck.FailReason(ex), "Проекты");
            return;
        }
        finally { Busy = false; Status = ""; }

        var have = Projects.Select(p => p.Repo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var picked = ProjectDialogs.PickRepos(owner, repos, have);
        if (picked is null || picked.Count == 0) return;
        var configs = DefaultsStore.Projects;
        ProjectRow? first = null;
        foreach (var name in picked.Where(n => !have.Contains(n)))
        {
            var cfg = new ProjectConfig { Repo = name };
            configs.Add(cfg);
            var row = new ProjectRow(cfg, ProjectReportStore.Load(name));
            Insert(row);
            first ??= row;
        }
        DefaultsStore.Projects = configs;
        if (first is not null) Selected = first;
        OnPropertyChanged(nameof(EmptyText));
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
        DefaultsStore.Projects = DefaultsStore.Projects.Where(p => !string.Equals(p.Repo, row.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
        ProjectReportStore.Delete(row.Repo);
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
        var cfg = configs.FirstOrDefault(p => string.Equals(p.Repo, row.Repo, StringComparison.OrdinalIgnoreCase));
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
        if (GitHubClient.ConfiguredToken().Length == 0)
        {
            AppDialog.Info(owner, "Задайте токен GitHub: ⚙ Настройки → «Проекты (GitHub)».", "Проекты");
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
                    var why = ex is GitHubException or InvalidOperationException ? ex.Message : CveCheck.FailReason(ex);
                    failed.Add($"{row.Repo}: {why}");
                    if (ex is not (GitHubException or InvalidOperationException or HttpRequestException)) CrashLog.Write($"Проверка проекта {row.Repo}", ex);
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
