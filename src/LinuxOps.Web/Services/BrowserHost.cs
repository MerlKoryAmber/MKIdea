using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxOps.Web.Services;

/// <summary>Запущенный контейнер браузера (VNC на 127.0.0.1).</summary>
public sealed class BrowserInstance
{
    public required string Name { get; init; }
    public required string TicketId { get; init; }
    public required string Login { get; init; }
    public required int Port { get; init; }
    public required string Password { get; init; }
    public required string Url { get; init; }
    public DateTime Created { get; } = DateTime.UtcNow;
    public bool Connected { get; set; }
}

/// <summary>
/// Жизненный цикл контейнеров Chromium+VNC: старт/стоп через помощник root (как хранилище записей),
/// потому что службе нельзя поднимать привилегии (NoNewPrivileges) и нужен podman.
/// Метка контейнера: <c>linuxops.browser=1</c>. При старте службы — убрать оставшиеся.
/// </summary>
public sealed class BrowserHost(ILogger<BrowserHost> log) : IHostedService
{
    public const string Image = "localhost/linuxops-browser:1";
    private const string Label = "linuxops.browser=1";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConcurrentDictionary<string, BrowserInstance> _byTicket = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BrowserInstance> _byName = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _orphanCts;

    public IReadOnlyCollection<BrowserInstance> List() => _byTicket.Values.ToList();

    public void MarkConnected(string ticketId)
    {
        if (_byTicket.TryGetValue(ticketId, out var b)) b.Connected = true;
    }

    private readonly Dictionary<string, int> _starting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Занять место под запуск с учётом предела сеансов (limit 0 — без предела): идущие сеансы (liveCount),
    /// запуски в процессе и контейнеры, ещё не подключённые к туннелю. Освободить — <see cref="EndStart"/>.
    /// </summary>
    public bool TryBeginStart(string login, int limit, int liveCount)
    {
        lock (_starting)
        {
            var starting = _starting.GetValueOrDefault(login);
            var waiting = _byTicket.Values.Count(b => !b.Connected && string.Equals(b.Login, login, StringComparison.OrdinalIgnoreCase));
            if (limit > 0 && liveCount + starting + waiting >= limit) return false;
            _starting[login] = starting + 1;
            return true;
        }
    }

    public void EndStart(string login)
    {
        lock (_starting)
        {
            var n = _starting.GetValueOrDefault(login) - 1;
            if (n > 0) _starting[login] = n; else _starting.Remove(login);
        }
    }

    /// <summary>Запустить контейнер под сеанс. null + why — отказ.</summary>
    public async Task<(BrowserInstance? Inst, string Why)> StartAsync(string ticketId, string login, string url, int width, int height, IReadOnlyList<string> allowLines, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
            return (null, "Браузер работает только на Linux-сервере (podman).");

        width = Math.Clamp(width, 800, 3840);
        height = Math.Clamp(height, 500, 2160);
        var name = "linuxops-browser-" + ticketId[..12];
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var pac = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(BrowserAllowlist.PacScript(allowLines)));

        var req = new Dictionary<string, object?>
        {
            ["op"] = "start",
            ["id"] = ticketId,
            ["name"] = name,
            ["url"] = url,
            ["width"] = width,
            ["height"] = height,
            ["password"] = password,
            ["image"] = Image,
            ["pac"] = pac
        };

        var (ok, msg, port) = await CallHelperAsync(req, ct);
        if (!ok) return (null, msg.Length > 0 ? msg : "Не удалось запустить контейнер браузера.");

