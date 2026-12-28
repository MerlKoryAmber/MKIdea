using System.Collections;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Services.Mail;
using LinuxOps.Views;
using Microsoft.Win32;

namespace LinuxOps.ViewModels;

/// <summary>Список найденного: сортировка, поиск по нему, имена из непоказанных писем.</summary>
public partial class MailViewModel
{
    private sealed class ByColumn(string key, bool desc) : IComparer
    {
        public int Compare(object? x, object? y) => MailList.Compare(((MailRow)x!).Hit, ((MailRow)y!).Hit, key, desc);
    }

    /// <summary>Найденное с учётом сортировки и поиска по списку.</summary>
    public ListCollectionView HitsView { get; }
    /// <summary>Строки, которые сейчас видны. Действия — только с ними: скрытое поиском письмо нельзя удалить не глядя.</summary>
    private IEnumerable<MailRow> Shown => HitsView.Cast<MailRow>();

    [ObservableProperty] private string listFilter = "";
    [ObservableProperty] private string listInfo = "";
    [ObservableProperty] private string sortKey = "Received";
    [ObservableProperty] private bool sortDesc = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNames), nameof(NamesText))]
    [NotifyCanExecuteChangedFor(nameof(SaveNamesCommand))]
    private int namesCount;
    public bool HasNames => NamesCount > 0;
    public string NamesText => $"Сохранить список имён ({NamesCount})…";

    partial void OnListFilterChanged(string value) => Arrange();

    /// <summary>Щелчок по заголовку: тот же столбец — в обратном порядке; даты и размер сначала от больших.</summary>
    public void SortBy(string key)
    {
        SortDesc = key == SortKey ? !SortDesc : key is "Received" or "Size";
        SortKey = key;
        Arrange();
    }

    private void Arrange()
    {
        var words = MailList.Words(ListFilter);
        using (HitsView.DeferRefresh())
        {
            HitsView.CustomSort = new ByColumn(SortKey, SortDesc);
            HitsView.Filter = words.Length == 0 ? null : r => MailList.Matches(((MailRow)r).Hit, words);
        }
        CountShown();
        CountChecked();
        OnPropertyChanged(nameof(EmptyText));
        ExportPstCommand.NotifyCanExecuteChanged();
    }

    private void CountShown() => ListInfo = HitsView.Filter is null ? "" : $"Показано: {HitsView.Count} из {Hits.Count}";

    /// <summary>Итог поиска целиком. Без сортировки на время вставки: иначе место ищется для каждой строки отдельно.</summary>
    private void ShowAll(IEnumerable<MailHit> hits)
    {
        HitsView.CustomSort = null;
        HitsView.Filter = null;
        Hits.Clear();
        Show(hits);
        Arrange();
    }

    private bool CanSaveNames => !Busy && HasNames;

    /// <summary>Имена без адреса и посторонние из непоказанных писем — файлом: в окне видны только самые частые.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveNames))]
    private void SaveNames()
    {
        if (_report is not { } r) return;
        var dlg = new SaveFileDialog { Title = "Имена из непоказанных писем", Filter = "Таблица CSV для Excel (*.csv)|*.csv|Текст: по имени в строке, для второго списка (*.txt)|*.txt",
            FileName = $"mail-names-{r.StartedAt:yyyyMMdd-HHmm}", DefaultExt = ".csv", AddExtension = true };
        if (dlg.ShowDialog(OwnerWin()) != true) return;
        try
        {
            var left = MailReportWriter.SaveNames(r, dlg.FileName);
            Log("Mail: список имён", "OK", $"Имён: {r.Names.Count}", dlg.FileName);
            Status = "Список сохранён: " + dlg.FileName + (left > 0 ? $" · не вошло имён: {left}, второй список их не примет; все — в CSV" : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppDialog.Info(OwnerWin(), "Список не сохранён: " + ex.Message, "Mail"); }
    }
}
