using System.Text;
using System.Text.RegularExpressions;
using LinuxOps.Models;
using LinuxOps.Services;
using Renci.SshNet;

namespace LinuxOps.Web.Services.Net;

/// <summary>SSH к сетевому устройству: версия прошивки и снимок конфига (exec, иначе интерактив).</summary>
public static class NetSsh
{
    public static NetFirmwareInfo ReadFirmware(HostConfig cfg, string vendor)
    {
        using var client = Connect(cfg);
        return vendor.Trim().ToLowerInvariant() switch
        {
            "cisco" => ReadCiscoFirmware(client),
            "f5" => ReadF5Firmware(client),
            "checkpoint" => ReadCheckpointFirmware(client),
            _ => throw new InvalidOperationException("Неизвестный производитель: " + vendor)
        };
    }

    /// <summary>Текст конфигурации. Ответ, не похожий на конфиг (ошибка, обрезка), — исключение: такое не сохраняется.</summary>
    public static string ReadConfig(HostConfig cfg, string vendor, string? enablePassword)
    {
        var v = vendor.Trim().ToLowerInvariant();
        using var client = Connect(cfg);
        var text = v switch
        {
            "cisco" => ReadCiscoConfig(client, enablePassword),
            "f5" => ReadF5Config(client),
            "checkpoint" => ReadCheckpointConfig(client),
            _ => throw new InvalidOperationException("Неизвестный производитель: " + vendor)
        };
        var bad = ConfigProblem(v, text);
        if (bad is not null) throw new InvalidOperationException(bad);
        return text;
    }

    /// <summary>null — похоже на полный конфиг; иначе — почему не сохраняем.</summary>
    public static string? ConfigProblem(string vendor, string text)
    {
        var t = text.Replace("\r\n", "\n").Trim();
        var first = t.Split('\n')[0].Trim();
        if (t.Length < 20) return "Устройство вернуло пустой ответ вместо конфигурации.";
        if (first.StartsWith('%') || first.StartsWith("CLINFR", StringComparison.Ordinal)
            || first.Contains("Syntax Error", StringComparison.OrdinalIgnoreCase))
            return "Устройство вернуло ошибку вместо конфигурации: " + Short(first);
        switch (vendor)
        {
            case "cisco":
                // IOS / IOS XE заканчивают конфиг строкой «end»; NX-OS — нет, но там есть «version» и «hostname»/«switchname»
                var lines = t.Split('\n').Select(l => l.TrimEnd()).ToList();
                var hasEnd = lines.Any(l => l == "end");
                var nx = lines.Any(l => l.StartsWith("!Command: show running-config", StringComparison.Ordinal));
                if (!hasEnd && !nx) return "Конфигурация Cisco без строки «end» — ответ обрезан, не сохраняю.";
                // низкий уровень привилегий может получить «урезанный» конфиг без hostname — это не полный конфиг
                if (!lines.Any(l => l.StartsWith("hostname ", StringComparison.Ordinal) || l.StartsWith("switchname ", StringComparison.Ordinal)))
                    return "В конфигурации Cisco нет hostname — похоже, уровня привилегий не хватает для полного конфига.";
                return null;
            case "f5":
                if (!t.Contains('{') || t.Count(c => c == '{') != t.Count(c => c == '}'))
                    return "Ответ tmsh list неполный (скобки не сходятся) — не сохраняю.";
                return null;
            case "checkpoint":
                if (!t.Split('\n').Any(l => l.TrimStart().StartsWith("set ", StringComparison.Ordinal)))
                    return "Ответ show configuration без строк «set …» — не сохраняю.";
                return null;
        }
        return null;
    }

    private static string Short(string s) => s.Length > 120 ? s[..120] + "…" : s;

    private static SshClient Connect(HostConfig host)
    {
        var client = new SshClient(SshAuth.Build(host, TimeSpan.FromSeconds(25)));
        SshAuth.AttachHostKey(client, host);
        client.Connect();
        return client;
    }

    // ---------- Cisco ----------

