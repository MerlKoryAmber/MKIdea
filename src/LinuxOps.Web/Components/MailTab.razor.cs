using LinuxOps.Services.Mail;
using LinuxOps.Web.Services;
using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Files;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace LinuxOps.Web.Components;

/// <summary>Логика вкладки Mail: одно действие за раз, «Стоп» отменяет текущее; закрытие окна браузера — тоже.</summary>
public partial class MailTab : IDisposable
{
    /// <summary>Условия окна: те же поля, что у MailQuery, но изменяемые.</summary>
    private sealed class Form
    {
        public string Anywhere = "", Sender = "", Recipient = "", Subject = "", Text = "", Attachment = "", Folder = "", MessageId = "";
        public MailWords Words;
        public DateTime? From, To;
        public bool HasAttachments, Archive = true, Recoverable;
        public int MinSizeKb;

        public MailQuery Query() => new()
        {
            From = From, To = To, Anywhere = Anywhere, Words = Words, Sender = Sender, Recipient = Recipient, Subject = Subject, Text = Text, Attachment = Attachment,
            HasAttachments = HasAttachments, MinSizeKb = Math.Max(0, MinSizeKb), MessageId = MessageId, Folder = Folder, Archive = Archive, Recoverable = Recoverable
        };

        public static Form Of(MailQuery q) => new()
        {
            Anywhere = q.Anywhere, Words = q.Words, Sender = q.Sender, Recipient = q.Recipient, Subject = q.Subject, Text = q.Text, Attachment = q.Attachment,
            HasAttachments = q.HasAttachments, MinSizeKb = q.MinSizeKb, MessageId = q.MessageId, Folder = q.Folder, Archive = q.Archive, Recoverable = q.Recoverable
        };
    }

    private const int PageSize = 200, MaxBody = 200_000;
    private static readonly (string Kind, string Title, string Hint)[] Scopes =
    [
        (MailDirectory.List, "Указанные ящики", "Адреса: по одному в строке или через «;»"), (MailDirectory.All, "Все ящики", ""),
        (MailDirectory.Group, "Группа AD", "Имя группы, с вложенными группами"), (MailDirectory.Ou, "Подразделение (OU)", "Имя или полный DN, со вложенными"),
        (MailDirectory.Database, "База Exchange", "Имя базы почтовых ящиков")
    ];
    private static readonly (string Id, string Title, int? Days)[] Periods =
        [("0", "Сегодня", 0), ("7", "7 дней", 7), ("30", "30 дней", 30), ("90", "90 дней", 90), ("365", "Год", 365), ("all", "За всё время", null)];

