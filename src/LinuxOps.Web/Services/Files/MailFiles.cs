using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace LinuxOps.Web.Services.Files;

/// <summary>
/// Файлы вкладки Mail (вложения, отчёты) — из памяти сервиса, на диск не ложатся. Скачивание — одноразовая ссылка на 2 минуты,
/// просмотр — пока окно открыто, не дольше 15 минут. Ссылка действует только для того, кто её получил.
/// </summary>
public sealed class MailFiles
{
    private const long MaxTotal = 512L << 20;
    private sealed record Item(string Login, byte[] Data, string Type, string? Name, DateTime Expires);

    private readonly ConcurrentDictionary<string, Item> _map = new();
    private readonly object _gate = new();

    /// <summary>name — отдать как файл для скачивания; null — показать в окне. Возвращает адрес.</summary>
    public string Put(string login, byte[] data, string type, string? name)
    {
        lock (_gate)
        {
            foreach (var old in _map.Where(kv => kv.Value.Expires < DateTime.UtcNow).Select(kv => kv.Key).ToList()) _map.TryRemove(old, out _);
            if (_map.Values.Sum(i => (long)i.Data.Length) + data.Length > MaxTotal) throw new InvalidOperationException("Сейчас скачивается слишком много файлов — повторите через пару минут.");
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _map[id] = new Item(login, data, type, name, DateTime.UtcNow.AddMinutes(name is null ? 15 : 2));
            return "/mail/file/" + id;
        }
    }

    /// <summary>Окно просмотра закрыли.</summary>
    public void Drop(string url) => _map.TryRemove(url[(url.LastIndexOf('/') + 1)..], out _);

    public static void Map(WebApplication app) => app.MapGet("/mail/file/{id}", Get).RequireAuthorization();

    private static IResult Get(HttpContext ctx, string id, MailFiles files)
    {
        if (!files._map.TryGetValue(id, out var f) || f.Expires < DateTime.UtcNow
            || !string.Equals(f.Login, ctx.User.Identity?.Name, StringComparison.OrdinalIgnoreCase)) return Results.StatusCode(403);
        if (f.Name is not null && !files._map.TryRemove(new KeyValuePair<string, Item>(id, f))) return Results.StatusCode(403);
        // файл прислан извне: браузер не должен угадывать тип и хранить копию
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        return f.Name is null ? Results.Bytes(f.Data, f.Type) : Results.File(f.Data, "application/octet-stream", f.Name);
    }
}