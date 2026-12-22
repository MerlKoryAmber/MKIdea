using System.Windows;
using LinuxOps.Services.Mail;
using LinuxOps.ViewModels;

namespace LinuxOps.Views;

/// <summary>Выгрузка ящиков в PST: создание заданий Exchange и их ход. Закрытие окна задания не прерывает.</summary>
public partial class MailPstWindow : Window
{
    private readonly MailServer _server;
    private readonly CancellationTokenSource _closed = new();
    private static string _lastFolder = "";
    private List<MailPstJob> _jobs = [];

    public MailPstWindow(MailServer server, IEnumerable<string> boxes)
    {
        InitializeComponent();
        _server = server;
        BoxesBox.Text = string.Join("\r\n", boxes);
        FolderBox.Text = _lastFolder;
        Closed += (_, _) => _closed.Cancel();
    }

    private async Task Work(string status, Func<ExchangeShell, CancellationToken, Task> action)
    {
        StartBtn.IsEnabled = RefreshBtn.IsEnabled = ClearBtn.IsEnabled = false;
        ErrorText.Text = "";
        StatusText.Text = status;
        var token = _closed.Token;
        try
        {
            await using var shell = await Task.Run(() => ExchangeShell.Open(_server, token), token);
            await action(shell, token);
            // ход показываем, пока окно открыто; сами задания идут на сервере
            while (true)
            {
                _jobs = await MailPst.Jobs(shell, token);
                Rows.ItemsSource = _jobs;
                var run = _jobs.Count(j => !j.Finished);
                StatusText.Text = _jobs.Count == 0 ? "Заданий, созданных из LinuxOps, нет." : $"Заданий: {_jobs.Count}, выполняется: {run}, с ошибкой: {_jobs.Count(j => j.Status == "Failed")}" + (run > 0 ? ". Окно можно закрыть: выгрузка идёт на сервере" : "");
                ClearBtn.IsEnabled = false;
                if (run == 0) break;
                await Task.Delay(5000, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusText.Text = "Не выполнено.";
            ErrorText.Text = ex.Message;
        }
        finally
        {
            StartBtn.IsEnabled = RefreshBtn.IsEnabled = true;
            ClearBtn.IsEnabled = _jobs.Any(j => j.Finished);
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        MailPstOptions o;
        List<MailBox> boxes;
        try
        {
            boxes = MailDirectory.Parse(BoxesBox.Text);
            o = new MailPstOptions
            {
                Folder = FolderBox.Text, From = MailViewModel.ParseDate(FromBox.Text, "с"), To = MailViewModel.ParseDate(ToBox.Text, "по"),
                Sender = SenderBox.Text, Subject = SubjectBox.Text, Archive = ArchiveBox.IsChecked == true
            };
            if (o.Problem() is { } bad) throw new InvalidOperationException(bad);
        }
        catch (InvalidOperationException ex) { AppDialog.Info(this, ex.Message, "Mail"); return; }
        if (!AppDialog.Confirm(this, $"Выгрузить в PST ящиков: {boxes.Count}?\nЧто: {(o.Filter().Length == 0 ? "ящик целиком" : "письма по условиям")}{(o.Archive ? ", и архив" : "")}\nКуда: {o.Folder.Trim()}", "Mail")) return;
        _lastFolder = FolderBox.Text.Trim();
        List<string> errors = [];
        await Work("Подключаюсь к Exchange PowerShell…", async (shell, token) =>
        {
            errors = await MailPst.Start(shell, boxes, o, m => Dispatcher.BeginInvoke(() => StatusText.Text = m), token);
            ErrorText.Text = string.Join("\n", errors.Take(10));
            MailViewModel.Log("Mail: выгрузка в PST", errors.Count == 0 ? "OK" : "WARN", $"Ящиков: {boxes.Count}, ошибок: {errors.Count}, папка {o.Folder.Trim()}",
                $"Ящики: {string.Join("; ", boxes.Select(b => b.Address))}\nУсловия: {o.Describe()}\nУчётка: {_server.Account}\n{string.Join("\n", errors)}", "export");
        });
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Work("Читаю задания…", (_, _) => Task.CompletedTask);

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        var done = _jobs.Where(j => j.Finished).ToList();
        await Work("Убираю завершённые…", async (shell, token) =>
        {
            var errors = await MailPst.Clear(shell, done, token);
            ErrorText.Text = string.Join("\n", errors.Take(10));
        });
    }
}