    private static NetFirmwareInfo ReadCiscoFirmware(SshClient client)
    {
        var text = Exec(client, "show version");
        if (NetFirmware.ParseCisco(text ?? "") is { } fromExec) return fromExec;
        using var cli = Cli.Open(client);
        cli.Run("terminal length 0");
        text = cli.Run("show version");
        return NetFirmware.ParseCisco(text) ?? throw new InvalidOperationException("Не разобран вывод show version.");
    }

    private static string ReadCiscoConfig(SshClient client, string? enablePassword)
    {
        // exec: уровень 15 отдаёт конфиг сразу
        var r = Exec(client, "show running-config");
        if (r is not null && ConfigProblem("cisco", r) is null) return r;

        using var cli = Cli.Open(client);
        cli.Run("terminal length 0");
        if (cli.Prompt.EndsWith('>'))
        {
            if (string.IsNullOrEmpty(enablePassword))
                throw new InvalidOperationException("Нужен уровень 15 или пароль enable.");
            cli.Enable(enablePassword);
        }
        return cli.Run("show running-config", TimeSpan.FromSeconds(120));
    }

    // ---------- F5 ----------

    private static NetFirmwareInfo ReadF5Firmware(SshClient client)
    {
        // оболочка учётки — bash (нужен «tmsh …») или tmsh (без префикса)
        var ver = Exec(client, "tmsh show sys version");
        var tmshShell = ver is null || !ver.Contains("Version", StringComparison.OrdinalIgnoreCase);
        if (tmshShell) ver = Exec(client, "show sys version");
        var prov = Exec(client, tmshShell ? "list sys provision" : "tmsh list sys provision") ?? "";
        return NetFirmware.ParseF5(ver ?? "", prov) ?? throw new InvalidOperationException("Не разобран вывод версии F5.");
    }

    private static string ReadF5Config(SshClient client)
    {
        var text = Exec(client, "tmsh list");
        if (text is null || ConfigProblem("f5", text) is not null) text = Exec(client, "list");
        return text ?? "";
    }

    // ---------- Check Point ----------

    private static NetFirmwareInfo ReadCheckpointFirmware(SshClient client)
    {
        // оболочка учётки — clish (команда как есть) или expert/bash (через clish -c)
        var text = Exec(client, "show version all");
        if (NetFirmware.ParseCheckpoint(text ?? "") is { } a) return a;
        text = Exec(client, "clish -c \"show version all\"");
        return NetFirmware.ParseCheckpoint(text ?? "") ?? throw new InvalidOperationException("Не разобран вывод show version all.");
    }

    private static string ReadCheckpointConfig(SshClient client)
    {
        var text = Exec(client, "show configuration");
        if (text is null || ConfigProblem("checkpoint", text) is not null)
            text = Exec(client, "clish -c \"show configuration\"");
        return text ?? "";
    }

    // ---------- общее ----------

