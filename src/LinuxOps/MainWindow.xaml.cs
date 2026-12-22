using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using LinuxOps.ViewModels;

namespace LinuxOps;

public partial class MainWindow : Window
{
    private readonly ActionsViewModel _actions;
    private readonly HistoryViewModel _history;
    private readonly PowerShellViewModel _ps = new();
    private bool _modeSwitching;
    private bool _sshDocsOnce;

    public MainWindow()
    {
        InitializeComponent();
        var session = new AppSession();
        session.Reload();
        _actions = new ActionsViewModel(session);
        var inventory = new InventoryViewModel(session);
        _history = new HistoryViewModel();
        Actions.DataContext = _actions;
        Inventory.DataContext = inventory;
        History.DataContext = _history;
        PowerShell.DataContext = _ps;
        ProjectsTab.DataContext = new ProjectsViewModel(session) { Owner = () => this };
        MailTab.DataContext = new MailViewModel { Owner = () => this };
        Ssh.Init(session);
        Terminal.Init(session);
        // F9 с папкой — новая вкладка терминала в этой папке; без папки — вкладка хоста (своя или новая).
        Ssh.OpenTerminalRequested += async (host, path) =>
        {
            ShowMode("terminal");
            await Terminal.Open(host, cdPath: path);
        };
        Terminal.OpenFilesRequested += async host =>
        {
            ShowMode("ssh");
            await Ssh.ConnectTo(host);
        };
        _actions.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActionsViewModel.PlanSummary) && Actions.Visibility == Visibility.Visible)
                DefaultsPathText.Text = _actions.PlanSummary;
        };
        _actions.Load();
        FooterVersionText.Text = $"v{GetVersion()}";
        ShowMode("actions");
        if (Services.DefaultsStore.Problem is { } problem)
            ContentRendered += (_, _) => AppDialog.Info(this, problem, "Файл настроек");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Services.ThemeManager.SetTitleBar(this);
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Views.SettingsWindow.Show(this);

    private void ModeChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_modeSwitching || sender is not ToggleButton chip || chip.Tag is not string mode)
            return;
        ShowMode(mode);
    }

    private void ModeChip_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_modeSwitching) return;
        if (ChipInventory.IsChecked == true || ChipActions.IsChecked == true ||
            ChipSsh.IsChecked == true || ChipTerminal.IsChecked == true || ChipPowerShell.IsChecked == true ||
            ChipHistory.IsChecked == true || ChipProjects.IsChecked == true || ChipMail.IsChecked == true)
            return;
        _modeSwitching = true;
        ((ToggleButton)sender).IsChecked = true;
        _modeSwitching = false;
    }

    private void ShowMode(string mode)
    {
        _modeSwitching = true;
        ChipInventory.IsChecked = mode == "inventory";
        ChipActions.IsChecked = mode == "actions";
        ChipSsh.IsChecked = mode == "ssh";
        ChipTerminal.IsChecked = mode == "terminal";
        ChipPowerShell.IsChecked = mode == "powershell";
        ChipHistory.IsChecked = mode == "history";
        ChipProjects.IsChecked = mode == "projects";
        ChipMail.IsChecked = mode == "mail";
        _modeSwitching = false;

        Inventory.Visibility = mode == "inventory" ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = mode == "actions" ? Visibility.Visible : Visibility.Collapsed;
        Ssh.Visibility = mode == "ssh" ? Visibility.Visible : Visibility.Collapsed;
        Terminal.Visibility = mode == "terminal" ? Visibility.Visible : Visibility.Collapsed;
        PowerShell.Visibility = mode == "powershell" ? Visibility.Visible : Visibility.Collapsed;
        History.Visibility = mode == "history" ? Visibility.Visible : Visibility.Collapsed;
        ProjectsTab.Visibility = mode == "projects" ? Visibility.Visible : Visibility.Collapsed;
        MailTab.Visibility = mode == "mail" ? Visibility.Visible : Visibility.Collapsed;
        var actions = mode == "actions";
        FooterBar.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
        ActionsFooter.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
        DefaultsPathText.Text = actions ? _actions.PlanSummary : "";

        if (mode == "ssh" && !_sshDocsOnce)
        {
            Ssh.EnterDocuments();
            _sshDocsOnce = true;
        }

        if (mode == "history")
            _history.Reload();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Несохранённые скрипты PowerShell — спросить; «Отмена» оставляет программу открытой.
        if (!PowerShell.ConfirmCloseAll())
        {
            e.Cancel = true;
            ShowMode("powershell");
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Ssh.DisposeAll();
        Terminal.DisposeAll();
        _ps.Dispose();
        base.OnClosed(e);
    }

    private static string GetVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
