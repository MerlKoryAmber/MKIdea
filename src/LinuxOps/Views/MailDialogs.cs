using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LinuxOps.Services;
using LinuxOps.Services.Mail;

namespace LinuxOps.Views;

/// <summary>Окна вкладки «Mail»: подключение к Exchange и подтверждение удаления.</summary>
public static class MailDialogs
{
    public sealed record DeletePlan(bool Hard, string ExportTo, List<MailHit> Hits);
    internal static string ExportTo { get; private set; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LinuxOps-mail");

    /// <summary>Создаёт папку для копии и запоминает её. Возвращает текст ошибки или null.</summary>
    internal static string? PrepareFolder(string to)
    {
        if (!System.IO.Path.IsPathFullyQualified(to)) return "Укажите папку для копии полностью, например D:\\mail.";
        try { System.IO.Directory.CreateDirectory(to); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException) { return "Папка для копии недоступна: " + ex.Message; }
        ExportTo = to;
        return null;
    }

    /// <summary>Подтверждение удаления: что удаляем, как и куда положить копию. null — отказались.</summary>
    public static DeletePlan? Delete(Window owner, IReadOnlyList<MailHit> rows)
    {
        var window = new Window
        {
            Title = "Удаление писем", Width = 600, SizeToContent = SizeToContent.Height, Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        AutomationProperties.SetAutomationId(window, "MailDeleteDialog");
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        TextBlock Line(string text, string brush = "TextBrush", double size = 13)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            root.Children.Add(t);
            return t;
        }
        T Named<T>(T c, string id) where T : FrameworkElement { AutomationProperties.SetAutomationId(c, id); return c; }

        // одно письмо может лежать в нескольких ящиках: удаляем из отмеченных
        var all = rows.SelectMany(h => h.Copies.Prepend(h)).ToList();
        var hits = all;
        var summary = Named(Line(""), "MailDelSummary");
        summary.FontWeight = FontWeights.SemiBold;
        var groups = rows.GroupBy(h => (h.SenderText, h.SubjectText)).OrderByDescending(g => g.Count()).ToList();
        Named(Line(string.Join("\n", groups.Take(6).Select(g => $"• {g.Key.SubjectText} — {g.Key.SenderText}: {g.Count()}")) + (groups.Count > 6 ? $"\n… и ещё разных писем: {groups.Count - 6}" : ""), "MutedBrush", 12), "MailDelList");

        var picks = new List<CheckBox>();
        if (all.Count > rows.Count)
        {
            Line("Письма лежат в нескольких ящиках. Удалить из отмеченных:");
            var list = new StackPanel();
            foreach (var g in all.GroupBy(h => h.Mailbox, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var pick = Named(new CheckBox { Content = new TextBlock { Text = $"{g.Key} — писем: {g.Count()}" }, Tag = g.Key, IsChecked = true, Margin = new Thickness(0, 2, 0, 2) }, "MailDelBox");
                AutomationProperties.SetName(pick, g.Key);
                picks.Add(pick);
                list.Children.Add(pick);
            }
            root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 8) });
        }

        var soft = Named(new RadioButton { Content = "С возможностью восстановления", IsChecked = true, Margin = new Thickness(0, 4, 0, 2) }, "MailDelSoft");
        var hard = Named(new RadioButton { Content = "Безвозвратно", Margin = new Thickness(0, 4, 0, 2) }, "MailDelHard");
        root.Children.Add(soft);
        Line("Письма уйдут в «Восстановить удалённые элементы» Outlook, пока не выйдет срок хранения базы (обычно 14 дней).", "MutedBrush", 11.5).Margin = new Thickness(22, 0, 0, 2);
        root.Children.Add(hard);
        Line("Вернуть нельзя, кроме резервной копии. При включённом удержании ящика Exchange сохранит свою копию.", "MutedBrush", 11.5).Margin = new Thickness(22, 0, 0, 8);
        var inDumpster = all.Count(h => h.InRecoverable);
        if (inDumpster > 0) Line($"Уже лежат в восстановимых: {inDumpster}. Их удаляет только «Безвозвратно».", "WarnBrush", 12);

