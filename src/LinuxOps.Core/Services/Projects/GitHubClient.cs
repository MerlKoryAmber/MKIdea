using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LinuxOps.Services.Projects;

/// <summary>Репозиторий из списка доступных: «владелец/имя», закрытый ли, основной язык, основная ветка.</summary>
public sealed record GitHubRepo(string FullName, bool Private, string Language, string DefaultBranch, DateTime? PushedAt);

/// <summary>
/// Чтение GitHub REST API: список доступных репозиториев, дерево основной ветки, содержимое файлов. Только чтение,
/// в репозиториях ничего не меняется. Токен — из ⚙ Настроек (DPAPI) или переменной LINUXOPS_GITHUB_TOKEN; запросы — через
/// системный прокси ПК, как сверка CVE.
/// </summary>
public sealed class GitHubClient
{
    public const string TokenEnv = "LINUXOPS_GITHUB_TOKEN";
    private const string Api = "https://api.github.com/";

    private static readonly HttpClient Http = CreateHttp();
    private readonly string _token;

    public GitHubClient(string token) => _token = token.Trim();

    /// <summary>Токен из настроек, иначе из переменной окружения. Пусто — не задан.</summary>
    public static string ConfiguredToken()
    {
        var t = DefaultsStore.GitHubToken;
        if (t.Length > 0) return t;
        return Environment.GetEnvironmentVariable(TokenEnv)?.Trim() ?? "";
    }

    public static GitHubClient? FromSettings() => ConfiguredToken() is { Length: > 0 } t ? new GitHubClient(t) : null;

    private static HttpClient CreateHttp()
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = OutProxy.Dynamic,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(60), BaseAddress = new Uri(Api) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LinuxOps-Projects/1.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return c;
    }

    private async Task<HttpResponseMessage> Send(string path, CancellationToken ct, string? accept = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (accept is not null) { req.Headers.Accept.Clear(); req.Headers.Accept.ParseAdd(accept); }
        var resp = await Http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return resp;
        var code = (int)resp.StatusCode;
        var text = "";
        try { text = await resp.Content.ReadAsStringAsync(ct); } catch { /* тело ошибки не обязательно */ }
        resp.Dispose();
        throw new GitHubException(code, code switch
        {
            401 => "GitHub не принял токен (просрочен или отозван) — задайте новый в ⚙ Настройках",
            403 when text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) => "GitHub: исчерпан лимит запросов, повторите через час",
            403 => "GitHub: нет доступа (у токена нет права на чтение этого репозитория)",
            404 => "GitHub: не найдено (нет репозитория или нет доступа к нему)",
            _ => $"GitHub ответил HTTP {code}"
        });
    }

    private async Task<JsonDocument> GetJson(string path, CancellationToken ct)
    {
        using var resp = await Send(path, ct);
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(s, cancellationToken: ct);
    }

    /// <summary>Кто вошёл и какие права у токена (для «Проверить доступ»).</summary>
    public async Task<string> WhoAmI(CancellationToken ct)
    {
        using var resp = await Send("user", ct);
        var scopes = resp.Headers.TryGetValues("X-OAuth-Scopes", out var v) ? string.Join(",", v).Trim() : "";
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
        var login = doc.RootElement.TryGetProperty("login", out var l) ? l.GetString() ?? "" : "";
        var rights = scopes.Length > 0 ? $"права токена: {scopes}" : "токен с точечными правами (fine-grained)";
        return $"вход GitHub: {login}, {rights}";
    }

    /// <summary>Все репозитории, к которым есть доступ: свои, где соавтор, и организаций.</summary>
    public async Task<List<GitHubRepo>> ListRepos(CancellationToken ct)
    {
        var list = new List<GitHubRepo>();
        for (var page = 1; page <= 20; page++)
        {
            using var doc = await GetJson($"user/repos?per_page=100&page={page}&affiliation=owner,collaborator,organization_member&sort=pushed", ct);
            var n = 0;
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                n++;
                list.Add(new GitHubRepo(
                    S(r, "full_name"),
                    r.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True,
                    S(r, "language"),
                    S(r, "default_branch"),
                    DateTime.TryParse(S(r, "pushed_at"), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) ? d : null));
            }
            if (n < 100) break;
        }
        return list;
    }

    public async Task<GitHubRepo> GetRepo(string fullName, CancellationToken ct)
    {
        using var doc = await GetJson("repos/" + fullName, ct);
        var r = doc.RootElement;
        return new GitHubRepo(S(r, "full_name"), r.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True,
            S(r, "language"), S(r, "default_branch"), null);
    }

    /// <summary>Последний коммит ветки: короткий хэш и дата.</summary>
    public async Task<(string Sha, DateTime? Date)> BranchHead(string fullName, string branch, CancellationToken ct)
    {
        using var doc = await GetJson($"repos/{fullName}/commits/{Uri.EscapeDataString(branch)}", ct);
        var r = doc.RootElement;
        var sha = S(r, "sha");
        DateTime? date = null;
        if (r.TryGetProperty("commit", out var c) && c.TryGetProperty("committer", out var cm)
            && DateTime.TryParse(S(cm, "date"), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var d)) date = d;
        return (sha.Length > 7 ? sha[..7] : sha, date);
    }

    /// <summary>Пути всех файлов ветки. Truncated — GitHub отдал не всё дерево (очень большой репозиторий).</summary>
    public async Task<(List<string> Files, bool Truncated)> Tree(string fullName, string branch, CancellationToken ct)
    {
        using var doc = await GetJson($"repos/{fullName}/git/trees/{Uri.EscapeDataString(branch)}?recursive=1", ct);
        var root = doc.RootElement;
        var files = new List<string>();
        if (root.TryGetProperty("tree", out var tree))
            foreach (var e in tree.EnumerateArray())
                if (S(e, "type") == "blob") files.Add(S(e, "path"));
        var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
        return (files, truncated);
    }

    /// <summary>Содержимое файла ветки как текст.</summary>
    public async Task<string> File(string fullName, string branch, string path, CancellationToken ct)
    {
        var p = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        using var resp = await Send($"repos/{fullName}/contents/{p}?ref={Uri.EscapeDataString(branch)}", ct, "application/vnd.github.raw+json");
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string S(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

public sealed class GitHubException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
