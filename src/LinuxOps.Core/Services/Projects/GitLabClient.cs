using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LinuxOps.Services.Projects;

/// <summary>
/// Чтение GitLab REST API v4 (свой сервер или gitlab.com): список доступных проектов, дерево основной ветки, содержимое
/// файлов. Только чтение, хватает токена с правом read_api. Адрес и токен — из ⚙ Настроек; запросы — через системный прокси
/// ПК с его исключениями. На другой адрес токен не уходит: перенаправления выполняются только в пределах того же сервера.
/// </summary>
public sealed class GitLabClient : IRepoSource
{
    private const int MaxProjectPages = 50;   // 5000 проектов
    private const int MaxTreePages = 300;     // 30 000 файлов и папок
    private const int MaxRedirects = 3;
    private const string NotGitLab = "По этому адресу отвечает не GitLab — проверьте адрес в ⚙ Настройках";
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    private static readonly Lazy<HttpClient> Strict = new(() => CreateHttp(false));
    private static readonly Lazy<HttpClient> AnyCert = new(() => CreateHttp(true));

    private readonly string _token;
    private readonly HttpClient _http;

    /// <param name="server">Адрес после <see cref="Normalize"/>.</param>
    public GitLabClient(string server, string token, bool ignoreCert)
    {
        Server = server;
        _token = token.Trim();
        _http = (ignoreCert ? AnyCert : Strict).Value;
    }

    public string Name => "GitLab";
    /// <summary>«https://git.example.ru», без «/» в конце.</summary>
    public string Server { get; }

    public static GitLabClient? FromSettings()
    {
        var (url, token, ignoreCert) = DefaultsStore.GitLab;
        return url.Length > 0 && token.Length > 0 ? new GitLabClient(url, token, ignoreCert) : null;
    }

