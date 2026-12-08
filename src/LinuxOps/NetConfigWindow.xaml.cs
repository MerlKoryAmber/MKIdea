using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using LinuxOps.Models;
using LinuxOps.Services.Net;
using Microsoft.Win32;

namespace LinuxOps;

public partial class NetConfigWindow : Window
{
    private readonly HostConfig _host;
    private List<Row> _rows = new();

    private sealed class Row
    {
        public required NetConfigSnapInfo Snap { get; init; }
        public string Label => $"{Snap.At:yyyy-MM-dd HH:mm:ss} · {Snap.Size} байт";
    }

    public NetConfigWindow(HostConfig host)
    {
        InitializeComponent();
        _host = host;
        TitleText.Text = $"{host.Title} · {HostConfig.NetVendorLabel(host.NetVendor)}";
        Reload();
    }

    private void Reload()
    {
        var err = NetConfigStore.LastError(_host);
        ErrorText.Text = string.IsNullOrWhiteSpace(err) ? "" : "Последняя ошибка снимка: " + err;
        ErrorText.Visibility = ErrorText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _rows = NetConfigStore.List(_host).Select(s => new Row { Snap = s }).ToList();
        VersionsList.ItemsSource = _rows;
        if (_rows.Count > 0) VersionsList.SelectedIndex = 0;
        else BodyBox.Text = "Снимков пока нет — нажмите «Снять сейчас».";
    }

    private async void Snap_Click(object sender, RoutedEventArgs e)
    {
        SnapBtn.IsEnabled = false;
        try
        {
            var body = await Task.Run(() => NetSsh.ReadConfig(_host, _host.NetVendor, _host.EnablePassword));
            var (ok, text, _) = NetConfigStore.Snap(_host, body);
            AppDialog.Info(this, text, ok ? "Снимок" : "Ошибка");
            Reload();
        }
        catch (Exception ex)
        {
            NetConfigStore.SetLastError(_host, ex.Message);
            AppDialog.Info(this, ex.Message, "Ошибка");
            Reload();
        }
        finally
        {
            SnapBtn.IsEnabled = true;
        }
    }

    private void Versions_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (VersionsList.SelectedItem is not Row row) return;
        try { BodyBox.Text = NetConfigStore.ReadBody(row.Snap); }
        catch (Exception ex) { BodyBox.Text = "Не прочитано: " + ex.Message; }
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is not Row row)
        {
            AppDialog.Info(this, "Выберите версию.");
            return;
        }
        try { BodyBox.Text = NetConfigStore.ReadBody(row.Snap); }
        catch (Exception ex) { BodyBox.Text = "Не прочитано: " + ex.Message; }
    }

    private void Diff_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count < 2)
        {
            AppDialog.Info(this, "Нужны хотя бы две версии.");
            return;
        }
        var pick = new Window
        {
            Title = "Сравнить версии", Owner = this, Width = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize
        };
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Левая (старая)", Margin = new Thickness(0, 0, 0, 4) });
        var left = new ComboBox { ItemsSource = _rows, DisplayMemberPath = "Label", SelectedIndex = Math.Min(1, _rows.Count - 1), Margin = new Thickness(0, 0, 0, 10) };
        root.Children.Add(left);
        root.Children.Add(new TextBlock { Text = "Правая (новая)", Margin = new Thickness(0, 0, 0, 4) });
        var right = new ComboBox { ItemsSource = _rows, DisplayMemberPath = "Label", SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(right);
        var ok = new Button { Content = "Сравнить", MinWidth = 100, HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        ok.SetResourceReference(StyleProperty, "BtnPrimary");
        ok.Click += (_, _) => pick.DialogResult = true;
        root.Children.Add(ok);
        pick.Content = root;
        if (pick.ShowDialog() != true) return;
        if (left.SelectedItem is not Row a || right.SelectedItem is not Row b) return;
        try
        {
            var leftText = NetConfigNorm.Normalize(_host.NetVendor, NetConfigStore.ReadBody(a.Snap));
            var rightText = NetConfigNorm.Normalize(_host.NetVendor, NetConfigStore.ReadBody(b.Snap));
            var diff = NetConfigNorm.Diff(leftText, rightText);
            BodyBox.Text = $"Сравнение: {a.Snap.At:yyyy-MM-dd HH:mm:ss} → {b.Snap.At:yyyy-MM-dd HH:mm:ss}\n\n" + NetConfigNorm.FormatDiff(diff);
            BodyBox.ScrollToHome();
        }
        catch (Exception ex)
        {
            AppDialog.Info(this, ex.Message);
        }
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is not Row row)
        {
            AppDialog.Info(this, "Выберите версию.");
            return;
        }
        var dlg = new SaveFileDialog
        {
            Filter = "Текст (*.txt)|*.txt|Все файлы|*.*",
            FileName = $"{_host.Title}-{row.Snap.Stamp}.txt"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, NetConfigStore.ReadBody(row.Snap), Encoding.UTF8);
            AppDialog.Info(this, "Сохранено:\n" + dlg.FileName);
        }
        catch (Exception ex)
        {
            AppDialog.Info(this, ex.Message);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
