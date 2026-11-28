using System.Text;
using System.Text.RegularExpressions;

namespace LinuxOps.Web.Services;

/// <summary>
/// Свой логотип (⚙ → Внешний вид): байты в DataDir/brand-logo, тип и версия — в settings.
/// Стандартный маскот — wwwroot/img/mk-mascot.png. Отдача — GET /brand/logo?v=…
/// </summary>
public sealed class BrandLogo
{
    public const long MaxBytes = 512 * 1024;
    public const string MetaKey = "brand.logo";

    private static readonly Regex OnAttr = new(@"\bon[a-zA-Z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string FilePath => Path.Combine(WebPaths.DataDir, "brand-logo");

    public event Action? Changed;

    public bool HasCustom(WebStore store) => Meta(store) is not null && File.Exists(FilePath);

    /// <summary>Относительный src (как WebPaths.Asset) — сработает и за префиксом при &lt;base href&gt;.</summary>
    public string Src(WebStore store)
    {
        if (Meta(store) is { } m && File.Exists(FilePath))
            return "brand/logo?v=" + m.Version;
        return WebPaths.Asset("img/mk-mascot.png");
    }

    public (string ContentType, string Version)? Meta(WebStore store)
    {
        var raw = store.GetSetting(MetaKey);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var i = raw.IndexOf('|');
        if (i <= 0 || i >= raw.Length - 1) return null;
        var type = raw[..i];
        var ver = raw[(i + 1)..];
        if (type is not ("image/png" or "image/jpeg" or "image/svg+xml") || ver.Length == 0) return null;
        return (type, ver);
    }

    public string Save(WebStore store, AuditLog audit, string who, byte[] bytes)
    {
        if (bytes.Length == 0) return "Пустой файл.";
        if (bytes.Length > MaxBytes) return "Больше 512 КБ.";
        if (Detect(bytes) is not { } type) return "Нужен PNG, JPEG или SVG.";
        if (type == "image/svg+xml" && !SvgOk(bytes)) return "В SVG нельзя script и обработчики.";
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, FilePath, overwrite: true);
        var ver = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        store.PutSetting(MetaKey, type + "|" + ver);
        audit.Write(who, "настройки: логотип", "заменён (" + Short(type) + ")");
        Changed?.Invoke();
        return "Логотип обновлён.";
    }

    public string Clear(WebStore store, AuditLog audit, string who)
    {
        if (!HasCustom(store)) return "Уже стандартный.";
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { /* оставляем meta — HasCustom всё равно false без файла */ }
        store.PutSetting(MetaKey, "");
        audit.Write(who, "настройки: логотип", "стандартный");
        Changed?.Invoke();
        return "Вернули стандартный.";
    }

    public static void Map(WebApplication app)
    {
        // без входа: нужен на /login
        app.MapGet("/brand/logo", (HttpContext ctx, WebStore store, BrandLogo logo) =>
        {
            if (logo.Meta(store) is not { } m || !File.Exists(FilePath))
                return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            if (m.ContentType == "image/svg+xml")
                ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; sandbox";
            return Results.File(FilePath, m.ContentType);
        }).AllowAnonymous();
    }

    private static string Short(string type) => type switch
    {
        "image/png" => "PNG",
        "image/jpeg" => "JPEG",
        "image/svg+xml" => "SVG",
        _ => type
    };

    private static string? Detect(byte[] b)
    {
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
            return "image/png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return "image/jpeg";
        var t = Encoding.UTF8.GetString(b).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if ((t.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            && t.Contains("<svg", StringComparison.OrdinalIgnoreCase))
            return "image/svg+xml";
        return null;
    }

    private static bool SvgOk(byte[] b)
    {
        // белый подход там, где можно: логотипу не нужны DTD/сущности, скрипты, внешние ссылки и вложенный HTML
        var t = Encoding.UTF8.GetString(b);
        if (OnAttr.IsMatch(t)) return false;
        if (SvgBad.IsMatch(t)) return false;
        // ссылки — только на свои элементы (#id) или встроенную картинку PNG/JPEG
        foreach (Match m in SvgHref.Matches(t))
        {
            var v = m.Groups["v"].Value.Trim();
            if (v.StartsWith('#')) continue;
            if (Regex.IsMatch(v, @"^data:image/(png|jpeg);base64,[A-Za-z0-9+/=\s]*$", RegexOptions.IgnoreCase)) continue;
            return false;
        }
        return true;
    }

    // <!DOCTYPE/<!ENTITY, числовые сущности (&#…; — обход «javascript:»), любые *script, foreignObject, внедрение HTML
    private static readonly Regex SvgBad = new(
        @"<!DOCTYPE|<!ENTITY|&#|foreignObject|<\s*(?:[\w-]+:)?(?:\w*script|iframe|embed|object|html|body|meta|link|base|animate|set|handler|listener)\b|javascript|vbscript|url\s*\(\s*['""]?\s*(?!#)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SvgHref = new(
        @"(?:^|[\s""'])(?:[\w-]+:)?href\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