        var inst = new BrowserInstance { Name = name, TicketId = ticketId, Login = login, Port = port, Password = password, Url = url };
        _byTicket[ticketId] = inst;
        _byName[name] = inst;
        return (inst, "");
    }

    public async Task StopAsync(string? ticketId, string? name = null)
    {
        BrowserInstance? inst = null;
        if (ticketId is { Length: > 0 }) _byTicket.TryGetValue(ticketId, out inst);
        name ??= inst?.Name;
        if (name is null or { Length: 0 }) return;
        if (inst is null) _byName.TryGetValue(name, out inst);
        var ok = !OperatingSystem.IsLinux();
        if (!ok)
        {
            try
            {
                (ok, var msg, _) = await CallHelperAsync(new Dictionary<string, object?> { ["op"] = "stop", ["id"] = ticketId ?? "", ["name"] = name }, CancellationToken.None);
                if (!ok) log.LogWarning("остановка контейнера браузера {Name}: {Msg}", name, msg);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "остановка контейнера браузера {Name}", name);
            }
        }
        // запись снимаем только после ответа помощника: иначе при таймауте контейнер остаётся, а OrphanLoop его уже не видит
        if (ok || inst is null)
        {
            if (inst is not null) _byTicket.TryRemove(inst.TicketId, out _);
            _byName.TryRemove(name, out _);
        }
        else inst.Connected = false; // OrphanLoop повторит остановку
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _orphanCts = new CancellationTokenSource();
        var ct = _orphanCts.Token;
        // очистка — в фоне: помощник может не ответить (нет юнита, podman занят), служба должна подняться сразу
        if (OperatingSystem.IsLinux())
            _ = Task.Run(async () =>
            {
                try
                {
                    var (ok, msg, _) = await CallHelperAsync(new Dictionary<string, object?> { ["op"] = "cleanup", ["id"] = "boot" }, ct);
                    if (!ok) log.LogWarning("очистка контейнеров браузера при старте: {Msg}", msg);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { log.LogWarning(ex, "очистка контейнеров браузера при старте"); }
            }, ct);
        _ = Task.Run(() => OrphanLoop(ct), ct);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try { _orphanCts?.Cancel(); } catch (ObjectDisposedException) { }
        _orphanCts?.Dispose();
        // служба останавливается — убрать контейнеры сейчас, а не при следующем старте. Ответа не ждём:
        // запрос обработает помощник root (path-юнит) и без службы
        if (OperatingSystem.IsLinux() && !_byTicket.IsEmpty)
        {
            try
            {
                var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                var queue = QueueDir();
                Directory.CreateDirectory(queue);
                var reqPath = Path.Combine(queue, id + ".req");
                File.WriteAllText(reqPath + ".tmp", JsonSerializer.Serialize(new Dictionary<string, object?> { ["op"] = "cleanup", ["id"] = id }, JsonOpts));
                File.Move(reqPath + ".tmp", reqPath, overwrite: true);
                log.LogInformation("браузер: остановка службы — контейнеров {N}, запрошена очистка", _byTicket.Count);
            }
            catch (Exception ex) { log.LogWarning(ex, "браузер: очистка при остановке службы"); }
        }
        return Task.CompletedTask;
    }

    private async Task OrphanLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
            var stale = _byTicket.Values.Where(b => !b.Connected && DateTime.UtcNow - b.Created > TimeSpan.FromSeconds(90)).ToList();
            foreach (var b in stale)
            {
                log.LogInformation("браузер: удалён неподключённый контейнер {Name}", b.Name);
                await StopAsync(b.TicketId, b.Name);
            }
        }
    }

    /// <summary>
    /// Запрос помощнику root через файл (как linuxops-web-storage): служба пишет JSON в очередь,
    /// path-юнит запускает browser-ctl.sh, ответ — в /run/linuxops-browser/&lt;id&gt;.json.
    /// </summary>
    private async Task<(bool Ok, string Message, int Port)> CallHelperAsync(Dictionary<string, object?> req, CancellationToken ct)
    {
        var id = req.GetValueOrDefault("id")?.ToString() ?? Guid.NewGuid().ToString("N");
        if (!Regex.IsMatch(id, @"^[a-fA-F0-9]{8,64}$")) id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        req["id"] = id;

        var queue = QueueDir();
        var resultDir = ResultDir();
        Directory.CreateDirectory(queue);
        var resultPath = Path.Combine(resultDir, id + ".json");
        try { if (File.Exists(resultPath)) File.Delete(resultPath); } catch { }

        var reqPath = Path.Combine(queue, id + ".req");
        var tmp = reqPath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(req, JsonOpts), ct);
        File.Move(tmp, reqPath, overwrite: true);

        // на лабе/без юнита — прямой вызов скрипта, если есть и мы root-capable (разработка)
        var script = DirectScript();
        if (script is not null)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("/bin/bash", [script, "apply"])
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                })!;
                await p.WaitForExitAsync(ct);
            }
            catch (Exception ex) { log.LogDebug(ex, "прямой browser-ctl"); }
        }

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(resultPath))
            {
                try
                {
                    await using var fs = new FileStream(resultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var doc = await JsonDocument.ParseAsync(fs, cancellationToken: ct);
                    var root = doc.RootElement;
                    var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                    var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var n) ? n : 0;
                    try { File.Delete(resultPath); } catch { }
                    return (ok, msg, port);
                }
                catch (JsonException) { /* ещё пишут */ }
                catch (IOException) { }
            }
            await Task.Delay(200, ct);
        }
        return (false, "Помощник браузера не ответил. На сервере: systemctl status linuxops-browser.path", 0);
    }

    private static string QueueDir() =>
        Environment.GetEnvironmentVariable("LINUXOPS_BROWSER_QUEUE") is { Length: > 0 } q ? q
        : Path.Combine(WebPaths.DataDir, "browser", "queue");

    private static string ResultDir() =>
        Environment.GetEnvironmentVariable("LINUXOPS_BROWSER_RESULT") is { Length: > 0 } r ? r
        : "/run/linuxops-browser";

    private static string? DirectScript()
    {
        // только явно (разработка): в установке скрипт лежит рядом, но от пользователя службы он съел бы запрос
        // из очереди раньше помощника root и упал без прав — запросы обрабатывает только linuxops-browser.service
        var env = Environment.GetEnvironmentVariable("LINUXOPS_BROWSER_CTL");
        return env is { Length: > 0 } && File.Exists(env) ? env : null;
    }
}
