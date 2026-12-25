using System.DirectoryServices.Protocols;
using System.Text;
using LinuxOps.Services.Mail;
using LinuxOps.Web.Services.Auth;
using LinuxOps.Web.Services.Files;

namespace LinuxOps.Web.Services;

/// <summary>
/// Mail: письма Exchange 2019 / SE. Подключение общее (⚙ → «Почта», только админ), права — три: искать, читать, удалять.
/// Каждое действие проверяет право и пишется в аудит. Ошибка — InvalidOperationException с текстом для окна.
/// </summary>
public sealed partial class WebSession
{
    private const long MaxMailFile = 100L << 20;
    private static readonly SemaphoreSlim MailSearches = new(3), MailTransfers = new(2);
    /// <summary>Где нашли — там и действуем, даже если подключение в ⚙ сменили.</summary>
    private MailServer _mail = MailServer.Empty;

    public string MailConnection => _store.LoadMail() is { Ready: true } s ? $"{new Uri(s.Url).Host}, учётка {s.User}"
        : "Подключение не настроено: ⚙ → «Почта»" + (IsAdmin ? "" : " (это делает администратор)");
    public bool MailReady => _store.LoadMail().Ready;

    private void NeedMail(string perm, string what)
    {
        if (!Allowed(perm, "почта: " + what)) throw new InvalidOperationException("Нет права: " + Perm.All.First(p => p.Id == perm).Text);
    }

    private static string MailWhy(Exception ex) => ex is InvalidOperationException ? ex.Message
        : ex is DirectoryException ? "Active Directory: " + MailDirectory.Why(ex) : MailSearch.Why(ex);

    private static string MailLine(MailHit h) => $"{h.Mailbox} | {h.ReceivedText} | {h.SenderText} | {h.SubjectText} | {h.MessageId}";

    public async Task<MailReport> SearchMail(string kind, string value, string where, MailQuery q, Action<string> progress, CancellationToken ct)
    {
        NeedMail(Perm.MailSearch, "поиск");
        var server = _store.LoadMail();
        if (!server.Ready) throw new InvalidOperationException(MailConnection);
        if (q.Problem() is { } bad) throw new InvalidOperationException(bad);
        var what = $"Где: {where}. Условия: {q.Describe()}";
        if (!await MailSearches.WaitAsync(0, ct))
        {
            progress("Идут другие поиски — жду очереди…");
            await MailSearches.WaitAsync(ct);
        }
        try
        {
            progress("Список ящиков…");
            var auth = _store.LoadAuth();
            LdapConnection Ad() => LdapAuth.OpenLookup(auth, _store.Unprotect(auth.AdLookupPasswordEnc));
            var boxes = await MailDirectory.Find(Ad, auth.AdServers, kind, value, ct);
            if (boxes.Count == 0) throw new InvalidOperationException("Ящиков не найдено: " + where);
            var pair = q.With.Length == 0 ? null : await MailPair.Resolve(Ad, boxes, MailDirectory.Parse(q.With), q.WithGroups, progress, ct);
            progress($"Ящиков: {pair?.Boxes.Count ?? boxes.Count}, ищу…");
            var report = await Task.Run(() => MailSearch.Run(server, where, boxes, q, progress, null, ct, pair), CancellationToken.None);
            _mail = server;
            _audit.Write(Who, "почта: поиск", $"{what}. {report.Summary}");
            return report;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _audit.Write(Who, "почта: поиск остановлен", what); throw; }
        catch (Exception ex)
        {
            var why = MailWhy(ex);
            _audit.Write(Who, "почта: поиск не удался", $"{what}. {why}");
            throw new InvalidOperationException(why);
        }
        finally { MailSearches.Release(); }
    }

    /// <summary>Текст письма и список вложений. Письмо не помечается прочитанным.</summary>
    public async Task<(MailContent Content, List<MailAttachment> Files)> OpenMail(MailHit h, CancellationToken ct)
    {
        NeedMail(Perm.MailRead, "открыть письмо");
        _audit.Write(Who, "почта: открыто письмо", MailLine(h));
        return await Mail(async () =>
        {
            var content = MailSearch.Open(_mail, h, ct);
            var files = MailAttachments.List(_mail, [h], null, ct);
            await Task.WhenAll(content, files);
            if (files.Result.Errors.Count > 0) throw new InvalidOperationException(files.Result.Errors[0]);
            return (content.Result, files.Result.Found);
        });
    }

    /// <summary>Имена вложений — для выбора, что удалить или скачать.</summary>
    public Task<(List<MailAttachment> Found, List<string> Errors)> MailFilesOf(IReadOnlyList<MailHit> hits, Action<string> progress, CancellationToken ct)
    {
        NeedMail(Can(Perm.MailDelete) ? Perm.MailDelete : Perm.MailRead, "список вложений");
        return Mail(() => MailAttachments.List(_mail, hits, progress, ct));
    }

