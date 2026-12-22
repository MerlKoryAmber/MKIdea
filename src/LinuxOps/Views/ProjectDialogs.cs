using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LinuxOps.Models;
using LinuxOps.Services;
using LinuxOps.Services.Projects;

namespace LinuxOps.Views;

/// <summary>Окна вкладки «Проекты»: выбор репозиториев GitHub / GitLab и развёртывания проекта на хостах.</summary>
public static class ProjectDialogs
{
    private static Window NewWindow(Window owner, string title, double width) => new()
    {
        Title = title,
        Width = width,
        SizeToContent = SizeToContent.Height,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Owner = owner,
        ResizeMode = ResizeMode.NoResize,
        ShowInTaskbar = false
    };

    private static TextBlock Muted(string text, Thickness margin)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = margin };
        t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return t;
    }

    private static Button Btn(string caption, bool primary = false, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button { Content = caption, MinWidth = 100, Height = 30, Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault, IsCancel = isCancel };
        b.SetResourceReference(FrameworkElement.StyleProperty, primary ? "BtnPrimary" : "Btn");
        return b;
    }

    /// <summary>Репозитории, к которым есть доступ, с галками; уже добавленные отмечены и недоступны. null — отмена.</summary>
    public static List<RepoInfo>? PickRepos(Window owner, List<RepoInfo> repos, HashSet<string> have, List<string> problems)
    {
        List<RepoInfo>? result = null;
        var window = NewWindow(owner, "Добавить проекты", 620);
        AutomationProperties.SetAutomationId(window, "PickReposDialog");
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };
        var head = new TextBlock { Text = $"Репозитории, к которым есть доступ: {repos.Count}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        var hint = Muted("Отметьте проекты для проверки. В репозиториях ничего не меняется — читаются только файлы зависимостей основной ветки.", new Thickness(0, 0, 0, 10));
        DockPanel.SetDock(hint, Dock.Top);
        root.Children.Add(hint);
        if (problems.Count > 0)
        {
            var warn = new TextBlock { Text = string.Join("\n", problems), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            warn.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            AutomationProperties.SetAutomationId(warn, "PickProblems");
            DockPanel.SetDock(warn, Dock.Top);
            root.Children.Add(warn);
        }
        var filterRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var filterLabel = new TextBlock { Text = "Найти:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var filter = new TextBox { Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(filter, "PickFilter");
        AutomationProperties.SetName(filter, "Найти проект");
        filterRow.Children.Add(filterLabel);
        filterRow.Children.Add(filter);
        DockPanel.SetDock(filterRow, Dock.Top);
        root.Children.Add(filterRow);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, RepoInfo Repo)>();
        foreach (var r in repos.OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var added = have.Contains(r.Key);
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new TextBlock { Text = r.FullName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var meta = string.Join(" · ", new[] { r.SourceName, r.Private ? "закрытый" : "открытый", r.Language, added ? "уже добавлен" : "" }.Where(s => s.Length > 0));
            line.Children.Add(Muted("   " + meta, new Thickness(0)));
            var cb = new CheckBox { Content = line, IsChecked = added, IsEnabled = !added, Margin = new Thickness(0, 3, 0, 3) };
            AutomationProperties.SetAutomationId(cb, "Repo_" + r.Key);
            AutomationProperties.SetName(cb, r.FullName);
            boxes.Add((cb, r));
            list.Children.Add(cb);
        }
        var scroll = new ScrollViewer { Content = list, Height = Math.Min(420, Math.Max(60, repos.Count * 26)), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(scroll);

        var all = Btn("Отметить все");
        all.ToolTip = "Отмечает показанные: с учётом «Найти»";
        AutomationProperties.SetAutomationId(all, "PickAll");
        all.Click += (_, _) => { foreach (var (b, _) in boxes) if (b.IsEnabled && b.Visibility == Visibility.Visible) b.IsChecked = true; };
        filter.TextChanged += (_, _) =>
        {
            foreach (var (b, r) in boxes)
                b.Visibility = $"{r.FullName} {r.SourceName}".Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        };
        var ok = Btn("Добавить", primary: true, isDefault: true);
        AutomationProperties.SetAutomationId(ok, "PickOk");
        ok.Click += (_, _) =>
        {
            result = boxes.Where(x => x.Box.IsEnabled && x.Box.IsChecked == true).Select(x => x.Repo).ToList();
            window.DialogResult = true;
        };
        buttons.Children.Add(all);
        buttons.Children.Add(ok);
        buttons.Children.Add(Btn("Отмена", isCancel: true));
        window.Content = root;
        window.ShowDialog();
        return result;
    }

    /// <summary>Развёртывания проекта: хост Inventory + контейнер (список с хоста) или папка приложения. null — отмена.</summary>
    public static List<ProjectDeploy>? EditDeploys(Window owner, string repo, List<ProjectDeploy> current, List<HostConfig> hosts)
    {
        List<ProjectDeploy>? result = null;
        var items = current.Select(d => new ProjectDeploy { Host = d.Host, Kind = d.Kind, Target = d.Target }).ToList();
        var window = NewWindow(owner, "Развёртывания проекта", 640);
        AutomationProperties.SetAutomationId(window, "DeploysDialog");
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        root.Children.Add(new TextBlock { Text = repo, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(Muted("Где проект работает. По SSH читается, что установлено на самом деле: pip list (Python), *.deps.json (.NET), " +
                                "node_modules (Node). На хосте ничего не ставится и не меняется.", new Thickness(0, 0, 0, 10)));

        var listBox = new ListBox { Height = 130, Margin = new Thickness(0, 0, 0, 6) };
        AutomationProperties.SetAutomationId(listBox, "DeploysList");
        void Refresh()
        {
            listBox.Items.Clear();
            foreach (var d in items) listBox.Items.Add(new ListBoxItem { Content = d.Display, Tag = d });
        }
        Refresh();
        root.Children.Add(listBox);
        var remove = Btn("Убрать выбранное");
        remove.HorizontalAlignment = HorizontalAlignment.Left;
        remove.Margin = new Thickness(0, 0, 0, 14);
        AutomationProperties.SetAutomationId(remove, "DeployRemove");
        remove.Click += (_, _) => { if (listBox.SelectedItem is ListBoxItem { Tag: ProjectDeploy d }) { items.Remove(d); Refresh(); } };
        root.Children.Add(remove);

        root.Children.Add(new TextBlock { Text = "Добавить развёртывание", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < 3; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Label(string text, int row)
        {
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 4) };
            Grid.SetRow(t, row);
            grid.Children.Add(t);
        }
        Label("Хост", 0);
        Label("Где", 1);
        Label("Имя / путь", 2);

        var hostBox = new ComboBox { Height = 28, Margin = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetAutomationId(hostBox, "DeployHost");
        foreach (var h in hosts.OrderBy(h => h.Title, StringComparer.OrdinalIgnoreCase)) hostBox.Items.Add(new ComboBoxItem { Content = $"{h.Title} ({h.Host})", Tag = h });
        if (hostBox.Items.Count > 0) hostBox.SelectedIndex = 0;
        Grid.SetColumn(hostBox, 1);
        Grid.SetColumnSpan(hostBox, 2);
        grid.Children.Add(hostBox);

        var kindPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        var kindContainer = new RadioButton { Content = "контейнер docker / podman", IsChecked = true, GroupName = "deploykind", Margin = new Thickness(0, 0, 18, 0) };
        var kindPath = new RadioButton { Content = "папка приложения на хосте", GroupName = "deploykind" };
        AutomationProperties.SetAutomationId(kindContainer, "DeployKindContainer");
        AutomationProperties.SetAutomationId(kindPath, "DeployKindPath");
        kindPanel.Children.Add(kindContainer);
        kindPanel.Children.Add(kindPath);
        Grid.SetRow(kindPanel, 1);
        Grid.SetColumn(kindPanel, 1);
        Grid.SetColumnSpan(kindPanel, 2);
        grid.Children.Add(kindPanel);

        var target = new ComboBox { IsEditable = true, Height = 28, Margin = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetAutomationId(target, "DeployTarget");
        Grid.SetRow(target, 2);
        Grid.SetColumn(target, 1);
        grid.Children.Add(target);
        var find = Btn("Контейнеры хоста");
        AutomationProperties.SetAutomationId(find, "DeployFindContainers");
        find.Margin = new Thickness(8, 4, 0, 4);
        Grid.SetRow(find, 2);
        Grid.SetColumn(find, 2);
        grid.Children.Add(find);
        root.Children.Add(grid);

        var note = Muted("Контейнер — имя из «docker ps». Папка — где лежит приложение: venv Python (…/venv, …/.venv), публикация .NET или папка с node_modules; " +
                         "если рядом выпуски и ссылка current — берётся действующий.", new Thickness(90, 0, 0, 8));
        root.Children.Add(note);
        kindPath.Checked += (_, _) => find.IsEnabled = false;
        kindContainer.Checked += (_, _) => find.IsEnabled = true;

        // окно могут закрыть, пока ищем (SSH медленный или ждёт ответа про ключ хоста) — тогда ответ просто не показываем
        var closed = false;
        window.Closed += (_, _) => closed = true;
        find.Click += async (_, _) =>
        {
            if (hostBox.SelectedItem is not ComboBoxItem { Tag: HostConfig h }) return;
            find.IsEnabled = false;
            var was = find.Content;
            find.Content = "Ищу…";
            try
            {
                var list = await Task.Run(() => ProjectHostScan.Containers(h, CancellationToken.None));
                if (closed) return;
                target.Items.Clear();
                foreach (var (name, image) in list) target.Items.Add(new ComboBoxItem { Content = $"{name}  ({image})", Tag = name });
                if (list.Count == 0) AppDialog.Info(window, $"На {h.Title} нет запущенных контейнеров.", window.Title);
                else target.IsDropDownOpen = true;
            }
            catch (Exception ex)
            {
                if (!closed) AppDialog.Info(window, $"{h.Title}: {ex.Message}", window.Title);
            }
            finally
            {
                find.Content = was;
                find.IsEnabled = kindContainer.IsChecked == true;
            }
        };

        var add = Btn("Добавить");
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(90, 0, 0, 0);
        AutomationProperties.SetAutomationId(add, "DeployAdd");
        add.Click += (_, _) =>
        {
            if (hostBox.SelectedItem is not ComboBoxItem { Tag: HostConfig h })
            {
                AppDialog.Info(window, "Выберите хост Inventory.", window.Title);
                return;
            }
            var value = target.SelectedItem is ComboBoxItem { Tag: string tag } && target.Text.StartsWith(tag, StringComparison.Ordinal) ? tag : target.Text.Trim();
            var kind = kindPath.IsChecked == true ? "path" : "container";
            if (value.Length == 0)
            {
                AppDialog.Info(window, kind == "path" ? "Укажите папку приложения на хосте." : "Укажите имя контейнера (или «Контейнеры хоста»).", window.Title);
                return;
            }
            if (kind == "path" && !value.StartsWith('/'))
            {
                AppDialog.Info(window, "Папка на хосте — полный путь от корня: /opt/app", window.Title);
                return;
            }
            if (kind == "path") value = value.Length > 1 ? value.TrimEnd('/') : value;
            if (items.Any(d => d.Host == h.Title && d.Kind == kind && d.Target == value)) return;
            items.Add(new ProjectDeploy { Host = h.Title, Kind = kind, Target = value });
            target.Text = "";
            Refresh();
        };
        root.Children.Add(add);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = Btn("Готово", primary: true, isDefault: false);
        AutomationProperties.SetAutomationId(ok, "DeploysOk");
        ok.Click += (_, _) => { result = items; window.DialogResult = true; };
        buttons.Children.Add(ok);
        buttons.Children.Add(Btn("Отмена", isCancel: true));
        root.Children.Add(buttons);
        if (hosts.Count == 0)
        {
            hostBox.IsEnabled = add.IsEnabled = find.IsEnabled = false;
            root.Children.Insert(2, Muted("В Inventory нет хостов Linux — сначала добавьте хост.", new Thickness(0, 0, 0, 8)));
        }
        window.Content = root;
        window.ShowDialog();
        return result;
    }
}
