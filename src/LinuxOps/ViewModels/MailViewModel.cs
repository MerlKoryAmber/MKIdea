using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Services;
using LinuxOps.Services.Mail;
using LinuxOps.Views;
using Microsoft.Win32;

namespace LinuxOps.ViewModels;

public sealed record MailScope(string Kind, string Title, string Hint);
public sealed record MailWordsMode(MailWords Mode, string Title);
public sealed record MailPeriod(string Title, int? Days);

/// <summary>Строка списка: письмо и отметка для действий.</summary>
public partial class MailRow(MailHit hit, Action changed) : ObservableObject
{
    public MailHit Hit => hit;
    [ObservableProperty] private bool isChecked;
    public string State { get => hit.State; set { hit.State = value; OnPropertyChanged(); } }
    public bool Deleted => hit.State.StartsWith(DeletedPrefix, StringComparison.Ordinal);
    /// <summary>Вложения письма изменились — перечитать ячейки.</summary>
    public void Refresh() => OnPropertyChanged(nameof(Hit));
    /// <summary>Прочитанный текст письма; ReadError — почему не прочитан.</summary>
    public MailContent? Content { get; set; }
    public string ReadError { get; set; } = "";
    public const string DeletedPrefix = "удалено";
    partial void OnIsCheckedChanged(bool value)
    {
        if (value && Deleted) IsChecked = false; // удалённое действиям больше не подлежит
        else changed();
    }
}

