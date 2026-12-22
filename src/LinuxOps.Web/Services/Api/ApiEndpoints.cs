using System.Collections.Concurrent;
using System.Text.Json;
using LinuxOps.Services.Projects;
using LinuxOps.Web.Services.Auth;

namespace LinuxOps.Web.Services.Api;

/// <summary>
/// REST API для внешних сервисов (Ф8): список действий, хосты учётки, запуск задания и его результат.
/// С правом «API: читать отчёты проектов» — сохранённые отчёты вкладки Projects (0.7.44), проверку они не запускают.
/// Действия — только чтение; с правом «API: ставить обновления» — ещё установка обновлений (0.7.42). Вход — `Authorization: Bearer lo_…` сервисной учётки; cookie не принимаются.
/// Ошибки — {"error":{"code","message"}}. Описание — /api/v1/openapi.json.
/// </summary>
public static class ApiEndpoints
{
    private sealed record Caller(ApiClient Client, UserInfo User, string Ip)
    {
        public string Who => $"api:{Client.Name} ({Ip})";
    }

    public sealed record JobRequest(string? Action, List<string>? Hosts, Dictionary<string, string>? Params, bool Apply = false);

    // отказы в аудит — не чаще раза в минуту на ключ (адрес или учётку): перебор токенов не засорит журнал
    private static readonly ConcurrentDictionary<string, DateTime> DenyLogged = new();
    private const int DenyLoggedMax = 10_000;