    private async Task<(string Name, byte[] Data)> MailContent(MailAttachment a, CancellationToken ct)
    {
        if (a.Size > MaxMailFile) throw new InvalidOperationException($"Вложение больше {MaxMailFile >> 20} МБ — через веб не отдаётся.");
        await MailTransfers.WaitAsync(ct);
        try { return await Mail(() => MailAttachments.Content(_mail, a, ct)); }
        finally { MailTransfers.Release(); }
    }

    /// <summary>Просмотр. Url — адрес картинки или PDF, для текста пусто.</summary>
    public async Task<(MailPreviewData View, string Url)> PreviewMailFile(MailAttachment a, MailFiles files, CancellationToken ct)
    {
        NeedMail(Perm.MailRead, "просмотр вложения");
        _audit.Write(Who, "почта: просмотр вложения", $"{a.Name}, {a.SizeText} | {MailLine(a.Hit)}");
        var (name, data) = await MailContent(a, ct);
        var view = await Task.Run(() => MailPreview.Build(name, data), ct);
        return (view, view.Kind is "image" or "pdf" ? files.Put(User.Login, data, view.ContentType, null) : "");
    }

    public async Task<string> DownloadMailFile(MailAttachment a, MailFiles files, CancellationToken ct)
    {
        NeedMail(Perm.MailRead, "скачать вложение");
        var (name, data) = await MailContent(a, ct);
        _audit.Write(Who, "почта: скачано вложение", $"{name}, {a.SizeText} | {MailLine(a.Hit)}");
        return files.Put(User.Login, data, "", name);
    }

    /// <summary>Выбранные вложения одним архивом.</summary>
    public async Task<(string Url, List<string> Errors)> DownloadMailZip(IReadOnlyList<MailAttachment> chosen, MailFiles files, Action<string> progress, CancellationToken ct)
    {
        NeedMail(Perm.MailRead, "скачать вложения");
        if (chosen.Sum(a => a.Size) > MaxMailFile) throw new InvalidOperationException($"Выбрано больше {MaxMailFile >> 20} МБ — отметьте меньше вложений.");
        await MailTransfers.WaitAsync(ct);
        try
        {
            var (zip, errors) = await Mail(() => MailAttachments.Zip(_mail, chosen, progress, ct));
            _audit.Write(Who, "почта: скачаны вложения", $"файлов: {chosen.Count - errors.Count} из {chosen.Count}\n" + string.Join("\n", chosen.Take(300).Select(a => $"{a.Name}, {a.SizeText} | {MailLine(a.Hit)}")));
            return (files.Put(User.Login, zip, "", $"вложения-{DateTime.Now:yyyyMMdd-HHmmss}.zip"), errors);
        }
        finally { MailTransfers.Release(); }
    }

    public string MailReportFile(MailReport r, bool html, MailFiles files)
    {
        NeedMail(Perm.MailSearch, "отчёт");
        _audit.Write(Who, "почта: отчёт", r.Summary);
        var data = html ? Encoding.UTF8.GetBytes(MailReportWriter.Html(r)) : [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(MailReportWriter.Csv(r))];
        return files.Put(User.Login, data, "", $"письма-{DateTime.Now:yyyyMMdd-HHmmss}.{(html ? "html" : "csv")}");
    }

    public async Task<List<MailActionResult>> DeleteMail(IReadOnlyList<MailHit> hits, bool hard, Action<string> progress, CancellationToken ct)
    {
        NeedMail(Perm.MailDelete, "удалить письма");
        // след остаётся до начала: удаление необратимо, а служба может остановиться посередине
        _audit.Write(Who, hard ? "почта: удаление безвозвратно" : "почта: удаление", $"писем: {hits.Count}\n" + string.Join("\n", hits.Take(300).Select(MailLine)));
        var results = await Mail(() => MailActions.Delete(_mail, hits, hard, progress, ct));
        var failed = results.Where(r => r.Error.Length > 0).ToList();
        _audit.Write(Who, "почта: удаление, итог", $"удалено {results.Count - failed.Count} из {results.Count}" + (failed.Count > 0 ? "\n" + string.Join("\n", failed.Take(50).Select(f => $"{f.Error}: {MailLine(f.Hit)}")) : ""));
        return results;
    }

