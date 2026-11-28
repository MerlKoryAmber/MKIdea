using System.Windows;
using System.Windows.Controls;
using LinuxOps.Models;
using LinuxOps.Services;

namespace LinuxOps;

/// <summary>«Сменить IP» одного хоста Linux: проверка → правка → применение с авто-откатом.</summary>
public partial class ChangeIpWindow : Window
{
    private readonly HostConfig _host;
    private readonly IReadOnlyList<string> _inventoryHosts;
    private ChangeIpProbe? _probe;
    private bool _busy;

    public ChangeIpWindow(HostConfig host, IEnumerable<string> inventoryHosts)
    {
        InitializeComponent();
        _host = host;
        _inventoryHosts = inventoryHosts.ToList();
        HostText.Text = $"Хост: {host.Title} · {host.Host}";
        IpBox.Text = host.Host;
        PrefixBox.TextChanged += (_, _) => UpdateMaskHint();
        IpBox.TextChanged += (_, _) => Invalidate();
        PrefixBox.TextChanged += (_, _) => Invalidate();
        GwBox.TextChanged += (_, _) => Invalidate();
        DnsBox.TextChanged += (_, _) => Invalidate();
        UpdateMaskHint();
    }

    public ChangeIpRequest? Request { get; private set; }
    public ChangeIpProbe? Probe => _probe;

    private void UpdateMaskHint()
    {
        if (int.TryParse((PrefixBox.Text ?? "").Trim(), out var p))
        {
            var m = ChangeIp.PrefixToMask(p);
            MaskHint.Text = m.Length == 0 ? "Префикс от 1 до 32." : $"Маска {m}";
        }
        else MaskHint.Text = "Маска подсети по префиксу.";
    }

    private void Invalidate() => ApplyBtn.IsEnabled = !_busy && _probe is { Manager: not NetManager.Unsupported }
                                                        && (IpBox.Text ?? "").Trim().Length > 0;

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        CheckBtn.IsEnabled = false;
        ErrorText.Text = "";
        HintText.Text = "Проверяю…";
        try
        {
            var candidate = (IpBox.Text ?? "").Trim();
            var probe = await ChangeIp.ProbeAsync(_host, candidate.Length > 0 ? candidate : null);
            _probe = probe;
            ShowProbe(probe);
            if (probe.Manager == NetManager.Unsupported)
                ErrorText.Text = probe.Error ?? "Менеджер сети не поддерживается.";
            else if (probe.NewAddressStatus == "busy")
                ErrorText.Text = probe.Error ?? "Новый адрес занят.";
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            CheckBtn.IsEnabled = true;
            HintText.Text = "";
            Invalidate();
        }
    }

    /// <summary>Заполнить окно результатом проверки (также для снимков тем).</summary>
    public void ApplyProbePreview(ChangeIpProbe probe) => ShowProbe(probe);

    private void ShowProbe(ChangeIpProbe probe)
    {
        HintText.Visibility = Visibility.Collapsed;
        NowText.Visibility = Visibility.Visible;
        NowText.Text =
            $"Менеджер: {probe.ManagerText}\n" +
            $"Интерфейс: {probe.Interface}\n" +
            $"Режим: {(probe.IsDhcp ? "DHCP" : "статический")}\n" +
            $"Адрес: {probe.Address}/{probe.Prefix}\n" +
            $"Шлюз: {probe.Gateway}\n" +
            $"DNS: {probe.Dns}";

        DhcpHint.Visibility = probe.IsDhcp ? Visibility.Visible : Visibility.Collapsed;
        var ok = probe.Manager != NetManager.Unsupported;
        FormPanel.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(PrefixBox.Text) || PrefixBox.Text == "24")
            PrefixBox.Text = probe.Prefix > 0 ? probe.Prefix.ToString() : "24";
        if (string.IsNullOrWhiteSpace(GwBox.Text)) GwBox.Text = probe.Gateway;
        if (string.IsNullOrWhiteSpace(DnsBox.Text)) DnsBox.Text = probe.Dns;
        if (string.IsNullOrWhiteSpace(IpBox.Text) || IpBox.Text == _host.Host)
            IpBox.Text = probe.Address.Length > 0 ? probe.Address : _host.Host;

        FilesPanel.Children.Clear();
        var hasFiles = probe.Files.Count > 0;
        FilesTitle.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        FilesHint.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        foreach (var f in probe.Files)
        {
            var cb = new CheckBox
            {
                IsChecked = f.Replace,
                Margin = new Thickness(0, 0, 0, 4),
                Tag = f
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = f.Path,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont")
            });
            if (f.Lines.Length > 0)
                sp.Children.Add(new TextBlock
                {
                    Text = " · строки " + f.Lines,
                    Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
                    Margin = new Thickness(6, 0, 0, 0)
                });
            cb.Content = sp;
            cb.Checked += (_, _) => f.Replace = true;
            cb.Unchecked += (_, _) => f.Replace = false;
            FilesPanel.Children.Add(cb);
        }

        NoteText.Text = probe.Note;
        if (!probe.ArpingAvailable && (IpBox.Text ?? "").Trim().Length > 0)
            NoteText.Text = (NoteText.Text.Length > 0 ? NoteText.Text + "\n" : "")
                            + "arping нет на хосте — занятость нового адреса проверяется ping.";
        UpdateMaskHint();
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_probe is null || _busy) return;
        if (!int.TryParse((PrefixBox.Text ?? "").Trim(), out var prefix))
        {
            ErrorText.Text = "Префикс маски: целое число.";
            return;
        }

        var req = new ChangeIpRequest
        {
            NewAddress = (IpBox.Text ?? "").Trim(),
            Prefix = prefix,
            Gateway = (GwBox.Text ?? "").Trim(),
            Dns = (DnsBox.Text ?? "").Trim(),
            ReplaceFiles = _probe.Files.Where(f => f.Replace).Select(f => f.Path).ToList()
        };

        _busy = true;
        ApplyBtn.IsEnabled = false;
        CheckBtn.IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            var fresh = await ChangeIp.ProbeAsync(_host, req.NewAddress);
            foreach (var f in fresh.Files)
            {
                var prev = _probe.Files.FirstOrDefault(x => x.Path == f.Path);
                if (prev is not null) f.Replace = prev.Replace;
            }
            _probe = fresh;
            ShowProbe(fresh);
            if (fresh.NewAddressStatus == "busy")
            {
                ErrorText.Text = "Новый адрес отвечает на ping/arping — похоже, занят.";
                return;
            }

            var err = ChangeIp.ValidateRequest(req, _probe, _inventoryHosts);
            if (err is not null)
            {
                ErrorText.Text = err;
                return;
            }

            Request = req;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            CheckBtn.IsEnabled = true;
            Invalidate();
        }
    }
}
