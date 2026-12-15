using System.Collections;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Services;
using LinuxOps.Views;

namespace LinuxOps.ViewModels;

/// <summary>
/// «Версии ПО» (0.3.68, как Vulnerabilities в Web 0.7.40): строки по группам «Обновить сейчас» (раскрыта), «Плановое»,
/// «Замечаний нет», «Не касается» (свёрнуты); отметка «Не касается нас» с причиной — до смены версии, запись в History.
/// </summary>
public partial class ActionsViewModel
{
    /// <summary>Строки таблицы с группами; пересобирается при смене отчёта и после отметок.</summary>
    [ObservableProperty] private ICollectionView? versionsView;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptRiskCommand))]
    [NotifyCanExecuteChangedFor(nameof(UnacceptCommand))]
    private VersionItem? selectedVersionItem;

    private void BuildVersionsView(VersionReport? report)
    {
        if (report is null) { VersionsView = null; return; }
        VulnAcceptStore.Apply(report);
        var order = report.Items.Select((i, n) => (i, n)).ToDictionary(x => x.i, x => x.n);
        var view = new ListCollectionView(report.Items) { CustomSort = new ByGroup(order) };
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(VersionItem.GroupText)));
        VersionsView = view;
        // сводка «Закрыть сейчас» уже нарисована до отметок — перечитать
        OnPropertyChanged(nameof(DetailVersions));
    }

    private sealed class ByGroup(Dictionary<VersionItem, int> order) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not VersionItem a || y is not VersionItem b) return 0;
            var g = a.GroupOrder.CompareTo(b.GroupOrder);
            return g != 0 ? g : order.GetValueOrDefault(a).CompareTo(order.GetValueOrDefault(b));
        }
    }

    private bool CanAcceptRisk() => SelectedVersionItem is { } i && (i.NowCves.Count + i.PlanCves.Count > 0 || (i.OwnReason && !i.RowAccepted));
    private bool CanUnaccept() => SelectedVersionItem?.HasAccepts == true;

    [RelayCommand(CanExecute = nameof(CanAcceptRisk))]
    private void AcceptRisk()
    {
        if (DetailVersions is not { } r || SelectedVersionItem is not { } i) return;
        var pick = VulnDialogs.Accept(Owner?.Invoke(), r.Host, i);
        if (pick is null) return;
        VulnAcceptStore.Add(r.Host, i, pick.Value.Cves, pick.Value.Reason);
        AfterAccepts(r, i);
    }

    [RelayCommand(CanExecute = nameof(CanUnaccept))]
    private void Unaccept()
    {
        if (DetailVersions is not { } r || SelectedVersionItem is not { } i) return;
        if (!AppDialog.Confirm(Owner?.Invoke() ?? Application.Current.MainWindow!,
                $"Снять отметку «Не касается» у {(i.Container.Length == 0 ? "" : i.Container + ": ")}{i.ProductText} {i.Version}?\n{i.AcceptNote}",
                "Снять отметку")) return;
        VulnAcceptStore.RemoveRow(r.Host, i);
        AfterAccepts(r, i);
    }

    private void AfterAccepts(VersionReport r, VersionItem keep)
    {
        BuildVersionsView(r);
        OnPropertyChanged(nameof(DetailVersions)); // сводка «Закрыть сейчас» — без отмеченных
        SelectedVersionItem = keep;
        AcceptRiskCommand.NotifyCanExecuteChanged();
        UnacceptCommand.NotifyCanExecuteChanged();
    }
}
