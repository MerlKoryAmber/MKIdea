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

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Готово", MinWidth = 100, IsDefault = true };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "BtnPrimary");
        var cancel = new Button { Content = "Отмена", MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        ok.Click += (_, _) =>
        {
            DefaultsStore.F4Editor = editor.Text;
            DefaultsStore.ConfirmCopy = confirmCopy.IsChecked == true;
            var path = netPath.Text.Trim().TrimEnd('\\', '/');
            var def = Path.Combine(DefaultsStore.AppDirectory, "netconfigs");
            DefaultsStore.NetConfigPath = string.Equals(path, def, StringComparison.OrdinalIgnoreCase) ? "" : path;
            if (!int.TryParse(daysBox.Text.Trim(), out var days) || days <= 0) days = 365;
            DefaultsStore.NetConfigRetentionDays = days;
            window.DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        window.Content = root;

        // «Отмена» возвращает тему, с которой окно открыли.
        if (window.ShowDialog() != true && ThemeManager.Mode != initial)
            ThemeManager.Apply(initial);
    }

    private static TextBlock Title(string text)
    {
        var t = new TextBlock { Text = text, Margin = new Thickness(0, 0, 0, 10) };
        t.SetResourceReference(FrameworkElement.StyleProperty, "SectionTitle");
        return t;
    }
}