/// <summary>
/// Вкладка «Mail»: поиск писем в ящиках Exchange 2019 / SE, отчёт, выгрузка, журнал доставки и удаление отмеченного.
/// Каждое действие пишется в History: учётка видит чужую переписку.
/// </summary>
public partial class MailViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;
    private MailReport? _report;
    private MailServer _server = MailServer.Empty; // где нашли, там и действуем, даже если подключение сменили
    private bool _applying, _periodSets;
    private MailQuery _shown = new(); // условия показанного поиска: поля слева могли уже поправить
    private CancellationTokenSource? _reading;
    private string _queryName = "";

    public Func<Window?>? Owner { get; set; }
    private Window OwnerWin() => Owner?.Invoke() ?? Application.Current.MainWindow!;

    public IReadOnlyList<MailScope> Scopes { get; } =
    [
        new(MailDirectory.List, "Указанные ящики", "Адреса: по одному в строке или через «;»"),
        new(MailDirectory.All, "Все ящики", ""),
        new(MailDirectory.Group, "Группа AD", "Имя группы, с вложенными группами"),
        new(MailDirectory.Ou, "Подразделение (OU)", "Имя или полный DN, со вложенными"),
        new(MailDirectory.Database, "База Exchange", "Имя базы почтовых ящиков")
    ];

    public IReadOnlyList<MailPeriod> Periods { get; } =
        [new("Сегодня", 0), new("7 дней", 7), new("30 дней", 30), new("90 дней", 90), new("Год", 365), new("За всё время", null)];

    public IReadOnlyList<MailWordsMode> WordModes { get; } =
        [new(MailWords.Phrase, "Фраза: слова подряд"), new(MailWords.All, "Все слова, в любом порядке"), new(MailWords.Any, "Любое из слов")];

    public ObservableCollection<MailRow> Hits { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeHint), nameof(NeedsScopeValue))]
    private MailScope scope;
    [ObservableProperty] private string scopeValue = "";
    [ObservableProperty] private MailPeriod? period;
    [ObservableProperty] private string dateFrom = "";
    [ObservableProperty] private string dateTo = "";
    [ObservableProperty] private string anywhere = "";
    [ObservableProperty] private MailWordsMode words;
    [ObservableProperty] private string sender = "";
    [ObservableProperty] private string recipient = "";
    [ObservableProperty] private string subject = "";
    [ObservableProperty] private string text = "";
    [ObservableProperty] private string attachment = "";
    [ObservableProperty] private bool hasAttachments;
    [ObservableProperty] private string minSize = "";
    [ObservableProperty] private string messageId = "";
    [ObservableProperty] private string folder = "";
    [ObservableProperty] private bool archive = true; // без архива старое письмо легко счесть несуществующим
    [ObservableProperty] private bool recoverable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyText), nameof(NotBusy))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(StopCommand), nameof(ReportCommand), nameof(ConnectCommand),
        nameof(TrackCommand), nameof(ExportBoxesCommand), nameof(ExportPstCommand), nameof(ExportEmlCommand), nameof(DeleteCommand), nameof(DeleteAttachmentsCommand))]
    private bool busy;
    [ObservableProperty] private string status = "";
    [ObservableProperty] private string summary = "";
    /// <summary>Чем поиск занят сейчас: счёт и по строке на ящик.</summary>
    [ObservableProperty] private string progress = "";
    [ObservableProperty] private string problems = "";
    [ObservableProperty] private string connection = "";
    /// <summary>Выбранное письмо: сведения и текст, искомые слова отмечены.</summary>
    [ObservableProperty] private IReadOnlyList<MailSpan> details = [];

    [ObservableProperty] private MailRow? selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckedText))]
    [NotifyCanExecuteChangedFor(nameof(ExportEmlCommand), nameof(DeleteCommand), nameof(DeleteAttachmentsCommand))]
    private int checkedCount;
    [ObservableProperty] private bool allChecked;
    [ObservableProperty] private bool hasStates;
    [ObservableProperty] private bool hasFound;

    public ObservableCollection<MailSavedQuery> Queries { get; } = new();
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteQueryCommand))]
    private MailSavedQuery? savedQuery;

    public MailViewModel()
    {
        scope = Scopes[0];
        words = WordModes[0];
        Period = Periods[2];
        ShowConnection();
        ShowDetails();
        LoadQueries();
    }

    public string CheckedText => CheckedCount > 0 ? $"Отмечено: {CheckedCount}" : "";
    public string ScopeHint => Scope.Hint;
    public bool NeedsScopeValue => Scope.Kind != MailDirectory.All;
    public string EmptyText => Busy || Hits.Count > 0 ? "" : _report is null ? "Задайте условия слева и нажмите «Найти»." : "Писем по этим условиям не найдено.";

    partial void OnPeriodChanged(MailPeriod? value)
    {
        if (value is null) return;
        _periodSets = true;
        DateTo = "";
        DateFrom = value.Days is { } d ? DateTime.Today.AddDays(-d).ToString("dd.MM.yyyy") : "";
        _periodSets = false;
    }

    // даты вписали руками — «30 дней» рядом с ними вводило бы в заблуждение
    partial void OnDateFromChanged(string value) => OwnDates();
    partial void OnDateToChanged(string value) => OwnDates();
    private void OwnDates() { if (!_applying && !_periodSets) Period = null; }

    partial void OnSelectedChanged(MailRow? value)
    {
        ShowDetails();
        _ = ReadText();
    }

    partial void OnAllCheckedChanged(bool value)
    {
        if (_applying) return;
        _applying = true;
        foreach (var r in Hits) r.IsChecked = value && !r.Deleted;
        _applying = false;
        CountChecked();
    }

    private void CountChecked()
    {
        if (_applying) return;
        CheckedCount = Hits.Count(r => r.IsChecked);
        _applying = true;
        AllChecked = CheckedCount > 0 && CheckedCount == Hits.Count(r => !r.Deleted);
        _applying = false;
    }

    private void Show(IEnumerable<MailHit> hits) { foreach (var h in hits) Hits.Add(new MailRow(h, CountChecked)); }

    // ---------- сохранённые запросы ----------

    private void LoadQueries()
    {
        Queries.Clear();
        foreach (var q in MailSavedQuery.Presets.Concat(DefaultsStore.MailQueries.OrderBy(q => q.Name, StringComparer.CurrentCultureIgnoreCase))) Queries.Add(q);
    }

    partial void OnSavedQueryChanged(MailSavedQuery? value)
    {
        if (value is null) return;
        _applying = true;
        if (Scopes.FirstOrDefault(s => s.Kind == value.Scope) is { } sc) { Scope = sc; ScopeValue = value.ScopeValue; }
        Period = Periods.FirstOrDefault(p => p.Days == value.Days && value.DateFrom.Length + value.DateTo.Length == 0);
        if (Period is null)
        {
            DateFrom = value.Days is { } d ? DateTime.Today.AddDays(-d).ToString("dd.MM.yyyy") : value.DateFrom;
            DateTo = value.DateTo;
        }
        var q = value.Query;
        (Anywhere, Sender, Recipient, Subject, Text, Attachment, MessageId, Folder) = (q.Anywhere, q.Sender, q.Recipient, q.Subject, q.Text, q.Attachment, q.MessageId, q.Folder);
        Words = WordModes.First(w => w.Mode == q.Words);
        (HasAttachments, Archive, Recoverable) = (q.HasAttachments, q.Archive, q.Recoverable);
        MinSize = q.MinSizeKb > 0 ? q.MinSizeKb.ToString() : "";
        _queryName = value.BuiltIn ? "" : value.Name;
        _applying = false;
    }

    private static readonly HashSet<string> QueryFields = [nameof(Scope), nameof(ScopeValue), nameof(DateFrom), nameof(DateTo), nameof(Anywhere), nameof(Words), nameof(Sender), nameof(Recipient),
        nameof(Subject), nameof(Text), nameof(Attachment), nameof(HasAttachments), nameof(MinSize), nameof(MessageId), nameof(Folder), nameof(Archive), nameof(Recoverable)];

    /// <summary>Условия поправили — это уже не выбранный запрос: его имя не показываем, а повторный выбор вернёт исходные поля.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_applying && e.PropertyName is { } n && QueryFields.Contains(n)) SavedQuery = null;
    }

    [RelayCommand]
    private void SaveQuery()
    {
        var owner = OwnerWin();
        MailQuery q;
        try { q = Query(); }
        catch (InvalidOperationException ex) { AppDialog.Info(owner, ex.Message, "Mail"); return; }
        if (AppDialog.AskText(owner, "Имя запроса. Сохраняются все условия и «Где искать».", _queryName, "Mail") is not { } name) return;
        var list = DefaultsStore.MailQueries;
        if (MailSavedQuery.Presets.Any(x => x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) { AppDialog.Info(owner, "Так называется готовый запрос — выберите другое имя.", "Mail"); return; }
        var same = list.FirstOrDefault(x => x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (same is not null && !AppDialog.Confirm(owner, $"Запрос «{same.Name}» уже есть. Заменить?", "Mail")) return;
        if (same is not null) list.Remove(same);
        // период из списка хранится днями, иначе «за 7 дней» завтра станет «за 8»
        var relative = Period is { } p && DateTo.Length == 0 && DateFrom == (p.Days is { } d ? DateTime.Today.AddDays(-d).ToString("dd.MM.yyyy") : "");
        list.Add(new MailSavedQuery
        {
            Name = name, Scope = Scope.Kind, ScopeValue = ScopeValue, Days = relative ? Period!.Days : null,
            DateFrom = relative ? "" : DateFrom, DateTo = relative ? "" : DateTo, Query = q with { From = null, To = null }
        });
        DefaultsStore.MailQueries = list;
        LoadQueries();
        SavedQuery = Queries.First(x => !x.BuiltIn && x.Name == name);
    }

    private bool CanDeleteQuery => SavedQuery is { BuiltIn: false };

    [RelayCommand(CanExecute = nameof(CanDeleteQuery))]
    private void DeleteQuery()
    {
        if (SavedQuery is not { BuiltIn: false } q || !AppDialog.Confirm(OwnerWin(), $"Удалить сохранённый запрос «{q.Name}»? Письма не затрагиваются.", "Mail")) return;
        DefaultsStore.MailQueries = DefaultsStore.MailQueries.Where(x => x.Name != q.Name).ToList();
        SavedQuery = null;
        _queryName = "";
        LoadQueries();
    }

    private void ShowConnection()
    {
        var s = DefaultsStore.Mail;
        Connection = s.Ready ? $"{new Uri(s.Url).Host}, учётка {s.Account}" : "Подключение не настроено";
    }

    private const int MaxShown = 200_000; // длиннее — окно заметно тормозит

    private void ShowDetails()
    {
        if (Selected is not { } row) { Details = [new("Выберите письмо в списке.", false)]; return; }
        var (h, c, q) = (row.Hit, row.Content, _shown);
        var all = new List<MailSpan>();
        var any = q.List(q.Anywhere);
        void Line(string name, string value, IEnumerable<string> words)
        {
            if (value.Length == 0) return;
            all.Add(new((all.Count > 0 ? "\n" : "") + name + ": ", false));
            all.AddRange(MailMatch.Mark(value, words.Concat(any)));
        }
        void Plain(string name, string value) { if (value.Length > 0) all.Add(new((all.Count > 0 ? "\n" : "") + name + ": " + value, false)); }
        Plain("Сделано", h.State);
        Plain("Найдено", h.Found);
        Line("Тема", h.SubjectText, MailQuery.Split(q.Subject));
        Line("От", h.SenderText, MailQuery.Split(q.Sender));
        Line("Кому", c?.To ?? h.To, MailQuery.Split(q.Recipient));
        Line("Копия", c?.Cc ?? "", MailQuery.Split(q.Recipient));
        Line("Вложения", c is not null ? string.Join("; ", c.Attachments) : h.Attachments, MailQuery.Split(q.Attachment));
        Plain("Получено", $"{h.ReceivedText}, {h.SizeText}, ящик {h.Mailbox}, {h.Place}");
        all.Add(new("\n\n", false));
        if (c is null) all.Add(new(row.ReadError.Length > 0 ? "Текст не прочитан: " + row.ReadError : row.Deleted ? "Письмо удалено." : "Читаю текст…", false));
        else if (c.Body.Length == 0) all.Add(new("Текста в письме нет.", false));
        else
        {
            all.AddRange(MailMatch.Mark(c.Body.Length > MaxShown ? c.Body[..MaxShown] : c.Body, any.Concat(q.List(q.Text)), fromStart: true));
            if (c.Body.Length > MaxShown) all.Add(new($"\n\n… показано начало: {MaxShown:N0} знаков из {c.Body.Length:N0}. Целиком — «В .eml…».", false));
        }
        if (h.MessageId.Length > 0) all.Add(new("\n\nMessage-ID: " + h.MessageId, false));
        Details = all;
    }

    /// <summary>Текст выбранного письма — сразу, без кнопки. Пауза — чтобы при листании стрелками не читать и не писать в History каждое письмо.</summary>
    private async Task ReadText()
    {
        _reading?.Cancel();
        if (Selected is not { Content: null, Deleted: false } row) return;
        using var cts = new CancellationTokenSource();
        _reading = cts;
        var (server, h) = (_server, row.Hit);
        row.ReadError = "";
        try
        {
            await Task.Delay(250, cts.Token);
            var c = await Task.Run(() => MailSearch.Open(server, h, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            row.Content = c with { Body = System.Text.RegularExpressions.Regex.Replace(c.Body.Replace("\r\n", "\n"), @"\n([ \t\u00A0]*\n){2,}", "\n\n") };
            Log("Mail: просмотр письма", "OK", $"{h.Mailbox}: {h.SubjectText}", $"От: {h.SenderText}\nПолучено: {h.ReceivedText}\nMessage-ID: {h.MessageId}");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
        catch (Exception ex) { row.ReadError = MailSearch.Why(ex); }
        finally { if (ReferenceEquals(_reading, cts)) _reading = null; }
        if (ReferenceEquals(Selected, row)) ShowDetails();
    }

    public bool NotBusy => !Busy;
    private bool CanReport => !Busy && _report is not null;
    private bool CanAct => !Busy && CheckedCount > 0;
    private bool CanPst => !Busy && Hits.Any(r => !r.Deleted);

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void Connect()
    {
        if (MailDialogs.Connection(OwnerWin())) ShowConnection();
    }

    [RelayCommand(CanExecute = nameof(Busy))]
    private void Stop()
    {
        Status = "Останавливаю…";
        _cts?.Cancel();
    }

    internal static DateTime? ParseDate(string s, string name) => s.Trim().Length == 0 ? null
        : DateTime.TryParseExact(s.Trim(), ["dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
        : throw new InvalidOperationException($"Дата «{name}» не разобрана: {s}. Формат — дд.мм.гггг.");

    /// <summary>Поля окна → условия. Ошибка ввода — текстом, а не молчаливым пропуском условия.</summary>
    private MailQuery Query()
    {
        var size = 0;
        if (MinSize.Trim().Length > 0 && (!int.TryParse(MinSize.Trim(), out size) || size < 0)) throw new InvalidOperationException($"Размер — целое число в КБ, а не «{MinSize}».");
        var q = new MailQuery
        {
            From = ParseDate(DateFrom, "с"), To = ParseDate(DateTo, "по"), Anywhere = Anywhere, Words = Words.Mode, Sender = Sender, Recipient = Recipient, Subject = Subject, Text = Text,
            Attachment = Attachment, HasAttachments = HasAttachments, MinSizeKb = size, MessageId = MessageId, Folder = Folder, Archive = Archive, Recoverable = Recoverable
        };
        return q.Problem() is { } bad ? throw new InvalidOperationException(bad) : q;
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task Search()
    {
        var owner = OwnerWin();
        var server = DefaultsStore.Mail;
        if (!server.Ready)
        {
            if (!MailDialogs.Connection(owner)) return;
            ShowConnection();
            server = DefaultsStore.Mail;
            if (!server.Ready) return;
        }
        MailQuery q;
        try { q = Query(); }
        catch (InvalidOperationException ex) { AppDialog.Info(owner, ex.Message, "Mail"); return; }

        Busy = true;
        _report = null;
        Hits.Clear();
        HasStates = false;
        CountChecked();
        Selected = null;
        _server = server;
        _shown = q;
        HasFound = q.ShowsFound;
        Summary = Problems = "";
        Status = "Список ящиков…";
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var (kind, value) = (Scope.Kind, ScopeValue);
        var where = Scope.Title + (NeedsScopeValue ? ": " + string.Join("; ", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : "");
        try
        {
            var boxes = await MailDirectory.Find(server, kind, value, token);
            if (boxes.Count == 0) throw new InvalidOperationException("Ящиков не найдено: " + where);
            Status = $"Ящиков: {boxes.Count}, ищу…";
            var ui = Application.Current.Dispatcher;
            var report = await Task.Run(() => MailSearch.Run(server, where, boxes, q,
                m => ui.BeginInvoke(() => { if (Busy && !token.IsCancellationRequested) (Status, Progress) = ("ищу…", m); }),
                part => ui.BeginInvoke(() => { if (Busy) Show(part); }), token));
            _report = report;
            // письмо, которое открыли, пока шёл поиск, остаётся открытым и второй раз не читается
            var (open, read) = (Selected?.Hit.Id, Hits.Where(r => r.Content is not null).ToList());
            Hits.Clear();
            Show(report.Hits);
            foreach (var r in read) if (Hits.FirstOrDefault(x => x.Hit.Id == r.Hit.Id) is { } same) same.Content = r.Content;
            Selected = Hits.FirstOrDefault(r => r.Hit.Id == open) ?? Hits.FirstOrDefault();
            Summary = report.Summary;
            Problems = report.ProblemsText;
            Log("Mail: поиск", report.Boxes.All(b => b.Complete) && !report.Truncated ? "OK" : "WARN", report.Summary, $"Где: {where}\nУсловия: {q.Describe()}\nУчётка: {server.Account}\n{report.ProblemsText}");
        }
        catch (OperationCanceledException) { Summary = "Поиск остановлен до начала."; }
        catch (Exception ex)
        {
            var why = ex is InvalidOperationException ? ex.Message : ex is System.DirectoryServices.Protocols.LdapException ? "Active Directory: " + MailDirectory.Why(ex) : MailSearch.Why(ex);
            Log("Mail: поиск", "FAIL", why, $"Где: {where}\nУсловия: {q.Describe()}\nУчётка: {server.Account}");
            AppDialog.Info(owner, why, "Mail");
        }
        finally
        {
            Busy = false;
            Status = Progress = "";
            _cts.Dispose();
            _cts = null;
            OnPropertyChanged(nameof(EmptyText));
        }
    }

    [RelayCommand(CanExecute = nameof(CanReport))]
    private void Report()
    {
        if (_report is not { } r) return;
        var dlg = new SaveFileDialog { Filter = "Отчёт HTML (*.html)|*.html|Таблица CSV для Excel (*.csv)|*.csv", FileName = $"mail-{r.StartedAt:yyyyMMdd-HHmm}", DefaultExt = ".html", AddExtension = true };
        if (dlg.ShowDialog(OwnerWin()) != true) return;
        try
        {
            MailReportWriter.Save(r, dlg.FileName);
            Log("Mail: отчёт", "OK", r.Summary, dlg.FileName);
            Status = "Отчёт сохранён: " + dlg.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppDialog.Info(OwnerWin(), "Отчёт не сохранён: " + ex.Message, "Mail"); }
    }

    // ---------- журнал доставки, выгрузка, удаление ----------

    /// <summary>Сервер для окон, которым поиск не нужен: где искали или сохранённое подключение.</summary>
    private MailServer? Server()
    {
        if (_server.Ready) return _server;
        if (!DefaultsStore.Mail.Ready && !MailDialogs.Connection(OwnerWin())) return null;
        ShowConnection();
        return DefaultsStore.Mail is { Ready: true } s ? s : null;
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void Track()
    {
        if (Server() is not { } s) return;
        var h = Selected?.Hit;
        var byId = h is { MessageId.Length: > 0 };
        // письмо могло прийти позже отправки или пролежать в очереди — берём сутки в обе стороны
        var q = byId ? new MailTrackQuery { MessageId = h!.MessageId, From = h.Received.Date.AddDays(-1), To = h.Received.Date.AddDays(1) }
            : new MailTrackQuery { From = DateTime.Today.AddDays(-7), To = DateTime.Today };
        new MailTrackWindow(s, q, byId) { Owner = OwnerWin() }.ShowDialog();
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void ExportBoxes()
    {
        if (Server() is not { } s) return;
        var boxes = Hits.Where(r => r.IsChecked).Select(r => r.Hit.Mailbox);
        if (!boxes.Any() && Selected is { } one) boxes = [one.Hit.Mailbox];
        new MailPstWindow(s, boxes.Distinct(StringComparer.OrdinalIgnoreCase)) { Owner = OwnerWin() }.ShowDialog();
    }

    private static string NewFolder(string parent) => Path.Combine(parent, $"mail-{DateTime.Now:yyyyMMdd-HHmmss}");
    private static string Lines(IEnumerable<MailActionResult> list) => string.Join("\n", list.Take(300).Select(r =>
        $"{(r.Error.Length == 0 ? "OK" : "ОШИБКА: " + r.Error)} | {r.Hit.Mailbox} | {r.Hit.Place} | {r.Hit.ReceivedText} | {r.Hit.SenderText} | {r.Hit.SubjectText} | {r.Hit.MessageId}"));
    private static string Errors(IReadOnlyCollection<MailActionResult> bad) => bad.Count == 0 ? "" : "\n\nНе выполнено: " + bad.Count + "\n"
        + string.Join("\n", bad.GroupBy(b => b.Error).OrderByDescending(g => g.Count()).Take(5).Select(g => $"• {g.Key} — {g.Count()}"));

    /// <summary>Общая обвязка: занятость, «Стоп», ход в строке состояния.</summary>
    private async Task Act(string status, Func<Action<string>, CancellationToken, Task> action)
    {
        Busy = true;
        Status = status;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var ui = Application.Current.Dispatcher;
        try { await action(m => ui.BeginInvoke(() => { if (Busy) Status = token.IsCancellationRequested ? "Останавливаю…" : m; }), token); }
        catch (Exception ex) { AppDialog.Info(OwnerWin(), "Не выполнено: " + MailSearch.Why(ex), "Mail"); }
        finally
        {
            HasStates = Hits.Any(r => r.State.Length > 0);
            Busy = false;
            Status = "";
            _cts.Dispose();
            _cts = null;
            ShowDetails();
            _ = ReadText();
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ExportEml()
    {
        var rows = Hits.Where(r => r.IsChecked && !r.Deleted).ToList();
        var dlg = new OpenFolderDialog { Title = $"Папка для писем: {rows.Count}" };
        if (rows.Count == 0 || dlg.ShowDialog(OwnerWin()) != true) return;
        var folder = NewFolder(dlg.FolderName);
        await Act("Выгружаю…", async (progress, token) =>
        {
            var list = await Export(rows, folder, progress, token);
            var bad = list.Where(r => r.Error.Length > 0).ToList();
            if (AppDialog.Confirm(OwnerWin(), $"Выгружено писем: {list.Count - bad.Count} из {list.Count}\n{folder}{Errors(bad)}\n\nОткрыть папку?", "Mail"))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        });
    }

    /// <summary>Отмеченные письма, а без отметок — все найденные, в один файл PST на этом компьютере.</summary>
    [RelayCommand(CanExecute = nameof(CanPst))]
    private async Task ExportPst()
    {
        var marked = Hits.Where(r => r.IsChecked && !r.Deleted).ToList();
        var rows = marked.Count > 0 ? marked : Hits.Where(r => !r.Deleted).ToList();
        var size = rows.Sum(r => r.Hit.Size) / 1048576.0;
        var dlg = new SaveFileDialog { Title = $"В PST: {(marked.Count > 0 ? "отмеченные письма" : "все найденные письма")}, {rows.Count} (около {size:0.#} МБ)", Filter = "Файл данных Outlook (*.pst)|*.pst",
            FileName = $"mail-{DateTime.Now:yyyyMMdd-HHmm}.pst", DefaultExt = ".pst", AddExtension = true };
        if (dlg.ShowDialog(OwnerWin()) != true) return;
        await Act("Пишу PST…", async (progress, token) =>
        {
            var hits = rows.Select(r => r.Hit).ToList();
            List<MailActionResult> list;
            try
            {
                list = await Task.Run(async () =>
                {
                    using var ews = new EwsClient(_server);
                    return await MailPstFile.Save(hits, dlg.FileName, (h, ct) => MailActions.Mime(ews, h, ct), progress, token);
                });
            }
            catch (Exception ex)
            {
                Log("Mail: письма в PST", "FAIL", $"Файл не записан: {ex.Message}", $"Файл: {dlg.FileName}\nУчётка: {_server.Account}", "export");
                throw;
            }
            for (var i = 0; i < rows.Count; i++) if (list[i].Error.Length == 0) rows[i].State = "в PST";
            var bad = list.Where(r => r.Error.Length > 0).ToList();
            var ok = list.Count - bad.Count;
            Log("Mail: письма в PST", bad.Count == 0 ? "OK" : "WARN", $"Записано писем: {ok} из {list.Count}", $"Файл: {dlg.FileName}\nУчётка: {_server.Account}\n{Lines(list)}", "export");
            if (ok == 0) { AppDialog.Info(OwnerWin(), $"Файл не создан: ни одно письмо не записано.{Errors(bad)}", "Mail"); return; }
            if (AppDialog.Confirm(OwnerWin(), $"Записано писем: {ok} из {list.Count}\n{dlg.FileName}{Errors(bad)}\n\nВ Outlook: «Файл» → «Открыть и экспортировать» → «Открыть файл данных Outlook».\n\nПоказать файл в папке?", "Mail"))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{dlg.FileName}\"");
        });
    }

    private async Task<List<MailActionResult>> Export(List<MailRow> rows, string folder, Action<string> progress, CancellationToken token)
    {
        var list = await Task.Run(() => MailActions.ExportEml(_server, rows.Select(r => r.Hit).ToList(), folder, progress, token));
        for (var i = 0; i < rows.Count; i++) if (list[i].Error.Length == 0) rows[i].State = "выгружено";
        var ok = list.Count(r => r.Error.Length == 0);
        Log("Mail: выгрузка .eml", ok == list.Count ? "OK" : "WARN", $"Выгружено писем: {ok} из {list.Count}", $"Папка: {folder}\nУчётка: {_server.Account}\n{Lines(list)}", "export");
        return list;
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task Delete()
    {
        var rows = Hits.Where(r => r.IsChecked && !r.Deleted).ToList();
        if (rows.Count == 0 || MailDialogs.Delete(OwnerWin(), rows.Select(r => r.Hit).ToList()) is not { } plan) return;
        await Act("Удаляю…", async (progress, token) =>
        {
            var skipped = new List<MailActionResult>();
            var folder = "";
            if (plan.ExportTo.Length > 0)
            {
                folder = NewFolder(plan.ExportTo);
                // что не выгрузилось — не удаляем
                skipped = (await Export(rows, folder, m => progress("Сначала копия: " + m), token)).Where(r => r.Error.Length > 0).Select(r => r with { Error = "копия не выгружена, письмо не тронуто: " + r.Error }).ToList();
            }
            var go = rows.Where(r => !skipped.Any(s => ReferenceEquals(s.Hit, r.Hit))).Select(r => r.Hit).ToList();
            var list = (await Task.Run(() => MailActions.Delete(_server, go, plan.Hard, m => progress("Удаляю: " + m), token))).Concat(skipped).ToList();
            var byHit = new Dictionary<MailHit, MailRow>(ReferenceEqualityComparer.Instance);
            foreach (var r in rows) byHit[r.Hit] = r;
            foreach (var r in list)
            {
                var row = byHit[r.Hit];
                row.State = r.Error.Length > 0 ? "не удалено: " + r.Error : MailRow.DeletedPrefix + (plan.Hard ? " безвозвратно" : ", можно восстановить") + (folder.Length > 0 ? ", есть копия" : "");
                if (r.Error.Length == 0) row.IsChecked = false;
            }
            var bad = list.Where(r => r.Error.Length > 0).ToList();
            Log(plan.Hard ? "Mail: удаление безвозвратно" : "Mail: удаление", bad.Count == 0 ? "OK" : "WARN", $"Удалено писем: {list.Count - bad.Count} из {list.Count}",
                $"Копия: {(folder.Length > 0 ? folder : "нет")}\nУчётка: {_server.Account}\n{Lines(list)}", "delete");
            AppDialog.Info(OwnerWin(), $"Удалено писем: {list.Count - bad.Count} из {list.Count}" + (folder.Length > 0 ? $"\nКопия: {folder}" : "") + Errors(bad)
                + "\n\nЧто удалено — в столбце «Сделано», в отчёте и в History.", "Mail");
        });
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task DeleteAttachments()
    {
        var rows = Hits.Where(r => r.IsChecked && !r.Deleted && r.Hit.HasAttachments).ToList();
        if (rows.Count == 0) { AppDialog.Info(OwnerWin(), "У отмеченных писем нет вложений.", "Mail"); return; }
        (List<MailAttachment> Found, List<string> Errors)? got = null;
        await Act("Читаю вложения…", async (progress, token) =>
        {
            try { got = await Task.Run(() => MailAttachments.List(_server, rows.Select(r => r.Hit).ToList(), progress, token)); }
            catch (OperationCanceledException) { }
        });
        if (got is not { } list) return;
        if (list.Found.Count == 0) { AppDialog.Info(OwnerWin(), "Вложений нет." + (list.Errors.Count > 0 ? $" Не прочитано писем: {list.Errors.Count}\n{list.Errors[0]}" : ""), "Mail"); return; }
        var window = new MailAttachWindow(list.Found, list.Errors, Attachment) { Owner = OwnerWin() };
        if (window.ShowDialog() != true || window.Plan is not { } plan) return;
        await Act("Удаляю вложения…", async (progress, token) =>
        {
            var skipped = new List<MailAttachmentResult>();
            var folder = "";
            if (plan.ExportTo.Length > 0)
            {
                folder = NewFolder(plan.ExportTo);
                var mails = rows.Where(r => plan.Files.Any(f => ReferenceEquals(f.Hit, r.Hit))).ToList();
                var bad = (await Export(mails, folder, m => progress("Сначала копия: " + m), token)).Where(r => r.Error.Length > 0).ToList();
                skipped = plan.Files.SelectMany(f => bad.Where(b => ReferenceEquals(b.Hit, f.Hit)).Select(b => new MailAttachmentResult(f, "копия не выгружена, письмо не тронуто: " + b.Error))).ToList();
            }
            var go = plan.Files.Where(f => !skipped.Any(s => ReferenceEquals(s.Attachment, f))).ToList();
            var results = (await Task.Run(() => MailAttachments.Delete(_server, go, plan.Note, m => progress("Удаляю вложения: " + m), token))).Concat(skipped).ToList();
            foreach (var row in rows)
            {
                var mine = results.Where(r => ReferenceEquals(r.Attachment.Hit, row.Hit)).ToList();
                if (mine.Count == 0) continue;
                var gone = mine.Where(r => r.Error.Length == 0).Select(r => r.Attachment).ToList();
                var left = list.Found.Where(f => ReferenceEquals(f.Hit, row.Hit) && !gone.Contains(f)).ToList();
                row.Hit.Attachments = string.Join("; ", left.Select(f => f.Name));
                row.Hit.HasAttachments = left.Any(f => !f.Inline);
                row.State = (gone.Count > 0 ? "убраны вложения: " + string.Join("; ", gone.Select(f => f.Name)) + (folder.Length > 0 ? ", есть копия" : "") : "")
                    + (gone.Count > 0 && gone.Count < mine.Count ? "; " : "") + (gone.Count < mine.Count ? "вложения не убраны: " + mine.First(r => r.Error.Length > 0).Error : "");
                row.Content = null; // состав вложений и текст изменились
                row.Refresh();
            }
            var failed = results.Where(r => r.Error.Length > 0).ToList();
            var warned = results.Count(r => r.Warning.Length > 0);
            var ok = results.Count - failed.Count;
            Log("Mail: удаление вложений", failed.Count + warned == 0 ? "OK" : "WARN", $"Удалено вложений: {ok} из {results.Count}",
                $"Копия: {(folder.Length > 0 ? folder : "нет")}\nСтрока в письме: {(plan.Note ? "да" : "нет")}\nУчётка: {_server.Account}\n" + string.Join("\n", results.Take(300).Select(r =>
                    $"{(r.Error.Length == 0 ? "OK" : "ОШИБКА: " + r.Error)}{(r.Warning.Length > 0 ? " (" + r.Warning + ")" : "")} | {r.Attachment.Name} | {r.Attachment.SizeText} | {r.Attachment.Hit.Mailbox} | {r.Attachment.Hit.ReceivedText} | {r.Attachment.Hit.SubjectText} | {r.Attachment.Hit.MessageId}")), "delete");
            AppDialog.Info(OwnerWin(), $"Удалено вложений: {ok} из {results.Count}. Письма остались в ящиках." + (folder.Length > 0 ? $"\nКопия: {folder}" : "")
                + (warned > 0 ? $"\nСтрока в письмо не добавлена: {warned}" : "")
                + (failed.Count > 0 ? "\n\nНе удалено: " + failed.Count + "\n" + string.Join("\n", failed.GroupBy(f => f.Error).Take(5).Select(g => $"• {g.Key} — {g.Count()}")) : ""), "Mail");
        });
    }

    internal static void Log(string action, string status, string preview, string detail, string mode = "read")
    {
        try { HistoryStore.Append([new HistoryEntry { Mode = mode, Host = "Exchange", Action = action, Status = status, Preview = preview, Detail = detail }]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashLog.Write("История: " + action, ex); }
    }
}
