using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Services;
using LinuxOps.Services.Mail;
using LinuxOps.Views;
using Microsoft.Win32;

namespace LinuxOps.ViewModels;

/// <summary>Действия с найденными письмами: журнал доставки, выгрузка, удаление.</summary>
public partial class MailViewModel
{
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
        var boxes = Shown.Where(r => r.IsChecked).SelectMany(r => r.All).Select(h => h.Mailbox);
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
        var rows = Shown.Where(r => r.IsChecked && !r.Deleted).ToList();
        var dlg = new OpenFolderDialog { Title = $"Папка для писем: {rows.Count}" };
        if (rows.Count == 0 || dlg.ShowDialog(OwnerWin()) != true) return;
        var folder = NewFolder(dlg.FolderName);
        await Act("Выгружаю…", async (progress, token) =>
        {
            var list = await Export(rows.Select(r => r.Hit).ToList(), folder, progress, token);
            for (var i = 0; i < rows.Count; i++) if (list[i].Error.Length == 0) rows[i].State = "выгружено";
            var bad = list.Where(r => r.Error.Length > 0).ToList();
            if (AppDialog.Confirm(OwnerWin(), $"Выгружено писем: {list.Count - bad.Count} из {list.Count}\n{folder}{Errors(bad)}\n\nОткрыть папку?", "Mail"))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        });
    }

    /// <summary>Отмеченные письма, а без отметок — все найденные, в один файл PST на этом компьютере.</summary>
    [RelayCommand(CanExecute = nameof(CanPst))]
    private async Task ExportPst()
    {
        var marked = Shown.Where(r => r.IsChecked && !r.Deleted).ToList();
        var rows = marked.Count > 0 ? marked : Shown.Where(r => !r.Deleted).ToList();
        var size = rows.Sum(r => r.Hit.Size) / 1048576.0;
        var dlg = new SaveFileDialog { Title = $"В PST: {(marked.Count > 0 ? "отмеченные письма" : ListInfo.Length > 0 ? "показанные письма" : "все найденные письма")}, {rows.Count} (около {size:0.#} МБ)", Filter = "Файл данных Outlook (*.pst)|*.pst",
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
            var files = list.FirstOrDefault(r => r.Error.Length == 0)?.File ?? "";
            var split = files.Contains(", ") ? $"\n\nВ один файл PST всё не поместилось, файлов несколько: {files}. Открывать нужно каждый." : "";
            Log("Mail: письма в PST", bad.Count == 0 ? "OK" : "WARN", $"Записано писем: {ok} из {list.Count}", $"Файл: {dlg.FileName}{split.Replace("\n\n", "\n")}\nУчётка: {_server.Account}\n{Lines(list)}", "export");
            if (ok == 0) { AppDialog.Info(OwnerWin(), $"Файл не создан: ни одно письмо не записано.{Errors(bad)}", "Mail"); return; }
            if (AppDialog.Confirm(OwnerWin(), $"Записано писем: {ok} из {list.Count}\n{dlg.FileName}{split}{Errors(bad)}\n\nВ Outlook: «Файл» → «Открыть и экспортировать» → «Открыть файл данных Outlook».\n\nПоказать файл в папке?", "Mail"))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{dlg.FileName}\"");
        });
    }

    private async Task<List<MailActionResult>> Export(List<MailHit> hits, string folder, Action<string> progress, CancellationToken token)
    {
        var list = await Task.Run(() => MailActions.ExportEml(_server, hits, folder, progress, token));
        var ok = list.Count(r => r.Error.Length == 0);
        Log("Mail: выгрузка .eml", ok == list.Count ? "OK" : "WARN", $"Выгружено писем: {ok} из {list.Count}", $"Папка: {folder}\nУчётка: {_server.Account}\n{Lines(list)}", "export");
        return list;
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task Delete()
    {
        var rows = Shown.Where(r => r.IsChecked && !r.Deleted).ToList();
        if (rows.Count == 0 || MailDialogs.Delete(OwnerWin(), rows.Select(r => r.Hit).ToList()) is not { } plan) return;
        await Act("Удаляю…", async (progress, token) =>
        {
            var skipped = new List<MailActionResult>();
            var folder = "";
            if (plan.ExportTo.Length > 0)
            {
                folder = NewFolder(plan.ExportTo);
                // что не выгрузилось — не удаляем
                skipped = (await Export(plan.Hits, folder, m => progress("Сначала копия: " + m), token)).Where(r => r.Error.Length > 0).Select(r => r with { Error = "копия не выгружена, письмо не тронуто: " + r.Error }).ToList();
            }
            var go = plan.Hits.Where(h => !skipped.Any(s => ReferenceEquals(s.Hit, h))).ToList();
            var list = (await Task.Run(() => MailActions.Delete(_server, go, plan.Hard, m => progress("Удаляю: " + m), token))).Concat(skipped).ToList();
            var errors = new Dictionary<MailHit, string>(ReferenceEqualityComparer.Instance);
            foreach (var r in list) errors[r.Hit] = r.Error;
            var how = (plan.Hard ? " безвозвратно" : ", можно восстановить") + (folder.Length > 0 ? ", есть копия" : "");
            _applying = true; // отметки снимаем разом, счёт — один раз в конце
            try
            {
                foreach (var row in rows)
                {
                    var gone = row.All.Where(h => errors.TryGetValue(h, out var e) && e.Length == 0).ToList();
                    var left = row.All.Where(h => !gone.Contains(h, ReferenceEqualityComparer.Instance)).ToList();
                    var fault = left.Select(h => errors.GetValueOrDefault(h, "")).FirstOrDefault(e => e.Length > 0) is { } why ? "не удалено: " + why : "";
                    if (gone.Count == 0) { if (fault.Length > 0) row.State = fault; continue; }
                    if (left.Count == 0) row.State = MailRow.DeletedPrefix + how;
                    else
                    {
                        var (old, at) = (row.Hit, _report?.Hits.FindIndex(h => ReferenceEquals(h, row.Hit)) ?? -1);
                        row.Hit = left[0] with { Direction = old.Direction, To = old.To, Found = old.Found, Copies = left.Skip(1).ToList(),
                            State = $"убрано из ящиков: {string.Join(", ", gone.Select(h => h.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase))}{how}{(fault.Length > 0 ? "; " + fault : "")}" };
                        if (at >= 0) _report!.Hits[at] = row.Hit;
                    }
                    row.IsChecked = false;
                }
            }
            finally { _applying = false; }
            CountChecked();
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
        var rows = Shown.Where(r => r.IsChecked && !r.Deleted && r.All.Any(h => h.HasAttachments)).ToList();
        if (rows.Count == 0) { AppDialog.Info(OwnerWin(), "У отмеченных писем нет вложений.", "Mail"); return; }
        (List<MailAttachment> Found, List<string> Errors)? got = null;
        await Act("Читаю вложения…", async (progress, token) =>
        {
            try { got = await Task.Run(() => MailAttachments.List(_server, rows.SelectMany(r => r.All).Where(h => h.HasAttachments).ToList(), progress, token)); }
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
                var mails = rows.SelectMany(r => r.All).Where(h => plan.Files.Any(f => ReferenceEquals(f.Hit, h))).ToList();
                var bad = (await Export(mails, folder, m => progress("Сначала копия: " + m), token)).Where(r => r.Error.Length > 0).ToList();
                skipped = plan.Files.SelectMany(f => bad.Where(b => ReferenceEquals(b.Hit, f.Hit)).Select(b => new MailAttachmentResult(f, "копия не выгружена, письмо не тронуто: " + b.Error))).ToList();
            }
            var go = plan.Files.Where(f => !skipped.Any(s => ReferenceEquals(s.Attachment, f))).ToList();
            var results = (await Task.Run(() => MailAttachments.Delete(_server, go, plan.Note, m => progress("Удаляю вложения: " + m), token))).Concat(skipped).ToList();
            foreach (var row in rows)
            {
                var mine = results.Where(r => row.All.Contains(r.Attachment.Hit, ReferenceEqualityComparer.Instance)).ToList();
                if (mine.Count == 0) continue;
                var gone = mine.Where(r => r.Error.Length == 0).Select(r => r.Attachment).ToList();
                foreach (var h in row.All.Where(h => mine.Any(r => ReferenceEquals(r.Attachment.Hit, h))))
                {
                    var left = list.Found.Where(f => ReferenceEquals(f.Hit, h) && !gone.Contains(f)).ToList();
                    h.Attachments = string.Join("; ", left.Select(f => f.Name));
                    h.HasAttachments = left.Any(f => !f.Inline);
                }
                row.State = (gone.Count > 0 ? "убраны вложения: " + string.Join("; ", gone.Select(f => f.Name).Distinct()) + (row.Hit.Copies.Count > 0 ? $" (ящики: {string.Join(", ", gone.Select(f => f.Hit.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase))})" : "") + (folder.Length > 0 ? ", есть копия" : "") : "")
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
