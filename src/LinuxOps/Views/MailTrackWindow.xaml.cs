using System.IO;
using System.Text;
using System.Windows;
using LinuxOps.Services.Mail;
using LinuxOps.ViewModels;
using Microsoft.Win32;

namespace LinuxOps.Views;

/// <summary>«Кому пришло»: журнал доставки Exchange по выбранному письму или своим условиям.</summary>
public partial class MailTrackWindow : Window
{
    private readonly MailServer _server;
    private CancellationTokenSource? _cts;
    private MailTrackReport? _report;

    public MailTrackWindow(MailServer server, MailTrackQuery q, bool find)
    {
        InitializeComponent();
        _server = server;
        SenderBox.Text = q.Sender;
        RecipientBox.Text = q.Recipient;
        SubjectBox.Text = q.Subject;
        IdBox.Text = q.MessageId;
        FromBox.Text = q.From.ToString("dd.MM.yyyy");
        ToBox.Text = q.To.ToString("dd.MM.yyyy");
        if (find) Loaded += (_, _) => Find_Click(this, new RoutedEventArgs());
        Closed += (_, _) => _cts?.Cancel();
    }

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        MailTrackQuery q;
        try
        {
            q = new MailTrackQuery
            {
                Sender = SenderBox.Text, Recipient = RecipientBox.Text, Subject = SubjectBox.Text, MessageId = IdBox.Text,
                From = MailViewModel.ParseDate(FromBox.Text, "с") ?? throw new InvalidOperationException("Укажите дату «с»."), To = MailViewModel.ParseDate(ToBox.Text, "по") ?? DateTime.Today
            };
            if (q.Problem() is { } bad) throw new InvalidOperationException(bad);
        }
        catch (InvalidOperationException ex) { AppDialog.Info(this, ex.Message, "Mail"); return; }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        FindBtn.IsEnabled = SaveBtn.IsEnabled = false;
        StopBtn.IsEnabled = true;
        Rows.ItemsSource = null;
        NotesText.Text = "";
        _report = null;
        try
        {
            var r = await Task.Run(() => MailTracking.Run(_server, q, m => Dispatcher.BeginInvoke(() => { if (_cts is not null) SummaryText.Text = m; }), token));
            _report = r;
            Rows.ItemsSource = r.Rows;
            SummaryText.Text = r.Summary;
            NotesText.Text = r.Notes;
            MailViewModel.Log("Mail: кому пришло", r.Notes.Length == 0 ? "OK" : "WARN", r.Summary, $"Условия: {q.Describe()}\nУчётка: {_server.Account}\n{r.Notes}");
        }
        catch (OperationCanceledException) { SummaryText.Text = "Остановлено."; }
        catch (Exception ex)
        {
            SummaryText.Text = "Журнал не прочитан.";
            NotesText.Text = ex.Message;
            MailViewModel.Log("Mail: кому пришло", "FAIL", ex.Message, $"Условия: {q.Describe()}\nУчётка: {_server.Account}");
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            FindBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
            SaveBtn.IsEnabled = _report is { Rows.Count: > 0 };
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        var dlg = new SaveFileDialog { Filter = "Таблица CSV для Excel (*.csv)|*.csv", FileName = $"mail-delivery-{DateTime.Now:yyyyMMdd-HHmm}", DefaultExt = ".csv", AddExtension = true };
        if (dlg.ShowDialog(this) != true) return;
        try { File.WriteAllText(dlg.FileName, MailTracking.Csv(_report), new UTF8Encoding(true)); NotesText.Text = "Сохранено: " + dlg.FileName; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppDialog.Info(this, "Файл не сохранён: " + ex.Message, "Mail"); }
    }
}