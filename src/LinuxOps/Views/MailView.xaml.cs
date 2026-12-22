using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            if (e.NewValue is MailViewModel vm) vm.PropertyChanged += Sync;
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