        var copy = Named(new CheckBox { Content = "Сначала выгрузить копию в .eml — невыгруженные письма не удаляются", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) }, "MailDelCopy");
        root.Children.Add(copy);
        var folder = Named(new TextBox { Text = ExportTo, Height = 28, VerticalContentAlignment = VerticalAlignment.Center }, "MailDelFolder");
        AutomationProperties.SetName(folder, "Папка для копии");
        var browse = Named(new Button { Content = "Обзор…", Height = 28, MinWidth = 80, Margin = new Thickness(6, 0, 0, 0) }, "MailDelBrowse");
        browse.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        browse.Click += (_, _) =>
        {
            var d = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для копии писем" };
            if (d.ShowDialog(window) == true) folder.Text = d.FolderName;
        };
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(folder);
        root.Children.Add(row);

        var ask = Line("");
        var number = Named(new TextBox { Height = 28, Width = 120, HorizontalAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) }, "MailDelNumber");
        AutomationProperties.SetName(number, "Число писем");
        root.Children.Add(number);
        var error = Named(Line("", "ErrorBrush", 12), "MailDelError");

        Button Btn(string caption, string id, string style)
        {
            var b = Named(new Button { Content = caption, MinWidth = 100, Height = 30, Margin = new Thickness(8, 0, 0, 0) }, id);
            b.SetResourceReference(FrameworkElement.StyleProperty, style);
            return b;
        }
        var ok = Btn("Удалить", "MailDelOk", "BtnPrimary");
        var cancel = Btn("Отмена", "MailDelCancel", "Btn");
        ok.IsEnabled = false;
        cancel.IsCancel = true;
        void Count()
        {
            hits = picks.Count == 0 ? all : all.Where(h => picks.Any(p => p.IsChecked == true && h.Mailbox.Equals((string)p.Tag, StringComparison.OrdinalIgnoreCase))).ToList();
            summary.Text = $"Писем: {hits.Count}, ящиков: {hits.Select(h => h.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase).Count()}" + (all.Count > rows.Count ? $" (разных писем: {rows.Count})" : "");
            ask.Text = $"Чтобы подтвердить, введите число писем: {hits.Count}";
            ok.IsEnabled = hits.Count > 0 && number.Text.Trim() == hits.Count.ToString();
        }
        foreach (var p in picks) { p.Checked += (_, _) => Count(); p.Unchecked += (_, _) => Count(); }
        number.TextChanged += (_, _) => Count();
        Count();
        copy.Checked += (_, _) => folder.IsEnabled = browse.IsEnabled = true;
        copy.Unchecked += (_, _) => folder.IsEnabled = browse.IsEnabled = false;
        DeletePlan? plan = null;
        ok.Click += (_, _) =>
        {
            var to = copy.IsChecked == true ? folder.Text.Trim() : "";
            if (copy.IsChecked == true)
            {
                if (PrepareFolder(to) is { } bad) { error.Text = bad; return; }
            }
            plan = new DeletePlan(hard.IsChecked == true, to, hits);
            window.DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        window.Content = root;
        number.Loaded += (_, _) => number.Focus();
        window.ShowDialog();
        return plan;
    }

    /// <summary>true — подключение сохранено.</summary>
    public static bool Connection(Window owner)
    {
        var saved = DefaultsStore.Mail;
        var window = new Window
        {
            Title = "Подключение к Exchange", Width = 560, SizeToContent = SizeToContent.Height, Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        AutomationProperties.SetAutomationId(window, "MailConnectionDialog");
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };

        T Add<T>(string label, T box, string id) where T : Control
        {
            root.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) });
            box.Height = 30;
            box.Margin = new Thickness(0, 0, 0, id is "MailSetUrl" or "MailSetDc" or "MailSetBox" ? 3 : 8);
            box.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAutomationId(box, id);
            AutomationProperties.SetName(box, label);
            root.Children.Add(box);
            return box;
        }
        TextBlock Note(string text, string brush = "MutedBrush")
        {
            var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            root.Children.Add(t);
            return t;
        }

        var url = Add("Сервер Exchange (2019 или SE)", new TextBox { Text = saved.Url }, "MailSetUrl");
        Note("Только имя сервера, например mail.example.ru — остальной адрес программа добавит сама. Только https.");
        var ignore = new CheckBox { Content = "Не проверять сертификат (самоподписанный)", IsChecked = saved.IgnoreCert, Margin = new Thickness(0, 0, 0, 10) };
        AutomationProperties.SetAutomationId(ignore, "MailSetIgnoreCert");
        root.Children.Add(ignore);
        var current = new CheckBox { Content = "Под текущей учёткой Windows: " + (MailServer.Empty with { Current = true }).Account, IsChecked = saved.Current, Margin = new Thickness(0, 0, 0, 10),
            ToolTip = "Имя, пароль и контроллер домена не нужны: вход доменный, контроллер Windows находит сама" };
        AutomationProperties.SetAutomationId(current, "MailSetCurrent");
        root.Children.Add(current);
        var user = Add("Учётка поиска (ДОМЕН\\имя)", new TextBox { Text = saved.User }, "MailSetUser");
        var pass = Add("Пароль", new PasswordBox(), "MailSetPassword");
        var state = Note("");
        AutomationProperties.SetAutomationId(state, "MailSetState");
        var dc = Add("Контроллер домена (список ящиков, группы, OU)", new TextBox { Text = saved.Directory }, "MailSetDc");
        Note("Например dc-01.example.ru. Для поиска по указанным ящикам не нужен.");
        var box = Add("Ящик для проверки", new TextBox(), "MailSetBox");
        Note("Например user@example.ru. Писем проверка не читает.");
        var basic = new CheckBox { Content = "Exchange PowerShell: вход Basic по HTTPS (компьютер не в домене)", IsChecked = saved.ShellBasic, Margin = new Thickness(0, 0, 0, 8),
            ToolTip = "Для «Кому пришло» и PST. Без отметки — Kerberos. Для Basic он должен быть включён у каталога PowerShell на Exchange" };
        AutomationProperties.SetAutomationId(basic, "MailSetBasic");
        root.Children.Add(basic);
        Note("Учётке — отдельной или текущей — нужна роль Exchange «ApplicationImpersonation». Она даёт полный доступ к ящикам, поэтому лучше отдельная учётка, а роль ограничьте нужными ящиками. Для «Кому пришло» — ещё роль «Message Tracking», для PST — «Mailbox Import Export». " +
             "Пароль хранится зашифрованным (DPAPI) под вашей учёткой Windows. Все действия с письмами пишутся в History.");
        var result = Note("", "TextBrush");
        AutomationProperties.SetAutomationId(result, "MailSetResult");

        // сохранённый пароль — только для тех же сервера и учётки: на другой адрес он не уходит
        bool Same(string u) => saved.Password.Length > 0 && string.Equals(u, saved.Url, StringComparison.OrdinalIgnoreCase) && string.Equals(user.Text.Trim(), saved.User, StringComparison.OrdinalIgnoreCase)
            && string.Equals(dc.Text.Trim(), saved.Directory, StringComparison.OrdinalIgnoreCase);
        void ShowState()
        {
            var own = current.IsChecked != true;
            user.IsEnabled = pass.IsEnabled = dc.IsEnabled = basic.IsEnabled = own;
            MailServer.Normalize(url.Text, out var u);
            state.Text = !own ? MailServer.LocalLogon ? "Вы вошли в Windows локальной учёткой — Exchange её, скорее всего, не примет." : "Пароль не нужен. Роли Exchange нужны этой учётке." : pass.Password.Length > 0 ? "Новый пароль сохранится." : Same(u) ? "Пароль задан. Новый — введите выше." : saved.Password.Length > 0 ? "Сервер, учётка или контроллер изменены — введите пароль." : "Введите пароль.";
        }
        string? Read(out MailServer server)
        {
            server = MailServer.Empty;
            if (MailServer.Normalize(url.Text, out var u) is { } bad) return bad;
            if (current.IsChecked == true)
            {
                // прежние имя и пароль остаются на случай возврата, но пароль — только для того же сервера
                server = saved with { Url = u, IgnoreCert = ignore.IsChecked == true, Current = true, Password = string.Equals(u, saved.Url, StringComparison.OrdinalIgnoreCase) ? saved.Password : "" };
                return null;
            }
            if (user.Text.Trim().Length == 0) return "Укажите учётку поиска.";
            var p = pass.Password.Length > 0 ? pass.Password : Same(u) ? saved.Password : "";
            if (p.Length == 0) return "Введите пароль.";
            server = new MailServer(u, user.Text.Trim(), p, ignore.IsChecked == true, dc.Text.Trim(), basic.IsChecked == true);
            return null;
        }
        url.TextChanged += (_, _) => ShowState();
        user.TextChanged += (_, _) => ShowState();
        dc.TextChanged += (_, _) => ShowState();
        pass.PasswordChanged += (_, _) => ShowState();
        current.Checked += (_, _) => ShowState();
        current.Unchecked += (_, _) => ShowState();
        ShowState();

        Button Btn(string caption, string id, bool primary = false)
        {
            var b = new Button { Content = caption, MinWidth = 100, Height = 30, Margin = new Thickness(8, 0, 0, 0) };
            b.SetResourceReference(FrameworkElement.StyleProperty, primary ? "BtnPrimary" : "Btn");
            AutomationProperties.SetAutomationId(b, id);
            return b;
        }
        using var closed = new CancellationTokenSource();
        var probe = Btn("Проверить", "MailSetProbe");
        var ok = Btn("Сохранить", "MailSetOk", primary: true);
        var cancel = Btn("Отмена", "MailSetCancel");
        ok.IsDefault = cancel.IsCancel = true;
        var done = false;
        probe.Click += async (_, _) =>
        {
            if (Read(out var s) is { } bad) { result.Text = bad; return; }
            if (box.Text.Trim().IndexOf('@') <= 0) { result.Text = "Укажите ящик для проверки: вход и права проверяются на нём, писем проверка не читает."; return; }
            probe.IsEnabled = false;
            result.Text = "Проверяю…";
            try
            {
                var r = await Task.WhenAll(MailSearch.Probe(s, box.Text.Trim(), closed.Token), MailDirectory.Probe(s, closed.Token), ExchangeShell.Probe(s, closed.Token));
                result.Text = string.Join("\n", r);
            }
            catch (OperationCanceledException) { }
            finally { probe.IsEnabled = true; }
        };
        ok.Click += (_, _) =>
        {
            if (Read(out var s) is { } bad) { result.Text = bad; return; }
            DefaultsStore.Mail = s;
            done = true;
            window.DialogResult = true;
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(probe);
        row.Children.Add(ok);
        row.Children.Add(cancel);
        root.Children.Add(row);
        window.Content = root;
        window.ShowDialog();
        closed.Cancel();
        return done;
    }
}
