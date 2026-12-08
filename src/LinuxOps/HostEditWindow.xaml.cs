using System.IO;
using System.Windows;
using System.Windows.Controls;
using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Services.Net;
using Microsoft.Win32;

namespace LinuxOps;

public partial class HostEditWindow : Window
{
    private string _distroHint = string.Empty;
    private bool _kindLocked;
    public HostConfig Result { get; private set; } = new();

    public HostEditWindow(HostConfig? existing = null)
    {
        InitializeComponent();
        if (existing is null)
        {
            ApplyKindUi();
            return;
        }

        NameBox.Text = existing.Name;
        HostBox.Text = existing.Host;
        PortBox.Text = existing.Port > 0 ? existing.Port.ToString() : "22";
        UserBox.Text = existing.Username;
        KeyBox.Text = existing.PrivateKeyPath;
        AuthBox.SelectedIndex = string.Equals(existing.Auth, "Password", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        Result.IsSelected = existing.IsSelected;
        Result.FolderId = existing.FolderId;
        _distroHint = existing.DistroHint ?? string.Empty;
        if (!string.IsNullOrEmpty(existing.Password))
            PassBox.Password = existing.Password;
        if (!string.IsNullOrEmpty(existing.EnablePassword))
            EnableBox.Password = existing.EnablePassword;
        UseSudoBox.IsChecked = existing.UseSudo;

        if (existing.IsNetwork || (_distroHint ?? "").StartsWith(HostConfig.NetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            KindNet.IsChecked = true;
            _kindLocked = true;
            KindLinux.IsEnabled = false;
            var vendor = existing.NetVendor;
            if (string.IsNullOrWhiteSpace(vendor) && (_distroHint ?? "").Length > HostConfig.NetPrefix.Length)
                vendor = _distroHint![HostConfig.NetPrefix.Length..];
            SelectVendor(vendor);
        }
        else if (!string.IsNullOrWhiteSpace(_distroHint))
        {
            // уже сохранённый Linux — тип не меняем (как в вебе для существующего)
            _kindLocked = true;
            KindNet.IsEnabled = false;
        }

        ApplyKindUi();
    }

    private void SelectVendor(string? vendor)
    {
        vendor = (vendor ?? "cisco").Trim().ToLowerInvariant();
        for (var i = 0; i < VendorBox.Items.Count; i++)
        {
            if (VendorBox.Items[i] is ComboBoxItem { Tag: string tag } && tag == vendor)
            {
                VendorBox.SelectedIndex = i;
                return;
            }
        }
        VendorBox.SelectedIndex = 0;
    }

    private string SelectedVendor()
        => (VendorBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cisco";

    private bool IsNetworkKind => KindNet.IsChecked == true;

    private void Kind_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (_kindLocked)
        {
            // вернуть прежний выбор
            if (IsNetworkKind && !KindNet.IsEnabled) KindLinux.IsChecked = true;
            if (!IsNetworkKind && !KindLinux.IsEnabled) KindNet.IsChecked = true;
        }
        ApplyKindUi();
    }

    private void Vendor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyKindUi();
    }

    private void ApplyKindUi()
    {
        var net = IsNetworkKind;
        VendorPanel.Visibility = net ? Visibility.Visible : Visibility.Collapsed;
        UseSudoBox.Visibility = net ? Visibility.Collapsed : Visibility.Visible;
        EnablePanel.Visibility = net && SelectedVendor() == "cisco" ? Visibility.Visible : Visibility.Collapsed;
        Title = net ? "Сетевое устройство" : "Хост";
        if (net && string.IsNullOrWhiteSpace(UserBox.Text)) UserBox.Text = "admin";
        if (net) UseSudoBox.IsChecked = false;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!TryRead(out var host)) return;
        Result = host;
        DialogResult = true;
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dlg = new OpenFileDialog
        {
            Filter = "Ключи SSH|*.*|Все файлы|*.*",
            InitialDirectory = Directory.Exists(sshDir) ? sshDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog(this) == true)
            KeyBox.Text = dlg.FileName;
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (!TryRead(out var host)) return;
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            if (host.IsNetwork)
            {
                var info = await Task.Run(() => NetSsh.ReadFirmware(host, host.NetVendor));
                AppDialog.Info(this, $"Подключено. {info.Display}", "Проверка");
            }
            else
            {
                var d = await Task.Run(() =>
                {
                    using var ssh = SshRunner.Connect(host);
                    return ssh.DetectDistro();
                });
                AppDialog.Info(this, $"Подключено. {d.PrettyName} ({d.Id})", "Проверка");
            }
        }
        catch (Exception ex)
        {
            AppDialog.Info(this, ex.Message, "Проверка");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private bool TryRead(out HostConfig host)
    {
        host = new HostConfig();
        if (string.IsNullOrWhiteSpace(HostBox.Text) || string.IsNullOrWhiteSpace(UserBox.Text))
        {
            AppDialog.Info(this, "Нужны Host и User.");
            return false;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port <= 0)
            port = 22;

        var auth = (AuthBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Key";
        var net = IsNetworkKind;
        var hint = net ? HostConfig.NetHint(SelectedVendor()) : (_kindLocked ? _distroHint : "");
        host = new HostConfig
        {
            Name = string.IsNullOrWhiteSpace(NameBox.Text) ? HostBox.Text.Trim() : NameBox.Text.Trim(),
            Host = HostBox.Text.Trim(),
            Port = port,
            Username = UserBox.Text.Trim(),
            Auth = auth,
            PrivateKeyPath = KeyBox.Text.Trim(),
            Password = PassBox.Password,
            EnablePassword = net && SelectedVendor() == "cisco" ? EnableBox.Password : "",
            UseSudo = !net && UseSudoBox.IsChecked == true,
            DistroHint = hint,
            IsSelected = Result.IsSelected,
            FolderId = Result.FolderId
        };
        return true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