    private static bool ShouldLogDeny(string key)
    {
        var now = DateTime.UtcNow;
        if (DenyLogged.TryGetValue(key, out var last) && now - last <= TimeSpan.FromMinutes(1)) return false;
        if (DenyLogged.Count >= DenyLoggedMax)
            foreach (var kv in DenyLogged)
                if (now - kv.Value > TimeSpan.FromMinutes(1)) DenyLogged.TryRemove(kv.Key, out _);
        // и после чистки полно (идёт перебор с тысяч адресов) — пишем, но не запоминаем: журнал важнее памяти
        if (DenyLogged.Count < DenyLoggedMax) DenyLogged[key] = now;
        return true;
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = new { code, message } }, ApiJob.Json, statusCode: status);

    /// <summary>Учётка по токену. null — ответ с ошибкой уже готов.</summary>
    private static (Caller? Caller, IResult? Fail) Authenticate(HttpContext ctx, WebStore store, AuditLog audit)
    {
        var ip = AuthEndpoints.ClientIp(ctx);
        var h = ctx.Request.Headers.Authorization.ToString();
        var token = h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim() : "";
        var client = token.StartsWith(ApiClient.Prefix) ? store.FindApiClient(token) : null;
        if (client is null || !client.Enabled)
        {
            if (ShouldLogDeny("ip:" + ip))
                audit.Write($"api ({ip})", "API: отказ", client is null ? (token.Length == 0 ? "нет токена" : "неверный токен") : $"учётка {client.Name} выключена");
            return (null, Error(401, "unauthorized", "Нужен действующий токен: Authorization: Bearer lo_…"));
        }
        var user = UserInfo.Build(client.Name, client.Name, UserKind.Api, new List<string>(), store.LoadRoles(), store.LoadAssignments());
        if (user.Grants.Count == 0)
        {
            if (ShouldLogDeny("client:" + client.Name))
                audit.Write($"api:{client.Name} ({ip})", "API: отказ", "у учётки нет назначений");
            return (null, Error(403, "no_access", "У учётки нет назначений в LinuxOps Web."));
        }
        if (client.LastUsed is null || DateTime.UtcNow - client.LastUsed > TimeSpan.FromMinutes(1))
            store.TouchApiClient(client.Name, DateTime.UtcNow);
        return (new Caller(client, user, ip), null);
    }

    public static void MapApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").AllowAnonymous().DisableAntiforgery();

        api.MapGet("/openapi.json", (IWebHostEnvironment env) =>
            Results.File(Path.Combine(env.WebRootPath, "api", "openapi.json"), "application/json"));

        api.MapGet("/actions", (HttpContext ctx, WebStore store, AuditLog audit) =>
        {
            var (c, fail) = Authenticate(ctx, store, audit);
            if (c is null) return fail!;
            return Results.Json(ApiJobs.ActionsFor(c.User).Select(a => new
            {
                id = a.Id, name = a.Name, description = a.Description, distros = a.Distros, timeout_seconds = a.TimeoutSeconds, changes = ApiJobs.IsUpdate(a.Id),
                @params = ApiJobs.ApiParams(a).Select(p => new { name = p.Name, label = p.Label, kind = p.Kind.Length > 0 ? p.Kind : "text", @default = p.Default })
            }), ApiJob.Json);
        });

        api.MapGet("/hosts", (HttpContext ctx, WebStore store, AuditLog audit) =>
        {
            var (c, fail) = Authenticate(ctx, store, audit);
            if (c is null) return fail!;
            var folders = store.LoadFolders();
            return Results.Json(store.LoadHosts().Where(h => !h.IsWindows && !h.IsNetwork && Access.CanOn(c.User, Perm.HostsView, h, folders)).Select(h => new
            {
                id = h.Id, name = h.Config.Title, address = h.Config.Host, port = h.Config.Port,
                folder = FolderPath(h.Config.FolderId, folders),
                can_run = Access.CanOn(c.User, Perm.RunCheck, h, folders),
                can_update = Access.CanOn(c.User, Perm.ApiUpdate, h, folders)
            }), ApiJob.Json);
        });

        api.MapPost("/jobs", async (HttpContext ctx, WebStore store, AuditLog audit, ApiJobs jobs) =>
        {
            var (c, fail) = Authenticate(ctx, store, audit);
            if (c is null) return fail!;
            JobRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<JobRequest>(ApiJob.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { req = null; }
            if (req is null || string.IsNullOrWhiteSpace(req.Action)) return Error(400, "bad_request", "Тело: {\"action\":\"versions-check\",\"hosts\":[\"<id>\"],\"params\":{}}");
            var r = jobs.Start(c.Client, c.User, c.Ip, req.Action, req.Hosts ?? new(), req.Params, req.Apply);
            return r.Job is { } j
                ? Results.Json(View(j, false), ApiJob.Json, statusCode: 202)
                : Error(r.Code, r.Error, r.Message);
        });

        api.MapGet("/jobs", (HttpContext ctx, WebStore store, AuditLog audit) =>
        {
            var (c, fail) = Authenticate(ctx, store, audit);
            if (c is null) return fail!;
            return Results.Json(store.LoadApiJobs(c.Client.Name).Select(j => View(j, false)), ApiJob.Json);
        });

        api.MapGet("/jobs/{id}", (string id, HttpContext ctx, WebStore store, AuditLog audit) =>
        {
            var (c, fail) = Authenticate(ctx, store, audit);
            if (c is null) return fail!;
            var j = store.LoadApiJob(id);
            // чужое задание — «нет такого»
            if (j is null || !string.Equals(j.Client, c.Client.Name, StringComparison.OrdinalIgnoreCase))
                return Error(404, "job_not_found", "Нет такого задания.");
            return Results.Json(View(j, true), ApiJob.Json);
        });

        api.MapGet("/projects", (HttpContext ctx, WebStore store, AuditLog audit, ProjectChecks checks) =>
        {
            var (c, fail) = AuthorizeProjects(ctx, store, audit, "/projects");
            if (c is null) return fail!;
            var list = store.LoadProjects();
            LogProjects(audit, c, "/projects", true, $"проектов: {list.Count}");
            return Results.Json(list.Select(p => ProjectView(p, checks.Error(p.Key), false)), ApiJob.Json);
        });

        // ключ — параметром запроса: в нём есть «/» и «:»
        api.MapGet("/projects/report", (HttpContext ctx, WebStore store, AuditLog audit, ProjectChecks checks) =>
        {
            const string method = "/projects/report";
            var (c, fail) = AuthorizeProjects(ctx, store, audit, method);
            if (c is null) return fail!;
            var key = ctx.Request.Query["key"].ToString().Trim();
            if (key.Length == 0) return Error(400, "bad_request", "Нужен ключ проекта: /projects/report?key=… (key из /projects, с URL-кодированием)");
            if (store.LoadProject(key) is not { } p)
            {
                var shown = new string(key.Take(200).Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
                LogProjects(audit, c, method, false, "нет проекта " + shown);
                return Error(404, "project_not_found", "Нет такого проекта.");
            }
            LogProjects(audit, c, method, true, p.Key);
            return Results.Json(ProjectView(p, checks.Error(p.Key), true), ApiJob.Json);
        });
    }

    // ---------- проекты (0.7.44): только сохранённые отчёты ----------

    /// <summary>Учётка с правом api.projects. Право — до разбора ключа: без него нельзя узнать, есть ли проект.</summary>
    private static (Caller? Caller, IResult? Fail) AuthorizeProjects(HttpContext ctx, WebStore store, AuditLog audit, string method)
    {
        var (c, fail) = Authenticate(ctx, store, audit);
        if (c is null) return (null, fail);
        if (c.User.Can(Perm.ApiProjects)) return (c, null);
        LogProjects(audit, c, method, false, $"нужно {Perm.ApiProjects} на «всё»");
        return (null, Error(403, "forbidden", "Нет права «API: читать отчёты проектов» (назначение на «всё»)."));
    }

    /// <summary>Аудит чтений и отказов — не чаще раза в минуту на учётку и метод; отказ не прячется за недавним чтением.</summary>
    private static void LogProjects(AuditLog audit, Caller c, string method, bool ok, string detail)
    {
        if (ShouldLogDeny($"projects:{(ok ? "read" : "deny")}:{method}:{c.Client.Name}"))
            audit.Write(c.Who, ok ? "API: отчёты проектов" : "API: отказ", $"GET {method}" + (detail.Length > 0 ? " — " + detail : ""));
    }

    /// <summary>
    /// Проект для ответа. Свои объекты, а не модели: счётчики там не сериализуются, а развёртывания наружу не отдаются.
    /// full — ещё файлы, проблемы и пакеты; поля отчёта у непроверенного — null, то есть не выводятся.
    /// </summary>
    internal static object ProjectView(StoredProject p, string lastError, bool full)
    {
        var r = p.Report;
        return new
        {
            key = p.Key,
            source = RepoSources.IsGitLab(p.Config.Source) ? RepoSources.GitLab : RepoSources.GitHub,
            server = p.Config.Server,
            repo = p.Config.Repo,
            has_report = r is not null,
            last_error = lastError,
            branch = r?.Branch, commit = r?.Commit,
            // в отчёте — местное время сервера
            checked_at = r?.CheckedAt.ToUniversalTime(), stale_since = r?.StaleSince?.ToUniversalTime(),
            summary = r?.Summary,
            vuln_packages = r?.VulnPackages, serious_packages = r?.SeriousPackages, outdated_packages = r?.OutdatedPackages, bad_images = r?.BadImages,
            problems_count = r?.Problems.Count,
            files = full ? r?.Files : null,
            problems = full ? r?.Problems : null,
            items = !full ? null : r?.Items.Select(i => new
            {
                eco = i.Eco, name = i.Name, version = i.Version, spec = i.Spec, range = i.Range, direct = i.Direct, dev = i.Dev,
                where = i.Where, from_host = i.FromHost,
                latest = i.Latest, latest_same = i.LatestSame, next_platform = i.NextPlatform,
                fix_to = i.FixTo, severity = i.Severity, state_text = i.StateText, note = i.Note,
                vulns = i.Vulns.Select(v => new
                {
                    id = v.Id, cve = v.Cve, also = v.Also, severity = v.Severity, score = v.Score, kev = v.Kev, serious = v.Serious, @fixed = v.Fixed, summary = v.Summary
                })
            })
        };
    }

    /// <summary>Задание для ответа: со списком результатов или без них.</summary>
    private static ApiJob View(ApiJob j, bool full) => full ? j : new ApiJob
    {
        Id = j.Id, Client = j.Client, Action = j.Action, ActionName = j.ActionName, Apply = j.Apply, Params = j.Params, Hosts = j.Hosts,
        Status = j.Status, Message = j.Message, Started = j.Started, Finished = j.Finished, Results = new()
    };

    private static string FolderPath(string id, IReadOnlyList<LinuxOps.Models.HostFolder> folders)
    {
        var parts = new List<string>();
        for (var f = folders.FirstOrDefault(x => x.Id == id); f is not null; f = folders.FirstOrDefault(x => x.Id == f.ParentId))
            parts.Insert(0, f.Name);
        return string.Join(" / ", parts);
    }
}