    /// <summary>Убрать вложения. keepCopy — исходные письма сначала копируются в «Восстановимые» своих ящиков; не скопировалось — письмо не трогаем.</summary>
    public async Task<List<MailAttachmentResult>> DeleteMailFiles(IReadOnlyList<MailAttachment> chosen, bool keepCopy, bool note, Action<string> progress, CancellationToken ct)
    {
        NeedMail(Perm.MailDelete, "удалить вложения");
        _audit.Write(Who, "почта: удаление вложений", $"вложений: {chosen.Count}, копия в восстановимых: {(keepCopy ? "да" : "нет")}\n" + string.Join("\n", chosen.Take(300).Select(a => $"{a.Name}, {a.SizeText} | {MailLine(a.Hit)}")));
        var results = await Mail(async () =>
        {
            var bad = keepCopy ? await MailAttachments.KeepCopies(_mail, chosen.Where(a => a.Locked.Length == 0).Select(a => a.Hit).Distinct<MailHit>(ReferenceEqualityComparer.Instance).ToList(), progress, ct) : new();
            var done = await MailAttachments.Delete(_mail, chosen.Where(a => !bad.ContainsKey(a.Hit)).ToList(), note, progress, ct);
            return done.Concat(chosen.Where(a => bad.ContainsKey(a.Hit)).Select(a => new MailAttachmentResult(a, "копия не сохранена, письмо не тронуто: " + bad[a.Hit]))).ToList();
        });
        var failed = results.Where(r => r.Error.Length > 0).ToList();
        _audit.Write(Who, "почта: удаление вложений, итог", $"удалено {results.Count - failed.Count} из {results.Count}" + (failed.Count > 0 ? "\n" + string.Join("\n", failed.Take(50).Select(f => $"{f.Error}: {f.Attachment.Name} | {MailLine(f.Attachment.Hit)}")) : ""));
        return results;
    }

    private static async Task<T> Mail<T>(Func<Task<T>> work)
    {
        try { return await Task.Run(work); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new InvalidOperationException(MailWhy(ex)); }
    }

    public List<MailSavedQuery> MailQueries => _store.LoadMailQueries(User.Kind + "/" + User.Login);
    public void SaveMailQueries(List<MailSavedQuery> list) { NeedMail(Perm.MailSearch, "сохранить запрос"); _store.SaveMailQueries(User.Kind + "/" + User.Login, list); }

    // ---------- ⚙ → «Почта»: только админ — учётка открывает чужие ящики ----------

    /// <summary>Что задано — без пароля: в браузер он не уходит.</summary>
    public (string Url, string User, bool Password, bool IgnoreCert) MailState => _store.LoadMail() is var s ? (s.Url, s.User, s.Password.Length > 0, s.IgnoreCert) : default;

    public string SaveMail(string url, string user, string password, bool ignoreCert)
    {
        if (!MailAdmin("настройки: почта")) return "Только администратор.";
        if (MailFor(url, user, password, ignoreCert, out var next) is { } err) return err;
        _store.SaveMail(next);
        _audit.Write(Who, "настройки: почта", $"{next.Url}, учётка {next.User}" + (password.Length > 0 ? ", новый пароль" : "") + (ignoreCert ? ", сертификат не проверяется" : ""));
        return "Сохранено.";
    }

    public string ForgetMail()
    {
        if (!MailAdmin("настройки: почта")) return "Только администратор.";
        _store.SaveMail(MailServer.Empty);
        _audit.Write(Who, "настройки: почта", "подключение удалено");
        return "Подключение удалено.";
    }

    /// <summary>Проверить введённое. Ничего не сохраняет, писем не читает.</summary>
    public async Task<string> ProbeMail(string url, string user, string password, bool ignoreCert, string box, CancellationToken ct)
    {
        if (!MailAdmin("настройки: проверить почту")) return "Только администратор.";
        if (MailFor(url, user, password, ignoreCert, out var next) is { } err) return err;
        if (box.Trim().IndexOf('@') <= 0) return "Укажите ящик для проверки: вход и права проверяются на нём.";
        var auth = _store.LoadAuth();
        var ews = MailSearch.Probe(next, box.Trim(), ct);
        var ad = Task.Run(async () =>
        {
            try { return $"AD — OK, ящиков: {(await MailDirectory.Find(() => LdapAuth.OpenLookup(auth, _store.Unprotect(auth.AdLookupPasswordEnc)), auth.AdServers, MailDirectory.All, "", ct)).Count}"; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return "AD — " + MailDirectory.Why(ex); }
        }, ct);
        return string.Join("\n", await Task.WhenAll(ews, ad));
    }

    private bool MailAdmin(string what)
    {
        if (IsAdmin) return true;
        _audit.Write(Who, "отказ", what);
        return false;
    }

    /// <summary>Пустой пароль — прежний, но только для того же сервера и учётки: на чужой адрес он не уходит.</summary>
    private string? MailFor(string url, string user, string password, bool ignoreCert, out MailServer next)
    {
        var old = _store.LoadMail();
        next = MailServer.Empty;
        if (MailServer.Normalize(url, out var u) is { } bad) return bad;
        user = user.Trim();
        if (user.Length == 0) return "Укажите учётку поиска.";
        if (password.Length == 0)
        {
            if (old.Password.Length == 0) return "Введите пароль.";
            if (!string.Equals(u, old.Url, StringComparison.OrdinalIgnoreCase) || !string.Equals(user, old.User, StringComparison.OrdinalIgnoreCase)) return "Сервер или учётка изменены — введите пароль.";
            password = old.Password;
        }
        next = new MailServer(u, user, password, ignoreCert, "");
        return null;
    }
}