using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using LinuxOps.Services.Projects;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Чтение GitLab (вкладка «Проекты» настольной) на заглушке сервера: страницы, пути, отказы, перенаправления.</summary>
public class GitLabClientTests
{
    /// <summary>Заглушка: ответ по «пути с параметрами», как он пришёл по сети.</summary>
    private sealed class Stub : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Url { get; }
        public ConcurrentQueue<(string Path, string? Auth)> Seen { get; } = new();

        public Stub(Func<string, (int Code, string Body, (string, string)[] Headers)> reply)
        {
            for (var port = Random.Shared.Next(20000, 60000); ; port++)
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add(Url = $"http://localhost:{port}/");
                try { _listener.Start(); break; }
                catch (HttpListenerException) { _listener = new HttpListener(); }
            }
            Url = Url.TrimEnd('/');
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _listener.GetContextAsync(); } catch { return; }
                    Seen.Enqueue((c.Request.RawUrl!, c.Request.Headers["Authorization"]));
                    var (code, body, headers) = reply(c.Request.RawUrl!);
                    c.Response.StatusCode = code;
                    foreach (var (k, v) in headers) c.Response.AddHeader(k, v);
                    c.Response.Close(Encoding.UTF8.GetBytes(body), false);
                }
            });
        }

        public void Dispose() => _listener.Close();
    }

    private static (int, string, (string, string)[]) Ok(string body, params (string, string)[] headers) => (200, body, headers);
    private static (int, string, (string, string)[]) Code(int code, string body = "{}", params (string, string)[] headers) => (code, body, headers);

    [Theory]
    [InlineData("git.example.ru", "https://git.example.ru")]
    [InlineData(" https://Git.Example.ru/ ", "https://git.example.ru")]
    [InlineData("http://git.local:8080/gitlab/", "http://git.local:8080/gitlab")]
    [InlineData("https://git.example.ru/api/v4", "https://git.example.ru")]
    public void Normalize_Accepts(string input, string expected)
    {
        Assert.Null(GitLabClient.Normalize(input, out var server));
        Assert.Equal(expected, server);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://git.example.ru")]
    [InlineData("https://user:pass@git.example.ru")]
    [InlineData("https://")]
    public void Normalize_Rejects(string input) => Assert.NotNull(GitLabClient.Normalize(input, out _));

    [Fact]
    public async Task ListRepos_ReadsAllPages_AndNeverOpensForeignLink()
    {
        // Link указывает на внешний адрес сервера — берём из него только номер страницы
        using var s = new Stub(p => p.Contains("&page=2")
            ? Ok("""[{"path_with_namespace":"a/b/two","visibility":"public","default_branch":"main"},{"path_with_namespace":"a/one","visibility":"private"}]""")
            : Ok("""[{"path_with_namespace":"a/one","visibility":"private","default_branch":"master","last_activity_at":"2026-12-01T10:00:00Z"}]""",
                ("Link", "<https://outside.invalid/api/v4/projects?page=2&per_page=100>; rel=\"next\", <https://outside.invalid/api/v4/projects?page=1>; rel=\"first\"")));
        var (repos, truncated) = await new GitLabClient(s.Url, "t", false).ListRepos(default);
        Assert.False(truncated);
        Assert.Equal(["a/one", "a/b/two"], repos.Select(r => r.FullName));
        Assert.True(repos[0].Private);
        Assert.False(repos[1].Private);
        Assert.Equal(s.Url, repos[0].Server);
        Assert.All(s.Seen, x => Assert.Equal("Bearer t", x.Auth));
        Assert.DoesNotContain(s.Seen, x => x.Path.Contains("membership"));
    }

    [Fact]
    public async Task Tree_FollowsKeysetToken_AndSkipsFolders()
    {
        using var s = new Stub(p => p.Contains("page_token=abc")
            ? Ok("""[{"type":"blob","path":"src/App.csproj"}]""")
            : Ok("""[{"type":"tree","path":"src"},{"type":"blob","path":"Dockerfile"}]""", ("Link", "<http://x/api/v4/t?page_token=abc&pagination=keyset>; rel=\"next\"")));
        var (files, truncated) = await new GitLabClient(s.Url, "t", false).Tree("a/b/c", "main", default);
        Assert.False(truncated);
        Assert.Equal(["Dockerfile", "src/App.csproj"], files);
    }

    [Fact]
    public async Task File_KeepsSlashesEncoded()
    {
        using var s = new Stub(_ => Ok("text"));
        Assert.Equal("text", await new GitLabClient(s.Url + "/gitlab", "t", false).File("a/b/c", "feature/x", "src/Мой проект/App.csproj", default));
        Assert.StartsWith("/gitlab/api/v4/projects/a%2Fb%2Fc/repository/files/src%2F%D0%9C", s.Seen.Single().Path);
        Assert.EndsWith("%2FApp.csproj/raw?ref=feature%2Fx", s.Seen.Single().Path);
    }

    [Fact]
    public async Task Redirect_ToOtherServer_IsRefused_WithoutSendingToken()
    {
        using var other = new Stub(_ => Ok("[]"));
        using var s = new Stub(_ => Code(302, "", ("Location", other.Url + "/api/v4/projects")));
        var ex = await Assert.ThrowsAsync<RepoException>(() => new GitLabClient(s.Url, "t", false).ListRepos(default));
        Assert.Contains(other.Url, ex.Message);
        Assert.Empty(other.Seen);
    }

    [Fact]
    public async Task Redirect_ToMovedProject_IsFollowed()
    {
        using var s = new Stub(p => p.EndsWith("/projects/7") ? Ok("""{"path_with_namespace":"a/new","default_branch":"main"}""")
            : Code(301, "", ("Location", "/api/v4/projects/7")));
        Assert.Equal("a/new", (await new GitLabClient(s.Url, "t", false).GetRepo("a/old", default)).FullName);
    }

    [Theory]
    [InlineData(401, "{}", "не принял токен")]
    [InlineData(403, "{\"error\":\"insufficient_scope\"}", "read_api")]
    [InlineData(403, "{}", "Reporter")]
    [InlineData(404, "{}", "не найдено")]
    [InlineData(502, "<html>", "HTTP 502")]
    [InlineData(200, "<html>вход</html>", "не GitLab")]
    [InlineData(200, "{\"default_branch\":null}", "нет основной ветки")]
    [InlineData(200, "{\"default_branch\":\"main\",\"empty_repo\":true}", "проект пуст")]
    public async Task Failures_AreExplained(int code, string body, string expected)
    {
        using var s = new Stub(_ => Code(code, body));
        var ex = await Assert.ThrowsAsync<RepoException>(() => new GitLabClient(s.Url, "t", false).GetRepo("a/b", default));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task RateLimit_WaitsAndRetries()
    {
        var n = 0;
        using var s = new Stub(_ => Interlocked.Increment(ref n) == 1 ? Code(429, "", ("Retry-After", "1")) : Ok("[]"));
        Assert.Empty((await new GitLabClient(s.Url, "t", false).ListRepos(default)).Repos);
        Assert.Equal(2, n);
    }

    [Fact]
    public void Keys_DifferByServer_AndOldConfigsStayGitHub()
    {
        var old = JsonSerializer.Deserialize<ProjectConfig>("""{"Repo":"a/b"}""")!;
        Assert.Equal("a/b", old.Key);
        Assert.Equal("GitHub", old.SourceName);
        var gl = new ProjectConfig { Repo = "a/b", Source = RepoSources.GitLab, Server = "https://git.example.ru" };
        Assert.Equal("gitlab:git.example.ru/a/b", gl.Key);
        Assert.Equal(gl.Key, new RepoInfo("a/b", true, "", "main", null, gl.Source, gl.Server).Key);
    }
}
