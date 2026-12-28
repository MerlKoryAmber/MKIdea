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
    public MailHit Hit
    {
        get => hit;
        // письмо убрали не из всех ящиков: строка остаётся за оставшимися копиями
        set { hit = value; OnPropertyChanged(); OnPropertyChanged(nameof(State)); }
    }
    /// <summary>Письмо и его копии в других ящиках.</summary>
    public IEnumerable<MailHit> All => hit.Copies.Prepend(hit);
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
    private int _hiddenChecked;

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
    /// <summary>Искать переписку ящиков из «Где искать» со вторым списком.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotPair))]
    private bool pairMode;
    [ObservableProperty] private string withList = "";
    [ObservableProperty] private bool withGroups;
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
        nameof(TrackCommand), nameof(ExportBoxesCommand), nameof(ExportPstCommand), nameof(ExportEmlCommand), nameof(DeleteCommand), nameof(DeleteAttachmentsCommand), nameof(SaveNamesCommand))]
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
    [ObservableProperty] private bool hasDirection;

    public ObservableCollection<MailSavedQuery> Queries { get; } = new();
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteQueryCommand))]
    private MailSavedQuery? savedQuery;

    public MailViewModel()
    {
        HitsView = new System.Windows.Data.ListCollectionView(Hits) { CustomSort = new ByColumn(SortKey, SortDesc) };
        scope = Scopes[0];
        words = WordModes[0];
        Period = Periods[2];
        ShowConnection();
        ShowDetails();
        LoadQueries();
    }

    public string CheckedText => CheckedCount + _hiddenChecked == 0 ? "" : $"Отмечено: {CheckedCount}" + (_hiddenChecked > 0 ? $" · ещё {_hiddenChecked} скрыто поиском, действия их не затронут" : "");
    public string ScopeHint => Scope.Hint;
    public bool NotPair => !PairMode;
    public bool NeedsScopeValue => Scope.Kind != MailDirectory.All;
    public string EmptyText => Busy || Hits.Count > 0 && !HitsView.IsEmpty ? "" : Hits.Count > 0 ? "Среди найденного такого нет — измените поиск по списку." : _report is null ? "Задайте условия слева и нажмите «Найти»." : "Писем по этим условиям не найдено.";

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
        foreach (var r in Shown.ToList()) r.IsChecked = value && !r.Deleted;
        _applying = false;
        CountChecked();
    }

    private void CountChecked()
    {
        if (_applying) return;
        var (marked, live) = (0, 0);
        foreach (var r in Shown)
        {
            if (r.IsChecked) marked++;
            if (!r.Deleted) live++;
        }
        _hiddenChecked = HitsView.Filter is null ? 0 : Hits.Count(r => r.IsChecked) - marked;
        CheckedCount = marked;
        OnPropertyChanged(nameof(CheckedText));
        _applying = true;
        AllChecked = CheckedCount > 0 && CheckedCount == live;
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
        (PairMode, WithGroups) = (q.With.Length > 0, q.WithGroups);
        if (PairMode) WithList = q.With.Replace("; ", "\r\n");
        (HasAttachments, Archive, Recoverable) = (q.HasAttachments, q.Archive, q.Recoverable);
        MinSize = q.MinSizeKb > 0 ? q.MinSizeKb.ToString() : "";
        _queryName = value.BuiltIn ? "" : value.Name;
        _applying = false;
    }

    private static readonly HashSet<string> QueryFields = [nameof(Scope), nameof(ScopeValue), nameof(PairMode), nameof(WithList), nameof(WithGroups), nameof(DateFrom), nameof(DateTo), nameof(Anywhere), nameof(Words), nameof(Sender), nameof(Recipient),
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
        Plain("Направление", h.Direction);
        Line("Тема", h.SubjectText, MailQuery.Split(q.Subject));
        Line("От", h.SenderText, MailQuery.Split(q.Sender));
        Line("Кому", c?.To ?? h.To, MailQuery.Split(q.Recipient));
        Line("Копия", c?.Cc ?? "", MailQuery.Split(q.Recipient));
        Line("Скрытая копия", c?.Bcc ?? "", MailQuery.Split(q.Recipient));
        Line("Вложения", c is not null ? string.Join("; ", c.Attachments) : h.Attachments, MailQuery.Split(q.Attachment));
        Plain("Получено", $"{h.ReceivedText}, {h.SizeText}, {(h.Copies.Count > 0 ? "ящики" : "ящик")} {h.MailboxText}, {h.Place}");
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
            row.Content = c;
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
    private bool CanPst => !Busy && Shown.Any(r => !r.Deleted);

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
        var with = "";
        if (PairMode)
        {
            if (WithList.Trim().Length == 0) throw new InvalidOperationException("Заполните второй список или снимите галку «Переписка с другим списком».");
            with = string.Join("; ", MailPair.Parse(WithList));
        }
        var q = new MailQuery
        {
            With = with, WithGroups = PairMode && WithGroups,
            From = ParseDate(DateFrom, "с"), To = ParseDate(DateTo, "по"), Anywhere = Anywhere, Words = Words.Mode, Sender = PairMode ? "" : Sender, Recipient = PairMode ? "" : Recipient, Subject = Subject, Text = Text,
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
        NamesCount = 0;
        Hits.Clear();
        ListFilter = "";
        HasStates = false;
        CountChecked();
        Selected = null;
        _server = server;
        _shown = q;
        HasFound = q.ShowsFound;
        HasDirection = q.With.Length > 0;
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
            var ui = Application.Current.Dispatcher;
            var pair = q.With.Length == 0 ? null : await MailPair.Resolve(server, boxes, MailPair.Parse(q.With), q.WithGroups,
                m => ui.BeginInvoke(() => { if (Busy && !token.IsCancellationRequested) Status = m; }), token);
            Status = $"Ящиков: {pair?.Boxes.Count ?? boxes.Count}, ищу…";
            var report = await Task.Run(() => MailSearch.Run(server, where, boxes, q,
                m => ui.BeginInvoke(() => { if (Busy && !token.IsCancellationRequested) (Status, Progress) = ("ищу…", m); }),
                part => ui.BeginInvoke(() => { if (Busy) { Show(part); CountShown(); } }), token, pair));
            _report = report;
            // письмо, которое открыли, пока шёл поиск, остаётся открытым и второй раз не читается
            var (open, read) = (Selected?.Hit.Id, Hits.Where(r => r.Content is not null).ToList());
            ShowAll(report.Hits);
            NamesCount = report.Names.Count;
            foreach (var r in read) if (Hits.FirstOrDefault(x => x.Hit.Id == r.Hit.Id) is { } same) same.Content = r.Content;
            Selected = Hits.FirstOrDefault(r => r.Hit.Id == open) ?? Shown.FirstOrDefault();
            Summary = report.Summary;
            Problems = report.ProblemsText + (HasNames ? "\nВесь список имён — кнопкой «Сохранить список имён» ниже." : "");
            Log("Mail: поиск", report.Boxes.All(b => b.Complete) ? "OK" : "WARN", report.Summary, $"Где: {where}\nУсловия: {q.Describe()}\nУчётка: {server.Account}\n{report.ProblemsText}");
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
}
