using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LinuxOps.Services.Mail;

/// <summary>
/// Сеанс Exchange PowerShell через помощник pwsh\LinuxOps.PsHost.exe. Нужен для того, чего нет в EWS: журнал доставки и выгрузка в PST.
/// Пароль уходит помощнику через stdin, а не в командной строке. Отмена завершает процесс помощника.
/// </summary>
public sealed class ExchangeShell : IAsyncDisposable
{
    public static string HostExe { get; set; } = Path.Combine(AppContext.BaseDirectory, "pwsh", "LinuxOps.PsHost.exe");

    public sealed record Command(string Name, Dictionary<string, object> Args);
    public sealed record Answer(List<Dictionary<string, string>> Rows, List<string> Errors);

    private readonly Process _proc;
    private ExchangeShell(Process proc) => _proc = proc;

    public static async Task<ExchangeShell> Open(MailServer server, CancellationToken ct)
    {
        if (!File.Exists(HostExe)) throw new InvalidOperationException("Не найден движок PowerShell: " + HostExe);
        var psi = new ProcessStartInfo(HostExe, "--exchange")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = Path.GetDirectoryName(HostExe)!
        };
        var shell = new ExchangeShell(Process.Start(psi) ?? throw new InvalidOperationException("Движок PowerShell не запустился."));
        try
        {
            var a = await shell.Ask(new { Uri = server.ShellUrl, User = server.Current ? "" : server.User, Password = server.Current ? "" : server.Password, server.Basic, server.IgnoreCert }, ct);
            if (a.Errors.Count > 0) throw new InvalidOperationException(ConnectError(a.Errors[0], server.Basic));
            return shell;
        }
        catch { await shell.DisposeAsync(); throw; }
    }

    /// <summary>Конвейер команд; select — какие свойства результата вернуть (строками; списки — через перевод строки, даты — ISO).</summary>
    public Task<Answer> Run(IReadOnlyList<Command> pipeline, string[] select, CancellationToken ct) => Ask(new { Pipeline = pipeline, Select = select }, ct);

    public Task<Answer> Run(string name, Dictionary<string, object> args, string[] select, CancellationToken ct) => Run([new Command(name, args)], select, ct);

    /// <summary>Дата как значение параметра.</summary>
    public static object Date(DateTime local) => new { Date = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime() };

    private async Task<Answer> Ask(object request, CancellationToken ct)
    {
        try
        {
            await _proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), ct);
            await _proc.StandardInput.FlushAsync(ct);
            var line = await _proc.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("движок PowerShell завершился");
            return JsonSerializer.Deserialize<Answer>(line)!;
        }
        catch (IOException ex) { throw new InvalidOperationException("Exchange PowerShell: " + ex.Message); }
    }

    internal static string ConnectError(string text, bool basic)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        var i = line.IndexOf("failed with the following error message", StringComparison.OrdinalIgnoreCase);
        if (i >= 0 && line.IndexOf(':', i) is > 0 and var c) line = line[(c + 1)..].Trim();
        i = line.IndexOf("For more information", StringComparison.OrdinalIgnoreCase);
        if (i >= 0) line = line[..i].Trim();
        if (line.Length == 0) line = "Access is denied"; // на отказ Basic (401) WinRM текста не даёт
        var hint = basic
            ? line.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || line.Contains("401", StringComparison.Ordinal)
                ? "Проверьте пароль и что для каталога PowerShell на Exchange включён вход Basic. "
                : line.Contains("certificate", StringComparison.OrdinalIgnoreCase) ? "Сертификат Exchange не принят. " : ""
            : "Вход Kerberos: компьютер должен видеть контроллер домена, а сервер указывается полным именем. Если компьютер не в домене — отметьте в «Подключение…» вход Basic. ";
        return "Нет подключения к Exchange PowerShell. " + hint + "Ответ: " + (line.Length > 300 ? line[..300] + "…" : line);
    }

    /// <summary>«…is not recognized…» у Exchange значит, что роли нет: недоступные команды он просто не показывает.</summary>
    internal static string CommandError(string text, string role)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Contains("is not recognized", StringComparison.OrdinalIgnoreCase) || line.Contains("CommandNotFound", StringComparison.OrdinalIgnoreCase) || line.Contains("parameter cannot be found", StringComparison.OrdinalIgnoreCase)
            ? $"У учётки нет роли Exchange «{role}». Ответ: {line}" : line;
    }

    public static async Task<string> Probe(MailServer server, CancellationToken ct)
    {
        try
        {
            await using var s = await Open(server, ct);
            var names = (await s.Run("Get-Command", [], ["Name"], ct)).Rows.Select(r => r["Name"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return "Exchange PowerShell — OK: «Кому пришло» " + (names.Contains("Get-MessageTrackingLog") ? "доступно" : "недоступно, нет роли Message Tracking")
                + ", PST " + (names.Contains("New-MailboxExportRequest") ? "доступно" : "недоступно, нет роли Mailbox Import Export");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return "Exchange PowerShell — " + ex.Message; }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            _proc.StandardInput.Close(); // помощник закрывает сеанс сам
            if (!_proc.WaitForExit(300)) _proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _proc.Dispose();
        return ValueTask.CompletedTask;
    }
}