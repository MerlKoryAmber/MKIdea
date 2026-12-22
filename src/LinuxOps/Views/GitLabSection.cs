using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LinuxOps.Services;
using LinuxOps.Services.Projects;

namespace LinuxOps.Views;

/// <summary>⚙ Настройки → «Проекты (GitLab)»: адрес сервера, токен, проверка доступа.</summary>
internal sealed class GitLabSection
{
    private readonly TextBox _url = new() { Height = 30, Margin = new Thickness(0, 0, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly PasswordBox _token = new() { Height = 30, Margin = new Thickness(0, 0, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _ignoreCert = new() { Content = "Не проверять сертификат (самоподписанный)", Margin = new Thickness(0, 2, 0, 8) };
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
    private readonly (string Url, string Token, bool IgnoreCert) _saved = DefaultsStore.GitLab;
    private bool _forget;

    public GitLabSection(Panel root)
    {
        root.Children.Add(SettingsWindow.Title("Проекты (GitLab)"));
        root.Children.Add(Caption("Адрес сервера"));
        _url.Text = _saved.Url;
        root.Children.Add(_url);
        root.Children.Add(Caption("Токен"));
        root.Children.Add(_token);
        root.Children.Add(_state);
        _ignoreCert.IsChecked = _saved.IgnoreCert;
        root.Children.Add(_ignoreCert);

        var probe = Button("Проверить доступ", 130, "SetGlProbe");
        var forget = Button("Забыть токен", 110, "SetGlForget");
        forget.Margin = new Thickness(8, 0, 0, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(probe);
        row.Children.Add(forget);
        root.Children.Add(row);
        root.Children.Add(_result);
        var hint = new TextBlock
        {
            Text = "Адрес — свой сервер (https://git.example.ru) или https://gitlab.com. Токен: GitLab → Edit profile → Access tokens, право read_api. " +
                   "На своём сервере видны все проекты, доступные владельцу токена, на gitlab.com — где он участник. Для закрытых нужна роль не ниже Reporter.",
            FontSize = 11.5, Margin = new Thickness(0, 0, 0, 18), TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(hint);

        AutomationProperties.SetAutomationId(_url, "SetGlUrl");
        AutomationProperties.SetName(_url, "Адрес GitLab");
        AutomationProperties.SetAutomationId(_token, "SetGlToken");
        AutomationProperties.SetName(_token, "Токен GitLab");
        AutomationProperties.SetAutomationId(_ignoreCert, "SetGlIgnoreCert");
        AutomationProperties.SetAutomationId(_state, "SetGlState");
        AutomationProperties.SetAutomationId(_result, "SetGlProbeResult");

        _url.TextChanged += (_, _) => ShowState();
        _token.PasswordChanged += (_, _) => { if (_token.Password.Length > 0) _forget = false; ShowState(); };
        forget.Click += (_, _) => { _forget = true; _token.Clear(); _result.Text = ""; ShowState(); };
        probe.Click += async (_, _) =>
        {
            if (GitLabClient.Normalize(_url.Text, out var server) is { } bad) { _result.Text = bad; return; }
            var token = Token(server);
            if (token.Length == 0) { _result.Text = "Введите токен."; return; }
            probe.IsEnabled = false;
            _result.Text = "Проверяю…";
            try
            {
                var gl = new GitLabClient(server, token, _ignoreCert.IsChecked == true);
                var who = await gl.WhoAmI(CancellationToken.None);
                var (repos, truncated) = await gl.ListRepos(CancellationToken.None);
                _result.Text = $"OK: {who}; доступно проектов: {(truncated ? "больше " : "")}{repos.Count}."
                               + (server.StartsWith("http://", StringComparison.Ordinal) ? " Внимание: http — токен идёт по сети открытым текстом." : "");
            }
            catch (Exception ex) { _result.Text = RepoSources.Why(ex, "GitLab"); }
            finally { probe.IsEnabled = true; }
        };
        ShowState();
    }

    /// <summary>Введённый токен, иначе сохранённый — но только для того сервера, для которого он задан: на чужой адрес не уходит.</summary>
    private string Token(string server) => _token.Password.Trim().Length > 0 ? _token.Password.Trim()
        : _forget || !string.Equals(server, _saved.Url, StringComparison.OrdinalIgnoreCase) ? "" : _saved.Token;

    private void ShowState()
    {
        var valid = GitLabClient.Normalize(_url.Text, out var server) is null;
        _state.Text = _token.Password.Length > 0 ? "Новый токен сохранится при «Готово»."
            : _forget ? "Токен будет удалён при «Готово»."
            : _saved.Token.Length == 0 ? "Токен не задан — проекты GitLab не читаются."
            : valid && Token(server).Length > 0 ? "Токен задан (хранится зашифрованным DPAPI под вашей учёткой Windows). Новый — введите выше."
            : "Адрес изменён — введите токен этого сервера.";
    }

    /// <summary>Адрес с ошибкой не сохраняем; пустой — GitLab не используется.</summary>
    public bool Validate(Window owner)
    {
        if (_url.Text.Trim().Length == 0 && _token.Password.Length == 0) return true;
        if (GitLabClient.Normalize(_url.Text, out _) is not { } bad) return true;
        AppDialog.Info(owner, bad, "Настройки");
        return false;
    }

    public void Save()
    {
        GitLabClient.Normalize(_url.Text, out var server);
        var next = (Url: server, Token: Token(server), IgnoreCert: _ignoreCert.IsChecked == true);
        if (next != _saved) DefaultsStore.GitLab = next;
    }

    private static TextBlock Caption(string text) => new() { Text = text, Margin = new Thickness(0, 0, 0, 4) };

    private static Button Button(string text, double width, string id)
    {
        var b = new Button { Content = text, MinWidth = width };
        b.SetResourceReference(FrameworkElement.StyleProperty, "Btn");
        AutomationProperties.SetAutomationId(b, id);
        return b;
    }
}
