using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LinuxOps.Models;

namespace LinuxOps.Services;

/// <summary>Чем на хосте управляется сеть (для смены IPv4).</summary>
public enum NetManager
{
    Unsupported,
    NetworkManager,
    Netplan,
    Ifcfg,
    Interfaces
}

/// <summary>Файл в /etc, где встречается старый IP.</summary>
public sealed class IpFileHit
{
    public required string Path { get; init; }
    /// <summary>Номера строк через запятую.</summary>
    public string Lines { get; init; } = "";
    public bool Replace { get; set; }
}

/// <summary>Снимок сети с хоста («Проверить»).</summary>
public sealed class ChangeIpProbe
{
    public string? Error { get; init; }
    public NetManager Manager { get; init; }
    public string ManagerText { get; init; } = "";
    public string Interface { get; init; } = "";
    public bool IsDhcp { get; init; }
    public string Address { get; init; } = "";
    public int Prefix { get; init; }
    public string Gateway { get; init; } = "";
    public string Dns { get; init; } = "";
    public string NmConnection { get; init; } = "";
    public string ConfigFile { get; init; } = "";
    public List<IpFileHit> Files { get; init; } = new();
    /// <summary>Есть ли arping на хосте (для проверки занятости нового адреса).</summary>
    public bool ArpingAvailable { get; init; }
    /// <summary>free / busy / unknown — по ping/arping нового адреса.</summary>
    public string NewAddressStatus { get; init; } = "unknown";
    /// <summary>Пояснение (нет arping, адрес свободен/занят).</summary>
    public string Note { get; init; } = "";
}

/// <summary>Параметры смены IP после правки в окне.</summary>
public sealed class ChangeIpRequest
{
    public required string NewAddress { get; init; }
    public required int Prefix { get; init; }
    public required string Gateway { get; init; }
    public required string Dns { get; init; }
    /// <summary>Пути файлов, в которых заменить старый IP (отмеченные галками).</summary>
    public IReadOnlyList<string> ReplaceFiles { get; init; } = Array.Empty<string>();
}

