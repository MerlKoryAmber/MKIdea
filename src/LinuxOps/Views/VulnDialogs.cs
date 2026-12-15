using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LinuxOps.Services;

namespace LinuxOps.Views;

/// <summary>Окно «Не касается нас»: что отметить (все CVE строки, одну CVE, строку целиком) и причина (обязательна).</summary>
public static class VulnDialogs
{
    public static (List<string> Cves, string Reason)? Accept(Window? owner, string host, VersionItem i)
    {
        var fg = new SolidColorBrush(Color.FromRgb(0xE8, 0xF1, 0xF7));
        var dim = new SolidColorBrush(Color.FromRgb(0x8E, 0xB8, 0xB0));
        var win = new Window
        {
            Title = "Не касается нас", Width = 560, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner, Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x1C, 0x2B)), ShowInTaskbar = false
        };
        AutomationProperties.SetAutomationId(win, "AcceptDialog");
        var root = new StackPanel { Margin = new Thickness(16) };
        var where = i.Container.Length == 0 ? "хост" : "контейнер " + i.Container;
        root.Children.Add(new TextBlock { Text = $"{host} · {where}: {i.ProductText} {i.Version}", Foreground = fg, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(new TextBlock
        {
            Text = "Отметка действует, пока на хосте эта версия: обновили или откатили — строка вернётся; новая CVE тоже будет видна. Запись — в History.",
            Foreground = dim, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 10), TextWrapping = TextWrapping.Wrap
        });

        var cves = i.NowCves.Concat(i.PlanCves).Select(c => c.Id).ToList();
        var what = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(what, "AcceptWhat");
        var values = new List<string>();
        if (cves.Count > 0)
        {
            what.Items.Add($"все CVE строки ({cves.Count}){(i.OwnReason && !i.RowAccepted ? " и саму строку" : "")}");
            values.Add("*");
            foreach (var c in cves) { what.Items.Add(c); values.Add(c); }
        }
        // «строку целиком» отдельно — только когда CVE нет: иначе строка с CVE осталась бы в плане (проверка Cursor 0.3.68)
        if (cves.Count == 0)
        {
            what.Items.Add($"строку целиком ({i.StateText})");
            values.Add("row");
        }
        what.SelectedIndex = 0;
        root.Children.Add(Label("Что отметить", dim));
        root.Children.Add(what);

        root.Children.Add(Label("Причина (обязательно): почему не касается", dim));
        var reason = new TextBox { MaxLength = 300, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(reason, "AcceptReason");
        root.Children.Add(reason);
        var err = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xA0, 0xA0)), Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(err, "AcceptError");
        root.Children.Add(err);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Отметить", MinWidth = 100, Height = 28, IsDefault = true };
        var cancel = new Button { Content = "Отмена", MinWidth = 90, Height = 28, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        AutomationProperties.SetAutomationId(ok, "AcceptOk");
        AutomationProperties.SetAutomationId(cancel, "AcceptCancel");
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        win.Content = root;

        (List<string>, string)? result = null;
        ok.Click += (_, _) =>
        {
            var why = reason.Text.Trim();
            if (why.Length == 0)
            {
                err.Text = "Укажите причину.";
                err.Visibility = Visibility.Visible;
                reason.Focus();
                return;
            }
            var v = values[Math.Max(0, what.SelectedIndex)];
            var list = v switch
            {
                "*" => cves.Concat(i.OwnReason && !i.RowAccepted ? new[] { "" } : Array.Empty<string>()).ToList(),
                "row" => new List<string> { "" },
                _ => new List<string> { v }
            };
            result = (list, why);
            win.DialogResult = true;
        };
        win.Loaded += (_, _) => reason.Focus();
        win.ShowDialog();
        return result;
    }

    private static TextBlock Label(string text, Brush fg) => new() { Text = text, Foreground = fg, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 3) };
}