    [Parameter, EditorRequired] public WebSession S { get; set; } = null!;
    [Inject] private MailFiles Files { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;

    private Form _q = new();
    private string _scope = MailDirectory.List, _scopeValue = "", _period = "30", _queryName = "";
    private List<MailSavedQuery> _queries = new();
    private string? _saveAs;
    private string _saveError = "";

    private CancellationTokenSource? _cts;
    private bool _disposed;
    private string _status = "", _error = "";
    private MailReport? _report;
    private readonly HashSet<MailHit> _marked = new(ReferenceEqualityComparer.Instance), _gone = new(ReferenceEqualityComparer.Instance);
    private MailHit? _sel;
    private int _page;

    private MailContent? _open;
    /// <summary>Условия показанного поиска: поля слева могли уже поменять.</summary>
    private MailQuery _shown = new();
    private readonly Dictionary<MailHit, (MailContent Content, List<MailAttachment> Files)> _texts = new(ReferenceEqualityComparer.Instance);
    private List<MailSpan> _body = [];
    private CancellationTokenSource? _reading;
    private string _readError = "";
    private ElementReference _detail;
    private bool _toMark;
    private List<MailAttachment> _files = new();
    private MailPreviewData? _view;
    private MailAttachment? _viewFile;
    private string _viewUrl = "";
    private List<MailHit>? _delMails;
    private (List<MailAttachment> Files, List<string> Errors, bool Deleting)? _pick;

    private bool Busy => _cts is not null;
    private List<MailHit> Hits => _report?.Hits ?? [];
    private bool Gone(MailHit h) => _gone.Contains(h);
    private bool AllMarked => _marked.Count > 0 && _marked.Count == Hits.Count - _gone.Count;
    private List<MailHit> Marked() => Hits.Where(_marked.Contains).ToList();
    private bool ShowsFound => _report is not null && _shown.ShowsFound;

    /// <summary>Строка с отмеченными словами: из своего поля и из «Искать везде».</summary>
    private List<MailSpan> Marks(string text, string field) => MailMatch.Mark(text, MailQuery.Split(field).Concat(_shown.List(_shown.Anywhere)));

    private static RenderFragment Spans(List<MailSpan> list) => b =>
    {
        foreach (var s in list)
            if (!s.Mark) b.AddContent(0, s.Text);
            else
            {
                b.OpenElement(1, "mark");
                b.AddAttribute(2, "class", "sess-mark");
                b.AddContent(3, s.Text);
                b.CloseElement();
            }
    };

    protected override void OnInitialized()
    {
        SetPeriod("30");
        LoadQueries();
    }

    /// <summary>Одно действие: ход — в строке состояния, ошибка — текстом на странице.</summary>
    private async Task Run(string status, Func<Action<string>, CancellationToken, Task> work)
    {
        if (Busy) return;
        var cts = _cts = new CancellationTokenSource();
        (_status, _error) = (status, "");
        try
        {
            await work(m => _ = InvokeAsync(() =>
            {
                if (_cts != cts || cts.IsCancellationRequested) return;
                _status = m;
                StateHasChanged();
            }), cts.Token);
        }
        catch (OperationCanceledException) { _error = _disposed ? "" : "Остановлено."; }
        catch (InvalidOperationException ex) { _error = ex.Message; }
        finally { _cts = null; cts.Dispose(); }
    }

    private void Stop()
    {
        _status = "Останавливаю…";
        _cts?.Cancel();
    }

    private Task OnKey(KeyboardEventArgs e) => e.Key == "Enter" && e.CtrlKey ? Search() : Task.CompletedTask;

    private Task Search() => Run("Начинаю…", async (progress, ct) =>
    {
        var (kind, value) = (_scope, _scopeValue);
        var where = Scopes.First(s => s.Kind == kind).Title + (kind == MailDirectory.All ? "" : ": " + string.Join("; ", value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        _report = null;
        _texts.Clear();
        _marked.Clear();
        _gone.Clear();
        _page = 0;
        Select(null);
        var q = _q.Query();
        _report = await S.SearchMail(kind, value, where, q, progress, ct);
        _shown = q;
        Select(Hits.FirstOrDefault());
    });

    private Task Everywhere()
    {
        if (_sel is not { MessageId.Length: > 0 } h) return Task.CompletedTask;
        _q = new Form { MessageId = h.MessageId, Archive = true, Recoverable = true };
        (_scope, _period, _queryName) = (MailDirectory.All, "all", "");
        return Search();
    }

    // ---------- условия и сохранённые запросы ----------

    private void SetPeriod(string id)
    {
        _period = id;
        if (Periods.All(p => p.Id != id)) return;
        _q.To = null;
        _q.From = Periods.First(p => p.Id == id).Days is { } d ? DateTime.Today.AddDays(-d) : null;
    }

    private void SetDate(ChangeEventArgs e, bool from)
    {
        DateTime? d = DateTime.TryParse(e.Value as string, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v.Date : null;
        if (from) _q.From = d; else _q.To = d;
        _period = "own";
    }

    private void LoadQueries() => _queries = MailSavedQuery.Presets.Concat(S.MailQueries.OrderBy(q => q.Name, StringComparer.CurrentCultureIgnoreCase)).ToList();
    private static bool IsPreset(string name) => MailSavedQuery.Presets.Any(p => p.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));

    private void Apply(string name)
    {
        _queryName = name;
        if (_queries.FirstOrDefault(q => q.Name == name) is not { } s) return;
        _q = Form.Of(s.Query);
        if (s.Scope.Length > 0) (_scope, _scopeValue) = (s.Scope, s.ScopeValue);
        if (s.DateFrom.Length + s.DateTo.Length == 0) SetPeriod(Periods.FirstOrDefault(p => p.Days == s.Days, Periods[2]).Id);
        else (_period, _q.From, _q.To) = ("own", Day(s.DateFrom), Day(s.DateTo));
        static DateTime? Day(string v) => DateTime.TryParseExact(v, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }

    private void SaveQuery()
    {
        var name = (_saveAs ?? "").Trim();
        if (name.Length == 0) { _saveError = "Введите имя."; return; }
        if (IsPreset(name)) { _saveError = "Так называется готовый запрос — выберите другое имя."; return; }
        try
        {
            var own = _period == "own";
            var list = S.MailQueries.Where(q => !q.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)).ToList();
            list.Add(new MailSavedQuery
            {
                Name = name, Scope = _scope, ScopeValue = _scopeValue, Days = own ? null : Periods.First(p => p.Id == _period).Days,
                DateFrom = own ? _q.From?.ToString("yyyy-MM-dd") ?? "" : "", DateTo = own ? _q.To?.ToString("yyyy-MM-dd") ?? "" : "", Query = _q.Query() with { From = null, To = null }
            });
            S.SaveMailQueries(list);
        }
        catch (InvalidOperationException ex) { _saveError = ex.Message; return; }
        LoadQueries();
        (_queryName, _saveAs, _saveError) = (name, null, "");
    }

    private async Task RemoveQuery()
    {
        var name = _queryName;
        if (!await S.Dialogs.Confirm($"Удалить сохранённый запрос «{name}»? Письма не затрагиваются.", "Mail")) return;
        S.SaveMailQueries(S.MailQueries.Where(q => q.Name != name).ToList());
        LoadQueries();
        _queryName = "";
    }

    // ---------- список ----------

    private void Select(MailHit? h)
    {
        if (ReferenceEquals(h, _sel) && h is not null) return;
        _sel = h;
        _ = ReadText();
    }

    private void Mark(MailHit h, bool on) { if (on) _marked.Add(h); else _marked.Remove(h); }

    private void MarkAll(bool on)
    {
        _marked.Clear();
        if (on) _marked.UnionWith(Hits.Where(h => !Gone(h)));
    }

    // ---------- чтение и вложения ----------

    /// <summary>Текст выбранного письма — сразу, без кнопки. Пауза — чтобы при быстром переходе по списку не читать и не писать в аудит каждое письмо.</summary>
    private async Task ReadText()
    {
        _reading?.Cancel();
        (_open, _files, _body, _readError) = (null, new(), [], "");
        if (_sel is not { } h || Gone(h) || !S.Can(Perm.MailRead)) return;
        if (!_texts.TryGetValue(h, out var text))
        {
            using var cts = new CancellationTokenSource();
            _reading = cts;
            try
            {
                await Task.Delay(250, cts.Token);
                text = await S.OpenMail(h, cts.Token);
                if (cts.IsCancellationRequested) return;
                _texts[h] = text;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
            {
                if (cts.IsCancellationRequested) return;
                _readError = ex.Message;
                StateHasChanged();
                return;
            }
            finally { if (ReferenceEquals(_reading, cts)) _reading = null; }
        }
        (_open, _files) = text;
        var body = _open.Body;
        _body = MailMatch.Mark(body.Length > MaxBody ? body[..MaxBody] : body, _shown.List(_shown.Anywhere).Concat(_shown.List(_shown.Text)), fromStart: true);
        if (body.Length > MaxBody) _body.Add(new("\n\n… показано начало письма", false));
        _toMark = true;
        StateHasChanged();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_toMark) return;
        _toMark = false;
        try { await JS.InvokeVoidAsync("lo.showMark", _detail); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { } // прокрутка — удобство, без неё всё видно
    }

    private Task Preview(MailAttachment a) => Run("Открываю вложение…", async (_, ct) =>
    {
        var (view, url) = await S.PreviewMailFile(a, Files, ct);
        if (view.Kind == "none") { _error = $"{a.Name}: {view.Note}"; return; }
        (_view, _viewFile, _viewUrl) = (view, a, url);
    });

    private void CloseView()
    {
        if (_viewUrl.Length > 0) Files.Drop(_viewUrl);
        (_view, _viewFile, _viewUrl) = (null, null, "");
    }

    private Task Download(MailAttachment a) => Run("Скачиваю вложение…", async (_, ct) => await JS.InvokeVoidAsync("lo.download", await S.DownloadMailFile(a, Files, ct)));

    private Task Report(bool html) => Run("Готовлю отчёт…", async (_, _) => { if (_report is { } r) await JS.InvokeVoidAsync("lo.download", S.MailReportFile(r, html, Files)); });

    private Task PickZip() => Pick(false);
    private Task PickDelete() => Pick(true);

    private Task Pick(bool deleting) => Run("Читаю вложения…", async (progress, ct) =>
    {
        var hits = Marked().Where(h => h.HasAttachments).ToList();
        if (hits.Count == 0) throw new InvalidOperationException("У отмеченных писем нет вложений.");
        var (found, errors) = await S.MailFilesOf(hits, progress, ct);
        if (found.Count == 0) throw new InvalidOperationException("Вложений нет." + (errors.Count > 0 ? $" Не прочитано писем: {errors.Count}. {errors[0]}" : ""));
        _pick = (found, errors, deleting);
    });

    private async Task Picked(MailAttachDialog.Choice? choice)
    {
        var pick = _pick;
        _pick = null;
        if (choice is null || pick is null) return;
        if (!pick.Value.Deleting)
        {
            await Run("Скачиваю вложения…", async (progress, ct) =>
            {
                var (url, errors) = await S.DownloadMailZip(choice.Files, Files, progress, ct);
                await JS.InvokeVoidAsync("lo.download", url);
                if (errors.Count > 0) _error = $"Не скачано вложений: {errors.Count}. {string.Join("\n", errors.Take(5))}";
            });
            return;
        }
        await Run("Удаляю вложения…", async (progress, ct) =>
        {
            var results = await S.DeleteMailFiles(choice.Files, choice.KeepCopy, choice.Note, progress, ct);
            foreach (var mail in results.GroupBy(r => r.Attachment.Hit, ReferenceEqualityComparer.Instance))
            {
                var h = (MailHit)mail.Key!;
                var gone = mail.Where(r => r.Error.Length == 0).Select(r => r.Attachment).ToList();
                var left = pick.Value.Files.Where(f => ReferenceEquals(f.Hit, h) && !gone.Contains(f)).ToList();
                h.Attachments = string.Join("; ", left.Select(f => f.Name));
                h.HasAttachments = left.Any(f => !f.Inline);
                h.State = string.Join("; ", new[] { gone.Count < mail.Count() ? "не убраны вложения: " + mail.First(r => r.Error.Length > 0).Error : "", gone.Count > 0 ? "убраны вложения: " + string.Join(", ", gone.Select(f => f.Name)) : "" }.Where(s => s.Length > 0));
                _texts.Remove(h);
                if (ReferenceEquals(h, _sel)) _ = ReadText();
            }
            var failed = results.Where(r => r.Error.Length > 0).ToList();
            var warned = results.Count(r => r.Warning.Length > 0);
            await S.Dialogs.Info($"Удалено вложений: {results.Count - failed.Count} из {results.Count}. Письма остались в ящиках." + (choice.KeepCopy && failed.Count < results.Count ? "\nИсходные письма — в «Восстановить удалённые элементы» этих ящиков." : "")
                + (warned > 0 ? $"\nСтрока в письмо не добавлена: {warned}" : "") + Why(failed.Select(f => f.Error)), "Mail");
        });
    }

    private static string Why(IEnumerable<string> errors) => errors.GroupBy(e => e).Take(5).Select(g => $"• {g.Key} — {g.Count()}").ToList() is { Count: > 0 } l ? "\n\nНе удалено:\n" + string.Join("\n", l) : "";

    private async Task DeleteMails(bool? hard)
    {
        var hits = _delMails;
        _delMails = null;
        if (hard is null || hits is null) return;
        await Run("Удаляю письма…", async (progress, ct) =>
        {
            var results = await S.DeleteMail(hits, hard.Value, progress, ct);
            foreach (var r in results)
                if (r.Error.Length > 0) r.Hit.State = "не удалено: " + r.Error;
                else
                {
                    r.Hit.State = hard.Value ? "удалено безвозвратно" : "удалено";
                    _gone.Add(r.Hit);
                    _marked.Remove(r.Hit);
                    _texts.Remove(r.Hit);
                    if (ReferenceEquals(r.Hit, _sel)) _ = ReadText();
                }
            var failed = results.Where(r => r.Error.Length > 0).ToList();
            await S.Dialogs.Info($"Удалено писем: {results.Count - failed.Count} из {results.Count}." + Why(failed.Select(f => f.Error)), "Mail");
        });
    }

    public void Dispose()
    {
        _disposed = true;
        CloseView();
        _reading?.Cancel();
        _cts?.Cancel();
    }
}