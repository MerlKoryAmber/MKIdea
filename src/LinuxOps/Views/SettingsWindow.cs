using System.IO;
using System.Windows;
using System.Windows.Controls;
using LinuxOps.Services;
using Microsoft.Win32;

namespace LinuxOps.Views;

/// <summary>Настройки: тема (применяется сразу) и программа для F4.</summary>
public static class SettingsWindow
{
    public static void Show(Window owner)
    {
        var window = new Window
        {
            Title = "Настройки",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };

        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        root.Children.Add(Title("Оформление"));
        var themes = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        var initial = ThemeManager.Mode;
        foreach (var (mode, caption) in new[]
                 {
                     (ThemeManager.Light, "Дневная"),
                     (ThemeManager.Dark, "Ночная"),
                     (ThemeManager.System, "Как в Windows")
                 })
        {
            var rb = new RadioButton
            {
                Content = caption,
                GroupName = "theme",
                IsChecked = initial == mode,
                Margin = new Thickness(0, 0, 0, 8),
                Tag = mode
            };
            rb.Checked += (_, _) => ThemeManager.Apply(mode);
            themes.Children.Add(rb);
        }

        root.Children.Add(themes);

        root.Children.Add(Title("Редактор для F4 (SSH Files)"));
        var editorRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var browse = new Button { Content = "Обзор…", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        var editor = new TextBox { Text = DefaultsStore.F4Editor, Height = 30 };
        editorRow.Children.Add(browse);
        editorRow.Children.Add(editor);
        root.Children.Add(editorRow);
        var hint = new TextBlock
        {
            Text = DefaultsStore.BundledEditor is null
                ? "Например notepad.exe или C:\\Program Files\\Notepad++\\notepad++.exe"
                : "По умолчанию — Notepad++ из комплекта (Tools\\Notepad++ рядом с программой). Пусто — вернуть его. Блокнот: C:\\Windows\\notepad.exe",
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 18),
            TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(hint);
        var confirmCopy = new CheckBox
        {
            Content = "Спрашивать перед копированием (как в WinSCP)",
            ToolTip = "Окно «Копировать … в:» перед каждой передачей в SSH Files: папку назначения можно поправить",
            IsChecked = DefaultsStore.ConfirmCopy,
            Margin = new Thickness(0, -8, 0, 18)
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(confirmCopy, "SetConfirmCopy");
        root.Children.Add(confirmCopy);
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "Программы (*.exe)|*.exe|Все файлы|*.*", Title = "Редактор для F4" };
            try
            {
                var current = editor.Text.Trim().Trim('"');
                if (Path.IsPathRooted(current) && Directory.Exists(Path.GetDirectoryName(current)))
                    dlg.InitialDirectory = Path.GetDirectoryName(current);
            }
            catch
            {
                // путь из настройки может быть любым — тогда просто открываем по умолчанию
            }

            if (dlg.ShowDialog(window) == true) editor.Text = dlg.FileName;
        };

        root.Children.Add(Title("Снимки конфигов сетевых устройств"));
        var netPathRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var netBrowse = new Button { Content = "Обзор…", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(netBrowse, Dock.Right);
        var netPath = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(DefaultsStore.NetConfigPath)
                ? Path.Combine(DefaultsStore.AppDirectory, "netconfigs")
                : DefaultsStore.NetConfigPath,
            Height = 30
        };
        netPathRow.Children.Add(netBrowse);
        netPathRow.Children.Add(netPath);
        root.Children.Add(netPathRow);
        var netHint = new TextBlock
        {
            Text = "Каждый снимок зашифрован DPAPI под вашей учёткой Windows. Пусто в настройках — папка netconfigs рядом с LinuxOps.defaults.json.",
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap
        };
        netHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(netHint);
        root.Children.Add(new TextBlock { Text = "Срок хранения (дней)", Margin = new Thickness(0, 0, 0, 4) });
        var daysBox = new TextBox { Text = DefaultsStore.NetConfigRetentionDays.ToString(), Height = 30, Margin = new Thickness(0, 0, 0, 6) };
        root.Children.Add(daysBox);
        var daysHint = new TextBlock
        {
            Text = "По умолчанию 365. Последняя версия каждого устройства не удаляется. Чистка — при снятии снимка.",
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 18),
            TextWrapping = TextWrapping.Wrap
        };
        daysHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(daysHint);
        netBrowse.Click += (_, _) =>
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Папка снимков конфигов сетевых устройств",
                UseDescriptionForTitle = true,
                SelectedPath = Directory.Exists(netPath.Text) ? netPath.Text : DefaultsStore.AppDirectory
            };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                netPath.Text = dlg.SelectedPath;
        };

        // ---------- «Проекты»: токен GitHub ----------
        root.Children.Add(Title("Проекты (GitHub)"));
        var forget = false;
        string TokenState() => forget ? "Токен будет удалён при «Готово»."
            : DefaultsStore.GitHubToken.Length > 0 ? "Токен задан (хранится зашифрованным DPAPI под вашей учёткой Windows). Новый — введите ниже."
            : Environment.GetEnvironmentVariable(LinuxOps.Services.Projects.GitHubClient.TokenEnv) is { Length: > 0 }
                ? $"Токен берётся из переменной {LinuxOps.Services.Projects.GitHubClient.TokenEnv}. Заданный здесь — главнее."
                : "Токен не задан — вкладка «Projects» не сможет читать репозитории.";
        var tokenState = new TextBlock { Text = TokenState(), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), FontSize = 12 };
        System.Windows.Automation.AutomationProperties.SetAutomationId(tokenState, "SetGhState");
        root.Children.Add(tokenState);
        var tokenBox = new PasswordBox { Height = 30, Margin = new Thickness(0, 0, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetAutomationId(tokenBox, "SetGhToken");
        root.Children.Add(tokenBox);
        var ghRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var probe = new Button { Content = "Проверить доступ", MinWidth = 130 };
        probe.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        System.Windows.Automation.AutomationProperties.SetAutomationId(probe, "SetGhProbe");
        var forgetBtn = new Button { Content = "Забыть токен", MinWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
        forgetBtn.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        System.Windows.Automation.AutomationProperties.SetAutomationId(forgetBtn, "SetGhForget");
        ghRow.Children.Add(probe);
        ghRow.Children.Add(forgetBtn);
        root.Children.Add(ghRow);
        var probeResult = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(probeResult, "SetGhProbeResult");
        root.Children.Add(probeResult);
        var ghHint = new TextBlock
        {
            Text = "GitHub → Settings → Developer settings → Fine-grained tokens: репозитории — нужные (или все), права Contents: Read-only " +
                   "и Metadata: Read-only. Программа только читает файлы зависимостей основной ветки.",
            FontSize = 11.5, Margin = new Thickness(0, 0, 0, 18), TextWrapping = TextWrapping.Wrap
        };
        ghHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(ghHint);
        forgetBtn.Click += (_, _) => { forget = true; tokenBox.Clear(); tokenState.Text = TokenState(); probeResult.Text = ""; };
        tokenBox.PasswordChanged += (_, _) => { if (tokenBox.Password.Length > 0) forget = false; };
        probe.Click += async (_, _) =>
        {
            var token = tokenBox.Password.Trim().Length > 0 ? tokenBox.Password.Trim() : forget ? "" : LinuxOps.Services.Projects.GitHubClient.ConfiguredToken();
            if (token.Length == 0) { probeResult.Text = "Токен не задан."; return; }
            probe.IsEnabled = false;
            probeResult.Text = "Проверяю…";
            try
            {
                var gh = new LinuxOps.Services.Projects.GitHubClient(token);
                var who = await gh.WhoAmI(CancellationToken.None);
                var (repos, _) = await gh.ListRepos(CancellationToken.None);
                probeResult.Text = $"OK: {who}; доступно репозиториев: {repos.Count}.";
            }
            catch (Exception ex)
            {
                probeResult.Text = LinuxOps.Services.Projects.RepoSources.Why(ex, "GitHub");
            }
            finally { probe.IsEnabled = true; }
        };

        var gitLab = new GitLabSection(root);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Готово", MinWidth = 100, IsDefault = true };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "BtnPrimary");
        var cancel = new Button { Content = "Отмена", MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        ok.Click += (_, _) =>
        {
            if (!gitLab.Validate(window)) return;
            DefaultsStore.F4Editor = editor.Text;
            DefaultsStore.ConfirmCopy = confirmCopy.IsChecked == true;
            var path = netPath.Text.Trim().TrimEnd('\\', '/');
            var def = Path.Combine(DefaultsStore.AppDirectory, "netconfigs");
            DefaultsStore.NetConfigPath = string.Equals(path, def, StringComparison.OrdinalIgnoreCase) ? "" : path;
            if (!int.TryParse(daysBox.Text.Trim(), out var days) || days <= 0) days = 365;
            DefaultsStore.NetConfigRetentionDays = days;
            if (tokenBox.Password.Trim().Length > 0) DefaultsStore.GitHubToken = tokenBox.Password.Trim();
            else if (forget) DefaultsStore.GitHubToken = "";
            gitLab.Save();
            window.DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        // разделов много — на небольшом экране окно прокручивается
        window.Content = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = SystemParameters.WorkArea.Height - 80
        };

        // «Отмена» возвращает тему, с которой окно открыли.
        if (window.ShowDialog() != true && ThemeManager.Mode != initial)
            ThemeManager.Apply(initial);
    }

    internal static TextBlock Title(string text)
    {
        var t = new TextBlock { Text = text, Margin = new Thickness(0, 0, 0, 10) };
        t.SetResourceReference(FrameworkElement.StyleProperty, "SectionTitle");
        return t;
    }
}