/// <summary>Итог «Применить».</summary>
public sealed class ChangeIpOutcome
{
    public bool Ok { get; init; }
    public bool RolledBack { get; init; }
    public string OldAddress { get; init; } = "";
    public string NewAddress { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Detail { get; init; } = "";
    public IReadOnlyList<string> Changed { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Смена IPv4 на Linux-хосте: проверка, применение с авто-откатом через systemd-run,
/// переподключение по новому адресу. Без UI — колбэки прогресса.
/// </summary>
public static partial class ChangeIp
{
    public const int RollbackSeconds = 180;
    public const int ApplyDelaySeconds = 5;
    public const int ReconnectTimeoutSeconds = 120;

    private static readonly Regex Ipv4Rx = new(
        @"^(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string ManagerLabel(NetManager m) => m switch
    {
        NetManager.NetworkManager => "NetworkManager (nmcli)",
        NetManager.Netplan => "netplan",
        NetManager.Ifcfg => "ifcfg (RHEL)",
        NetManager.Interfaces => "/etc/network/interfaces",
        _ => "не поддерживается"
    };

    /// <summary>null — ок; иначе текст ошибки формата.</summary>
    public static string? ValidateIpv4(string? value, string field = "Адрес")
    {
        var s = (value ?? "").Trim();
        if (s.Length == 0) return $"{field}: укажите IPv4.";
        if (!Ipv4Rx.IsMatch(s)) return $"{field}: нужен IPv4 вида 192.168.1.10.";
        if (!IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return $"{field}: недопустимый IPv4.";
        return null;
    }

    public static string? ValidateDnsList(string? dns)
    {
        var parts = (dns ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return "DNS: укажите хотя бы один IPv4.";
        foreach (var p in parts)
        {
            var err = ValidateIpv4(p, "DNS");
            if (err is not null) return err;
        }
        return null;
    }

    public static string? ValidatePrefix(int prefix)
        => prefix is >= 1 and <= 32 ? null : "Маска: префикс от 1 до 32.";

    /// <summary>Шлюз в той же подсети, что и новый адрес.</summary>
    public static bool SameSubnet(string address, string gateway, int prefix)
    {
        if (!IPAddress.TryParse(address, out var a) || !IPAddress.TryParse(gateway, out var g)) return false;
        if (a.AddressFamily != AddressFamily.InterNetwork || g.AddressFamily != AddressFamily.InterNetwork) return false;
        var ab = a.GetAddressBytes();
        var gb = g.GetAddressBytes();
        var bits = prefix;
        for (var i = 0; i < 4; i++)
        {
            var take = Math.Min(8, Math.Max(0, bits));
            var mask = take == 0 ? (byte)0 : (byte)(0xFF << (8 - take));
            if ((ab[i] & mask) != (gb[i] & mask)) return false;
            bits -= 8;
        }
        return true;
    }

    public static string PrefixToMask(int prefix)
    {
        if (prefix is < 0 or > 32) return "";
        uint m = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return $"{(m >> 24) & 255}.{(m >> 16) & 255}.{(m >> 8) & 255}.{m & 255}";
    }

    public static int? MaskToPrefix(string mask)
    {
        if (!IPAddress.TryParse(mask.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = ip.GetAddressBytes();
        uint m = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        var bits = 0;
        var seenZero = false;
        for (var i = 31; i >= 0; i--)
        {
            var one = (m & (1u << i)) != 0;
            if (one)
            {
                if (seenZero) return null;
                bits++;
            }
            else seenZero = true;
        }
        return bits;
    }

    /// <summary>Проверки перед «Применить» (формат, подсеть, занятость в Inventory).</summary>
    public static string? ValidateRequest(ChangeIpRequest req, ChangeIpProbe probe, IEnumerable<string> inventoryHosts)
    {
        if (probe.Manager == NetManager.Unsupported)
            return probe.Error ?? "Менеджер сети не поддерживается — смену IP не делаю.";
        if (probe.Error is not null && probe.NewAddressStatus != "busy") return probe.Error;
        if (probe.Interface.Length == 0) return "Не найден интерфейс с текущим адресом хоста.";
        if (probe.NewAddressStatus == "busy")
            return "Новый адрес отвечает на ping/arping — похоже, занят.";

        var err = ValidateIpv4(req.NewAddress, "Новый адрес")
                  ?? ValidatePrefix(req.Prefix)
                  ?? ValidateIpv4(req.Gateway, "Шлюз")
                  ?? ValidateDnsList(req.Dns);
        if (err is not null) return err;

        if (string.Equals(req.NewAddress.Trim(), probe.Address, StringComparison.OrdinalIgnoreCase))
            return "Новый адрес совпадает со старым.";

        if (!SameSubnet(req.NewAddress.Trim(), req.Gateway.Trim(), req.Prefix))
            return "Шлюз не в той же подсети, что новый адрес.";

        foreach (var other in inventoryHosts)
        {
            if (string.Equals(other.Trim(), req.NewAddress.Trim(), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(other.Trim(), probe.Address, StringComparison.OrdinalIgnoreCase))
                return $"Адрес уже есть у другого хоста в Inventory: {other}.";
        }

        return null;
    }

    /// <summary>«Проверить» — только чтение на хосте (+ arping/ping нового адреса, если передан).</summary>
    public static ChangeIpProbe Probe(HostConfig host, string? candidateNewAddress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            using var ssh = SshRunner.Connect(host);
            var env = new Dictionary<string, string>
            {
                ["LINUXOPS_OLD_IP"] = host.Host.Trim(),
                ["LINUXOPS_NEW_IP"] = (candidateNewAddress ?? "").Trim(),
                ["LINUXOPS_GREP_MAX"] = "40",
                ["LINUXOPS_GREP_SEC"] = "20"
            };
            var action = new ActionDefinition { Id = "change-ip-probe", Privilege = "sudo/root", TimeoutSeconds = 90 };
            var result = ssh.Run("change-ip-probe", ProbeScript, 90, SshRunner.NeedsSudo(host, action), host, env, cancellationToken);
            if (result.ExitCode != 0)
                return new ChangeIpProbe { Error = FirstLine(result.StdErr) ?? FirstLine(result.StdOut) ?? $"exit {result.ExitCode}" };
            return ParseProbe(result.StdOut);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ChangeIpProbe { Error = ex.Message };
        }
    }

    public static async Task<ChangeIpProbe> ProbeAsync(HostConfig host, string? candidateNewAddress = null, CancellationToken cancellationToken = default)
        => await Task.Run(() => Probe(host, candidateNewAddress, cancellationToken), cancellationToken);

    /// <summary>
    /// Применить смену IP: бэкап → таймер отката → смена → переподключение → отмена отката или ожидание возврата.
    /// Колбэк progress — короткие статусы для UI.
    /// </summary>
    public static async Task<ChangeIpOutcome> ApplyAsync(
        HostConfig host,
        ChangeIpProbe probe,
        ChangeIpRequest request,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        var oldIp = host.Host.Trim();
        var newIp = request.NewAddress.Trim();
        var changed = new List<string> { $"интерфейс {probe.Interface}: {oldIp}/{probe.Prefix} → {newIp}/{request.Prefix}" };
        foreach (var f in request.ReplaceFiles) changed.Add("файл " + f);

        var gate = ValidateRequest(request, probe, Array.Empty<string>());
        // Inventory check — на стороне UI; здесь ещё раз формат.
        if (gate is not null && !gate.Contains("Inventory", StringComparison.Ordinal))
            return Fail(oldIp, newIp, gate);

        progress?.Report("подготовка на хосте…");
        string unitSuffix;
        try
        {
            unitSuffix = await Task.Run(() => ScheduleApply(host, probe, request, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail(oldIp, newIp, "Не удалось подготовить смену IP: " + ex.Message);
        }

        var sinceSchedule = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report($"жду смену адреса (~{ApplyDelaySeconds} с)…");
        await Task.Delay(TimeSpan.FromSeconds(ApplyDelaySeconds + 2), cancellationToken);

        progress?.Report($"подключаюсь к {newIp}…");
        var newHost = CloneHost(host, newIp);
        // тот же хост — тот же ключ: отпечаток старого адреса заранее на новый, иначе посреди отсчёта отката
        // всплывёт «Доверять?»; чужой ключ на новом адресе даст «ключ изменился» — как и должно
        var port = host.Port <= 0 ? 22 : host.Port;
        var seededKey = false;
        if (KnownHostsStore.Find(oldIp, port) is { } fp && KnownHostsStore.Find(newIp, port) is null)
        {
            KnownHostsStore.Remember(newIp, port, fp);
            seededKey = true;
        }
        var connected = await TryConnectAsync(newHost, ReconnectTimeoutSeconds, progress, cancellationToken);
        if (connected)
        {
            progress?.Report("отменяю откат…");
            try
            {
                await Task.Run(() => CancelRollback(newHost, unitSuffix, cancellationToken), cancellationToken);
            }
            catch (Exception ex)
            {
                return new ChangeIpOutcome
                {
                    Ok = true,
                    OldAddress = oldIp,
                    NewAddress = newIp,
                    Changed = changed,
                    Summary = $"Адрес сменён на {newIp}, но откат не снят: {ex.Message}. Проверьте unit linuxops-ip-* на хосте.",
                    Detail = Reminder
                };
            }

            return new ChangeIpOutcome
            {
                Ok = true,
                OldAddress = oldIp,
                NewAddress = newIp,
                Changed = changed,
                Summary = $"Адрес сменён: {oldIp} → {newIp}.",
                Detail = Reminder
            };
        }

        if (seededKey) KnownHostsStore.Forget(newIp, port);
        progress?.Report($"не удалось подключиться к {newIp} — жду откат ({RollbackSeconds} с)…");
        // таймер отката считает от подготовки — ждать до него (+15 с на перезапуск сети), а не полный срок заново
        var remain = TimeSpan.FromSeconds(RollbackSeconds + 15) - sinceSchedule.Elapsed;
        if (remain > TimeSpan.Zero)
            await Task.Delay(remain, cancellationToken);

        progress?.Report($"проверяю старый адрес {oldIp}…");
        var oldBack = await TryConnectAsync(host, 45, progress, cancellationToken);
        var msg = oldBack
            ? $"Не удалось подключиться по новому адресу {newIp} — хост вернулся к старому {oldIp}."
            : $"Не удалось подключиться по новому адресу {newIp}; старый {oldIp} тоже не отвечает — проверьте консоль хоста.";

        return new ChangeIpOutcome
        {
            Ok = false,
            RolledBack = oldBack,
            OldAddress = oldIp,
            NewAddress = newIp,
            Changed = changed,
            Summary = msg,
            Detail = Reminder
        };
    }

    public const string Reminder =
        "Обновите вручную: запись DNS, мониторинг, бэкапы, внешние файрволы и балансировщики.";

    private static ChangeIpOutcome Fail(string oldIp, string newIp, string summary) => new()
    {
        Ok = false,
        OldAddress = oldIp,
        NewAddress = newIp,
        Summary = summary,
        Detail = Reminder
    };

    private static HostConfig CloneHost(HostConfig src, string newAddress) => new()
    {
        Name = src.Name,
        Host = newAddress,
        Port = src.Port,
        Username = src.Username,
        Auth = src.Auth,
        PrivateKeyPath = src.PrivateKeyPath,
        Password = src.Password,
        PrivateKeyText = src.PrivateKeyText,
        UseSudo = src.UseSudo,
        FolderId = src.FolderId
    };

    private static async Task<bool> TryConnectAsync(HostConfig host, int timeoutSeconds, IProgress<string>? progress, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            progress?.Report($"подключение к {host.Host} (попытка {attempt})…");
            try
            {
                await Task.Run(() =>
                {
                    using var ssh = SshRunner.Connect(host, TimeSpan.FromSeconds(12));
                    var r = ssh.Run("change-ip-ping", "echo ok\n", 15, sudo: false, host, null, ct);
                    if (r.ExitCode != 0) throw new InvalidOperationException(FirstLine(r.StdErr) ?? "exit");
                }, ct);
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                await Task.Delay(3000, ct);
            }
        }
        return false;
    }

    private static string? FirstLine(string text)
        => text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}
