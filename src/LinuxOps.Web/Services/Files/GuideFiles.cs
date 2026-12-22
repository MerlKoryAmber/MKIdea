using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services.Files;

/// <summary>
/// Руководства внутри сервиса (⚙ → «Инструкция»): те же файлы, что docs/linuxops.web/guide, едут в сборке — каталог guide.
/// Пользователя — любому вошедшему, администратора — с правом «Настройки».
/// </summary>
public static class GuideFiles
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "guide");

    public static void Map(WebApplication app)
    {
        app.MapGet("/guide/user", (HttpContext ctx) => Send(ctx, "user-guide.html", "text/html; charset=utf-8")).RequireAuthorization();
        app.MapGet("/guide/admin", (HttpContext ctx, LoginService login) =>
        {
            var p = ctx.User;
            var user = login.Resolve(p.Identity?.Name ?? "", p.FindFirst("kind")?.Value ?? "", p.FindFirst("display")?.Value ?? "", p.FindAll("grp").Select(c => c.Value));
            return user?.Can(Perm.Settings) == true ? Send(ctx, "admin-guide.html", "text/html; charset=utf-8") : Results.StatusCode(403);
        }).RequireAuthorization();
        app.MapGet("/guide/guide.css", (HttpContext ctx) => Send(ctx, "guide.css", "text/css; charset=utf-8")).RequireAuthorization();
        app.MapGet("/guide/img/{name}", (HttpContext ctx, string name) => Image(name) is { } type ? Send(ctx, Path.Combine("img", name), type) : Results.NotFound()).RequireAuthorization();
    }

    /// <summary>Тип картинки; null — имя не наше (путь, другой тип).</summary>
    public static string? Image(string name) =>
        !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || name.Contains("..") ? null
        : Path.GetExtension(name) switch { ".jpg" => "image/jpeg", ".png" => "image/png", _ => null };

    private static IResult Send(HttpContext ctx, string file, string type)
    {
        var path = Path.Combine(Root, file);
        if (!File.Exists(path)) return Results.NotFound();
        // после обновления сервиса — сразу новая версия: браузер переспрашивает, неизменённое не качает
        ctx.Response.Headers.CacheControl = "private, no-cache";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(path, type, lastModified: File.GetLastWriteTimeUtc(path));
    }
}