    /// <summary>Команда в exec-канале; null — канал не дал ответа (устройство не поддерживает exec или ошибка).</summary>
    private static string? Exec(SshClient client, string command)
    {
        try
        {
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(120);
            var outp = cmd.Execute() ?? "";
            if (outp.Trim().Length == 0) outp = cmd.Error ?? "";
            return outp.Trim().Length == 0 ? null : outp;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Интерактивная консоль: приглашение запоминается при входе, ответ команды закончен,
    /// когда вывод кончается ровно этим приглашением и устройство замолчало. Символы «#» и «>»
    /// внутри вывода (баннеры, description) конец ответа не означают.
    /// </summary>
    private sealed class Cli : IDisposable
    {
        private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B[()][A-Z0-9]", RegexOptions.Compiled);
        private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);
        private readonly ShellStream _s;
        public string Prompt { get; private set; } = "";

        private Cli(ShellStream s) => _s = s;

        public static Cli Open(SshClient client)
        {
            var cli = new Cli(client.CreateShellStream("vt100", 200, 50, 1600, 1000, 65536));
            // баннер, потом приглашение: ждём, пока устройство замолчит на строке-приглашении
            var text = cli.ReadUntil(t => LastLine(t) is { } l && LooksLikePrompt(l), TimeSpan.FromSeconds(15));
            cli.Prompt = LastLine(text) ?? throw new InvalidOperationException("Не найдено приглашение устройства.");
            return cli;
        }

        public string Run(string command, TimeSpan? timeout = null)
        {
            Send(command);
            var p = Prompt;
            var text = ReadUntil(t => t.TrimEnd().EndsWith(p, StringComparison.Ordinal), timeout ?? TimeSpan.FromSeconds(45));
            return Body(text, command);
        }

        public void Enable(string password)
        {
            Send("enable");
            var t = ReadUntil(x => LastLine(x) is { } l && (l.EndsWith("Password:", StringComparison.OrdinalIgnoreCase) || LooksLikePrompt(l)),
                TimeSpan.FromSeconds(10));
            if ((LastLine(t) ?? "").EndsWith("Password:", StringComparison.OrdinalIgnoreCase))
            {
                Send(password);
                t = ReadUntil(x => LastLine(x) is { } l && (l.EndsWith("Password:", StringComparison.OrdinalIgnoreCase) || LooksLikePrompt(l)),
                    TimeSpan.FromSeconds(10));
            }
            var last = LastLine(t) ?? "";
            if (!last.EndsWith('#'))
            {
                if (last.EndsWith("Password:", StringComparison.OrdinalIgnoreCase)) { Send(""); Send(""); }
                throw new InvalidOperationException("Пароль enable не принят.");
            }
            Prompt = last;
        }

        private void Send(string line)
        {
            _s.Write(line + "\n");
            _s.Flush();
        }

        private string ReadUntil(Func<string, bool> done, TimeSpan timeout)
        {
            var sb = new StringBuilder();
            var until = DateTime.UtcNow + timeout;
            var lastData = DateTime.UtcNow;
            var buf = new byte[8192];
            while (DateTime.UtcNow < until)
            {
                var got = false;
                while (_s.DataAvailable)
                {
                    var n = _s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                    got = true;
                }
                if (got)
                {
                    lastData = DateTime.UtcNow;
                    // постраничный вывод, если terminal length 0 не сработал
                    var tail = Clean(sb.ToString());
                    if (tail.TrimEnd().EndsWith("--More--", StringComparison.Ordinal) || tail.TrimEnd().EndsWith("---(more)---", StringComparison.Ordinal))
                    { _s.Write(" "); _s.Flush(); }
                }
                else if (DateTime.UtcNow - lastData >= Quiet && done(Clean(sb.ToString())))
                    return Clean(sb.ToString());
                Thread.Sleep(50);
            }
            throw new TimeoutException("Нет ответа устройства за " + (int)timeout.TotalSeconds + " с.");
        }

        private static string Clean(string s) =>
            Ansi.Replace(s, "").Replace("\r\n", "\n").Replace("\r", "")
                .Replace(" --More-- \b\b\b\b\b\b\b\b\b\b          \b\b\b\b\b\b\b\b\b\b", "", StringComparison.Ordinal);

        private static string? LastLine(string text)
        {
            var lines = text.Split('\n');
            var l = lines[^1].TrimEnd();
            return l.Length == 0 ? null : l;
        }

        /// <summary>Строка-приглашение: короткая, кончается на &gt; # % $ (F5: «…(tmos)#», Check Point: «gw&gt;», «[Expert@gw:0]#»).</summary>
        private static bool LooksLikePrompt(string line) =>
            line.Length is > 1 and < 200 && line[^1] is '>' or '#' or '%' or '$';

        /// <summary>Вывод команды: без эха команды в начале и приглашения в конце.</summary>
        private string Body(string text, string command)
        {
            var lines = text.Split('\n').ToList();
            var i = lines.FindIndex(l => l.TrimEnd().EndsWith(command, StringComparison.Ordinal));
            if (i >= 0) lines.RemoveRange(0, i + 1);
            if (lines.Count > 0 && lines[^1].TrimEnd() == Prompt) lines.RemoveAt(lines.Count - 1);
            return string.Join('\n', lines).Trim('\n') + "\n";
        }

        public void Dispose()
        {
            try { _s.Write("exit\n"); _s.Flush(); } catch { /* закрываемся */ }
            _s.Dispose();
        }
    }
}
