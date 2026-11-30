using System.Diagnostics;
using System.Text;

namespace LinuxOps.Web.Services;

/// <summary>
/// Завершает сеансы учётки пула на Windows-хосте по WinRM (pwsh, Negotiate).
/// Входит отдельная учётка, которой можно гасить чужой сеанс: обычный пользователь RDP WinRM не откроет.
/// Смена пароля в AD открытый рабочий стол не закрывает.
/// Пустая строка — сеанса уже нет или он завершён. Иначе текст, пароль не менять.
/// </summary>
public static class RdpPoolWin
{
    public static async Task<string> Logoff(string host, string domain, string sessionSam, string credUser, string credPassword)
    {
        host = host.Trim();
        credUser = credUser.Trim();
        if (host.Length == 0) return "У хоста нет адреса, сеанс Windows не завершён.";
        if (credUser.Length == 0 || credPassword.Length == 0) return "Не задана учётка, которой можно завершить сеанс.";
        var user = credUser.Contains('\\') || credUser.Contains('@') ? credUser
            : domain.Length > 0 ? $"{credUser}@{domain}" : credUser;
        var script = """
            $ErrorActionPreference = 'Stop'
            $PSNativeCommandUseErrorActionPreference = $false
            $sec = ConvertTo-SecureString -String $env:LO_POOL_PW -AsPlainText -Force
            $cred = [pscredential]::new($env:LO_POOL_USER, $sec)
            $r = Invoke-Command -ComputerName $env:LO_POOL_HOST -Credential $cred -Authentication Negotiate -ScriptBlock {
              param($sam)
              $quser = Join-Path $env:SystemRoot 'System32\quser.exe'
              $logoff = Join-Path $env:SystemRoot 'System32\logoff.exe'
              $q = & $quser $sam 2>&1 | Out-String
              if ($q -match 'No User exists|No user|не существует|не найден') { 'none'; return }
              $n = 0
              foreach ($line in ($q -split '\r?\n')) {
                if ($line -match '\s(\d+)\s+(Active|Disc|Активно|Диск)\b') {
                  & $logoff $Matches[1] | Out-Null
                  $n++
                }
              }
              if ($n -eq 0) { throw "не разобрал ответ quser: $($q.Trim())" }
              "ok $n"
            } -ArgumentList $env:LO_POOL_SAM
            $r
            """;
        var (code, stdout, stderr) = await Run(script, host, user, sessionSam, credPassword);
        if (code == 0) return "";
        var text = First(stderr.Length > 0 ? stderr : stdout);
        if (credPassword.Length > 0) text = text.Replace(credPassword, "***");
        if (text.Length == 0) text = code < 0 ? "pwsh не ответил" : "код " + code;
        return "Сеанс Windows не завершён: " + text;
    }

    private static string First(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length > 300 ? line[..300] : line;
    }

    private static async Task<(int Code, string Out, string Err)> Run(string script, string host, string user, string sam, string password)
    {
        var psi = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script }) psi.ArgumentList.Add(a);
        psi.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["POWERSHELL_UPDATECHECK"] = "Off";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["LO_POOL_HOST"] = host;
        psi.Environment["LO_POOL_USER"] = user;
        psi.Environment["LO_POOL_SAM"] = sam;
        psi.Environment["LO_POOL_PW"] = password;
        try
        {
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                return (-1, "", "WinRM не ответил за 40 с");
            }
            return (p.ExitCode, await o, await e);
        }
        catch (System.ComponentModel.Win32Exception) { return (-1, "", "pwsh не найден"); }
    }
}
