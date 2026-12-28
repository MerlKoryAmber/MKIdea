using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LinuxOps.Services.Mail;
using LinuxOps.ViewModels;

namespace LinuxOps.Views;

public partial class MailView : UserControl
{
    public MailView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MailViewModel old) old.PropertyChanged -= Sync;
            if (e.NewValue is not MailViewModel vm) return;
            vm.PropertyChanged += Sync;
            ShowLetter(vm.Details);
            ShowSort(vm);
        };
    }

    // шапка GridView живёт вне дерева списка, привязки в ней не срабатывают — связываем вручную
    private void Sync(object? sender, PropertyChangedEventArgs e)
    {
        var vm = (MailViewModel)sender!;
        switch (e.PropertyName)
        {
            case nameof(MailViewModel.AllChecked): AllBox.IsChecked = vm.AllChecked; break;
            case nameof(MailViewModel.NotBusy): AllBox.IsEnabled = vm.NotBusy; break;
            case nameof(MailViewModel.HasStates): StateColumn.Width = vm.HasStates ? 170 : 0; break;
            case nameof(MailViewModel.HasFound): FoundColumn.Width = vm.HasFound ? 170 : 0; break;
            case nameof(MailViewModel.HasDirection): DirectionColumn.Width = vm.HasDirection ? 100 : 0; break;
            case nameof(MailViewModel.SortKey) or nameof(MailViewModel.SortDesc): ShowSort(vm); break;
            case nameof(MailViewModel.Details): ShowLetter(vm.Details); break;
        }
    }

    // жёлтый маркер с тёмным текстом читается в обеих темах
    private static readonly Brush MarkBack = Frozen(0xFF, 0xD5, 0x4A), MarkText = Frozen(0x1B, 0x1B, 0x1B);
    private static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    private void ShowLetter(IReadOnlyList<MailSpan> spans)
    {
        var p = new Paragraph { Margin = new Thickness(0) };
        foreach (var s in spans)
        {
            var run = new Run(s.Text);
            if (s.Mark) (run.Background, run.Foreground) = (MarkBack, MarkText);
            p.Inlines.Add(run);
        }
        Letter.BeginChange();
        Letter.Document.Blocks.Clear();
        Letter.Document.Blocks.Add(p);
        Letter.EndChange();
        Letter.ScrollToHome();
        // первое найденное слово ниже видимой части — прокрутить к нему
        if (p.Inlines.OfType<Run>().FirstOrDefault(r => ReferenceEquals(r.Background, MarkBack)) is { } first)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => first.BringIntoView());
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader { Tag: string key } && DataContext is MailViewModel vm) vm.SortBy(key);
    }

    /// <summary>Стрелка у столбца, по которому отсортировано.</summary>
    private void ShowSort(MailViewModel vm)
    {
        foreach (var col in ((GridView)HitsList.View).Columns)
        {
            if (col.Header is not GridViewColumnHeader { Tag: string key } h) continue;
            var name = (h.Content?.ToString() ?? "").TrimEnd(' ', '▲', '▼');
            h.Content = key == vm.SortKey ? name + (vm.SortDesc ? " ▼" : " ▲") : name;
        }
    }

    private void AllBox_Changed(object sender, RoutedEventArgs e) => ((MailViewModel)DataContext).AllChecked = AllBox.IsChecked == true;

    private void Conditions_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource is not TextBox { AcceptsReturn: false } || DataContext is not MailViewModel vm || !vm.SearchCommand.CanExecute(null)) return;
        e.Handled = true;
        vm.SearchCommand.Execute(null);
    }
}