    /// <summary>Приводит введённый адрес к «https://сервер[:порт][/папка]». Возвращает текст ошибки или null.</summary>
    public static string? Normalize(string input, out string server)
    {
        server = "";
        var s = input.Trim();
        if (s.Length == 0) return "Укажите адрес GitLab, например https://git.example.ru";
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Host.Length == 0) return "Адрес GitLab не разобран — пример: https://git.example.ru";
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return "Адрес GitLab должен начинаться с https:// или http://";
        if (u.UserInfo.Length > 0) return "Логин и пароль в адресе не нужны — вход по токену.";
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api/v4", StringComparison.OrdinalIgnoreCase)) path = path[..^7];
        server = $"{u.Scheme}://{u.Authority}{path}";
        return null;
    }

    private static HttpClient CreateHttp(bool ignoreCert)
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = OutProxy.Dynamic,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false
        };
        if (ignoreCert) h.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LinuxOps-Projects/1.0");
        return c;
    }

    private async Task<HttpResponseMessage> Send(string path, CancellationToken ct)
    {
        var uri = new Uri(Server + "/api/v4/" + path);
        int redirects = 0, waits = 0;
        while (true)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (_token.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode) return resp;
            var code = (int)resp.StatusCode;

            if (code is 301 or 302 or 307 or 308 && resp.Headers.Location is { } to)
            {
                resp.Dispose();
                var next = new Uri(uri, to);
                var same = next.Scheme == uri.Scheme && next.Authority == uri.Authority;
                if (same && next.AbsolutePath.Contains("/api/v4/", StringComparison.Ordinal) && redirects++ < MaxRedirects)
                {
                    uri = next;
                    continue;
                }
                throw new RepoException(code, same ? NotGitLab
                    : $"GitLab: сервер перенаправляет на {next.GetLeftPart(UriPartial.Authority)} — укажите этот адрес в ⚙ Настройках");
            }
            if (code == 429 && waits < 3 && (resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10)) is var wait && wait <= MaxWait)
            {
                waits++;
                resp.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }

            var text = "";
            try { text = await resp.Content.ReadAsStringAsync(ct); } catch (HttpRequestException) { /* тело ошибки не обязательно */ }
            resp.Dispose();
            throw new RepoException(code, code switch
            {
                401 => "GitLab не принял токен (просрочен, отозван или от другого сервера) — задайте новый в ⚙ Настройках",
                403 when text.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase) => "GitLab: у токена нет права read_api",
                403 => "GitLab: нет доступа (для чтения файлов закрытого проекта нужна роль не ниже Reporter)",
                404 => "GitLab: не найдено (нет проекта, нет доступа к нему или по этому адресу не GitLab)",
                429 => "GitLab: исчерпан лимит запросов, повторите позже",
                _ => $"GitLab ответил HTTP {code}"
            });
        }
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct);
        }
        catch (JsonException) { throw new RepoException((int)resp.StatusCode, NotGitLab); }
    }

    private async Task<JsonDocument> GetJson(string path, CancellationToken ct)
    {
        using var resp = await Send(path, ct);
        return await Json(resp, ct);
    }

    /// <summary>Все страницы списка. false — остановились на пределе, есть ещё.</summary>
    private async Task<bool> Pages(string path, int maxPages, Action<JsonElement> item, CancellationToken ct)
    {
        var next = "";
        for (var n = 0; n < maxPages; n++)
        {
            using var resp = await Send(path + next, ct);
            using var doc = await Json(resp, ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new RepoException((int)resp.StatusCode, NotGitLab);
            foreach (var e in doc.RootElement.EnumerateArray()) item(e);
            next = NextPage(resp);
            if (next.Length == 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Параметр следующей страницы из заголовков. Саму ссылку из Link не открываем: в ней внешний адрес сервера (external_url),
    /// он может отличаться от заданного.
    /// </summary>
    private static string NextPage(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("Link", out var links))
            foreach (var link in string.Join(",", links).Split(','))
            {
                if (!link.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)) continue;
                int q = link.IndexOf('?'), end = link.IndexOf('>');
                if (q < 0 || end < q) continue;
                var args = link[(q + 1)..end].Split('&');
                foreach (var name in new[] { "page_token=", "page=" })
                    if (args.FirstOrDefault(x => x.StartsWith(name, StringComparison.Ordinal) && x.Length > name.Length) is { } arg) return "&" + arg;
            }
        return resp.Headers.TryGetValues("X-Next-Page", out var v) && int.TryParse(v.FirstOrDefault(), out var page) ? $"&page={page}" : "";
    }

    public async Task<string> WhoAmI(CancellationToken ct)
    {
        string login;
        using (var doc = await GetJson("user", ct)) login = S(doc.RootElement, "username");
        if (login.Length == 0) throw new RepoException(200, NotGitLab);
        var parts = new List<string> { "вход GitLab: " + login };
        try
        {
            using var doc = await GetJson("personal_access_tokens/self", ct);
            var r = doc.RootElement;
            if (r.TryGetProperty("scopes", out var sc) && sc.ValueKind == JsonValueKind.Array)
                parts.Add("права токена: " + string.Join(", ", sc.EnumerateArray().Select(x => x.ToString())));
            if (DateTime.TryParse(S(r, "expires_at"), CultureInfo.InvariantCulture, out var until))
                parts.Add($"действует до {until:dd.MM.yyyy}");
        }
        catch (RepoException) { /* старый GitLab не рассказывает о токене — не обязательно */ }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Свой сервер — все проекты, которые видит токен (в том числе внутренние, где пользователь не участник);
    /// gitlab.com — только те, где он участник: открытых там миллионы. Архивные не показываются.
    /// </summary>
    public async Task<(List<RepoInfo> Repos, bool Truncated)> ListRepos(CancellationToken ct)
    {
        var cloud = new Uri(Server).Host is "gitlab.com" or "www.gitlab.com";
        var list = new List<RepoInfo>();
        var all = await Pages("projects?per_page=100&archived=false&order_by=id&sort=desc" + (cloud ? "&membership=true" : ""), MaxProjectPages,
            r => { if (S(r, "path_with_namespace").Length > 0) list.Add(Info(r)); }, ct);
        // пока читали, могли создать проект — страницы сдвинутся, и один проект придёт дважды
        return (list.DistinctBy(r => r.FullName).ToList(), !all);
    }

    public async Task<RepoInfo> GetRepo(string fullName, CancellationToken ct)
    {
        using var doc = await GetJson(Project(fullName), ct);
        if (doc.RootElement.TryGetProperty("empty_repo", out var empty) && empty.ValueKind == JsonValueKind.True)
            throw new RepoException(200, "GitLab: проект пуст — в нём нет ни одного файла");
        var info = Info(doc.RootElement);
        return info.DefaultBranch.Length > 0 ? info
            : throw new RepoException(200, "GitLab: нет основной ветки — проект пуст или нет права читать код (нужна роль не ниже Reporter)");
    }

    private RepoInfo Info(JsonElement r) => new(S(r, "path_with_namespace"), S(r, "visibility") != "public", "", S(r, "default_branch"),
        Date(r, "last_activity_at"), RepoSources.GitLab, Server);

    public async Task<(string Sha, DateTime? Date)> BranchHead(string fullName, string branch, CancellationToken ct)
    {
        using var doc = await GetJson($"{Project(fullName)}/repository/commits/{Uri.EscapeDataString(branch)}", ct);
        var sha = S(doc.RootElement, "id");
        return (sha.Length > 7 ? sha[..7] : sha, Date(doc.RootElement, "committed_date"));
    }

    public async Task<(List<string> Files, bool Truncated)> Tree(string fullName, string branch, CancellationToken ct)
    {
        var files = new List<string>();
        var all = await Pages($"{Project(fullName)}/repository/tree?ref={Uri.EscapeDataString(branch)}&recursive=true&per_page=100&pagination=keyset",
            MaxTreePages, e => { if (S(e, "type") == "blob") files.Add(S(e, "path")); }, ct);
        return (files, !all);
    }

    public async Task<string> File(string fullName, string branch, string path, CancellationToken ct)
    {
        using var resp = await Send($"{Project(fullName)}/repository/files/{Uri.EscapeDataString(path)}/raw?ref={Uri.EscapeDataString(branch)}", ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string Project(string fullName) => "projects/" + Uri.EscapeDataString(fullName);

    private static DateTime? Date(JsonElement e, string name) =>
        DateTime.TryParse(S(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    private static string S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
