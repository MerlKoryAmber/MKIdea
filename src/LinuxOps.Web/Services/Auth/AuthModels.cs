namespace LinuxOps.Web.Services.Auth;

/// <summary>
/// Права (как в vSphere): роль — набор прав; назначение — «кто (группа или человек AD) → роль → объект (всё, папка, хост)».
/// Назначение на папку действует на её хосты и вложенные папки. Глобальные права (настройки, аудит, vCenter) — только от назначения на «всё».
/// </summary>
public static class Perm
{
    public const string HostsView = "hosts.view";     // видеть хосты и детали
    public const string FleetView = "fleet.view";     // вкладка «Уязвимости»: версии ПО и CVE по своим хостам
    public const string FleetAccept = "fleet.accept"; // Vulnerabilities: отметка «Не касается нас» с причиной (принять риск)
    public const string RunCheck = "run.check";       // опрос и Dry-run (только чтение на хостах)
    public const string RunApply = "run.apply";       // «Применить», «Обновить отмеченное», «Добавить пользователя»
    public const string ApiUpdate = "api.update";     // API: учётка сервиса ставит обновления (людям ничего не даёт — у них RunApply)
    public const string ApiProjects = "api.projects"; // API: учётка сервиса читает отчёты проектов (людям ничего не даёт — у них Projects)
    public const string Actions = "actions.view";     // вкладка Actions: каталог, план, запуск (запуск ещё ограничивают RunCheck/RunApply)
    public const string History = "history.view";     // вкладка History: запуски по своим хостам
    public const string Reports = "reports.view";     // вкладка Reports: сводки по своим хостам
    public const string Projects = "projects.view";   // вкладка Projects: проекты GitHub/GitLab по общим токенам
    public const string HostsEdit = "hosts.edit";     // Inventory: хосты, папки, секреты (полный — только админ)
    public const string InvHosts = "inv.hosts";       // Inventory в папке: создавать и править хосты, задавать учётку
    public const string InvFolders = "inv.folders";   // Inventory в папке: подпапки — создать, переименовать, удалить
    public const string Terminal = "ssh.terminal";    // терминал SSH под учёткой хоста (обычно — полный доступ к хосту)
    public const string Rdp = "rdp";                  // RDP: пускает к машине, вход — своей доменной учёткой
    public const string RdpPoolAdmin = "rdp.pool.admin"; // пул админов: доменная учётка, пароль на один сеанс
    public const string RdpPoolUser = "rdp.pool.user";   // пул пользователей RDP: пароль меняется по сроку
    public const string FilesRead = "files.read";     // файлы: смотреть и скачивать
    public const string FilesWrite = "files.write";   // файлы: загружать, удалять, переименовывать
    public const string AuditView = "audit.view";     // журнал аудита и записи сеансов
    public const string Settings = "settings";        // настройки: вход, роли, назначения
    public const string Vcenter = "vcenter";          // vCenter и PowerShell — только встроенная «Админ»
    public const string SessionsWatch = "sessions.watch"; // смотреть чужой идущий сеанс вживую (только просмотр)
    public const string SessionsClose = "sessions.close"; // закрыть чужой идущий сеанс
    public const string Browser = "browser";              // браузер: веб-страницы из белого списка; к хостам не привязан — действует из любого назначения
    public const string MailSearch = "mail.search";       // вкладка Mail: искать письма во всех ящиках, список и отчёт — без текста писем
    public const string MailRead = "mail.read";           // Mail: читать текст писем, смотреть и скачивать вложения
    public const string MailDelete = "mail.delete";       // Mail: удалять письма и вложения
    public const string NetConfig = "net.config";         // конфиги сетевых устройств: смотреть, сравнивать, скачивать, снимать (по папкам/хостам)

    public static readonly (string Id, string Text)[] All =
    {
        (HostsView, "Видеть хосты и детали"),
        (FleetView, "Vulnerabilities: версии ПО и CVE по своим хостам"),
        (FleetAccept, "Vulnerabilities: отмечать «Не касается нас» (принять риск, с причиной)"),
        (RunCheck, "Опрос и Dry-run (только чтение на хостах)"),
        (RunApply, "Применять: изменения на хостах, обновления, пользователи"),
        (ApiUpdate, "API: ставить обновления — все или выбранные пакеты (только для сервисов API)"),
        (ApiProjects, "API: читать отчёты проектов (только для сервисов API)"),
        (Actions, "Вкладка Actions: каталог, план, запуск"),
        (History, "Вкладка History: запуски по своим хостам"),
        (Reports, "Вкладка Reports: сводки по своим хостам"),
        (Projects, "Вкладка Projects: все проекты GitHub и GitLab, их уязвимости и развёртывания (только назначение на «всё»)"),
        (HostsEdit, "Inventory: хосты, папки, пароли и ключи (только встроенная «Админ»)"),
        (InvHosts, "Inventory: хосты (в папке — создавать и править, задавать учётку)"),
        (InvFolders, "Inventory: папки (подпапки — создать, переименовать, удалить)"),
        (Terminal, "Терминал SSH (под учёткой хоста — обычно полный доступ)"),
        (Rdp, "RDP (вход своей доменной учёткой)"),
        (RdpPoolAdmin, "RDP: пул админов (доменная учётка, пароль на один сеанс)"),
        (RdpPoolUser, "RDP: пул пользователей (доменная учётка, пароль по сроку)"),
        (FilesRead, "Файлы: смотреть и скачивать"),
        (FilesWrite, "Файлы: загружать, удалять, переименовывать"),
        (NetConfig, "Конфиги сетевых устройств: смотреть, сравнивать, скачивать, снимать"),
        (MailSearch, "Mail: искать письма в ящиках Exchange — список и отчёт, без текста писем (только назначение на «всё»)"),
        (MailRead, "Mail: читать текст писем, смотреть и скачивать вложения (вместе с «искать»)"),
        (MailDelete, "Mail: удалять письма и вложения (вместе с «искать»)"),
        (AuditView, "Журнал аудита и записи сеансов (только назначение на «всё»)"),
        (Settings, "Настройки: вход, роли, назначения (только назначение на «всё»)"),
        (SessionsWatch, "Сеансы: смотреть идущие вживую (только назначение на «всё»)"),
        (SessionsClose, "Сеансы: закрывать идущие (только назначение на «всё»)"),
        (Browser, "Браузер: веб-страницы из белого списка (к хостам не привязан, действует из любого назначения)"),
        (Vcenter, "vCenter и PowerShell (только встроенная «Админ»)")
    };

    /// <summary>Действуют только из назначения на «всё»: у них нет объекта.</summary>
    public static readonly HashSet<string> Global = new() { AuditView, Settings, Vcenter, HostsEdit, SessionsWatch, SessionsClose, Projects, ApiProjects, MailSearch, MailRead, MailDelete };

    /// <summary>В своих ролях не выдаются.</summary>
    /// Inventory полный и vCenter — только админы (владелец, 22.11.2026).
    public static readonly HashSet<string> AdminOnly = new() { Vcenter, HostsEdit };

    /// <summary>
    /// В своих ролях есть, но назначить роль с ними может только админ (не владелец «Настроек»).
    /// Иначе «Настройки» → роль с inv.* → себе заведение хостов, а с mail.* — чужую почту.
    /// </summary>
    public static readonly HashSet<string> AdminOnlyGrant = new() { InvHosts, InvFolders, MailSearch, MailRead, MailDelete };

    /// <summary>Пояснение к праву — подсказкой в редакторе роли; пусто — хватает названия.</summary>
    public static string Note(string id) => id == ApiProjects
        ? "Действует только из назначения на «всё». Открывает отчёты всех проектов GitHub и GitLab; в них могут быть имена хостов и контейнеров, где проект развёрнут."
        : id == MailSearch ? "Видны отправитель, получатели, тема, дата и имена вложений во всех ящиках, доступных учётке поиска. Искать можно и по словам в тексте."
        : id is MailRead or MailDelete ? "Действует вместе с «Mail: искать письма». Каждое действие пишется в аудит."
        : "";

    public static string Short(string id) => id switch
    {
        HostsView => "просмотр", FleetView => "уязвимости", FleetAccept => "уязвимости: не касается",RunCheck => "Dry-run", RunApply => "Применить", ApiUpdate => "API: обновления", ApiProjects => "API: проекты",
        Actions => "Actions", History => "History", Reports => "Reports", Projects => "Projects", HostsEdit => "Inventory",
        InvHosts => "Inventory: хосты", InvFolders => "Inventory: папки",
        Terminal => "терминал", Rdp => "RDP", RdpPoolAdmin => "RDP: пул админов", RdpPoolUser => "RDP: пул пользователей",
        FilesRead => "файлы: чтение", FilesWrite => "файлы: запись", NetConfig => "конфиги устройств",
        MailSearch => "почта: поиск", MailRead => "почта: чтение", MailDelete => "почта: удаление",
        AuditView => "аудит", Settings => "настройки", Vcenter => "vCenter",
        SessionsWatch => "сеансы: смотреть", SessionsClose => "сеансы: закрывать", Browser => "браузер", _ => id
    };
}

/// <summary>Роль — только набор прав. Кому и на что — в назначениях.</summary>
public sealed class Role
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Встроенная: не удаляется и не меняется.</summary>
    public bool Builtin { get; set; }
    public List<string> Perms { get; set; } = new();

    public static List<Role> Builtins() => new()
    {
        new() { Id = "admin", Name = "Админ", Builtin = true, Perms = Perm.All.Select(p => p.Id).ToList() },
        new() { Id = "operator", Name = "Оператор", Builtin = true,
                Perms = { Perm.HostsView, Perm.FleetView, Perm.RunCheck, Perm.RunApply, Perm.Actions, Perm.History, Perm.Reports, Perm.Terminal, Perm.Rdp, Perm.FilesRead, Perm.FilesWrite } },
        new() { Id = "auditor", Name = "Аудитор", Builtin = true, Perms = { Perm.HostsView, Perm.FleetView, Perm.RunCheck, Perm.Actions, Perm.History, Perm.Reports, Perm.FilesRead, Perm.AuditView } },
        new() { Id = "viewer", Name = "Просмотр", Builtin = true, Perms = { Perm.HostsView } }
    };
}

public static class Scope
{
    public const string All = "all", Folder = "folder", Host = "host";
}

/// <summary>Кто вошёл: локальный админ, локальный пользователь сервиса, пользователь AD.</summary>
public static class UserKind
{
    public const string Admin = "local", Local = "user", Ad = "ad", Api = "api";
}

/// <summary>Назначение: группа AD, человек AD или локальный пользователь получает роль на объект.</summary>
public sealed class Assignment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>sAMAccountName группы или человека; для локального — его логин.</summary>
    public string Who { get; set; } = "";
    public bool IsGroup { get; set; } = true;
    /// <summary>Локальный пользователь сервиса (не AD). Тот же логин в AD — другой человек.</summary>
    public bool Local { get; set; }
    /// <summary>Сервисная учётка API (по токену). Права из ролей ей нужны те же; меняет хосты только с правом ApiUpdate — установка обновлений.</summary>
    public bool Api { get; set; }
    public string RoleId { get; set; } = "";
    /// <summary>all | folder | host</summary>
    public string Scope { get; set; } = Auth.Scope.All;
    /// <summary>id папки или хоста; для all — пусто.</summary>
    public string ObjectId { get; set; } = "";

    public bool Matches(string login, ICollection<string> groups, string kind) =>
        Api ? kind == UserKind.Api && string.Equals(Who, login, StringComparison.OrdinalIgnoreCase)
        : Local ? kind == UserKind.Local && string.Equals(Who, login, StringComparison.OrdinalIgnoreCase)
        : kind != UserKind.Ad ? false
        : IsGroup ? groups.Contains(Who, StringComparer.OrdinalIgnoreCase)
        : string.Equals(Who, login, StringComparison.OrdinalIgnoreCase);

    public string Icon => Api ? "🔌" : Local ? "🔑" : IsGroup ? "👥" : "👤";
    public string KindText => Api ? "сервис API" : Local ? "локальный" : IsGroup ? "группа" : "человек";
}

/// <summary>
/// Сервисная учётка API (Ф8): внешний сервис по токену запускает встроенные действия «только чтение»,
/// а с правом ApiUpdate — и установку обновлений, с ApiProjects — читает отчёты проектов, и забирает их результат. Токен хранится только хэшем (SHA-256), показывается один раз при выпуске.
/// </summary>
public sealed class ApiClient
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string TokenHash { get; set; } = "";
    /// <summary>Начало токена — чтобы узнать его в списке, не храня целиком.</summary>
    public string TokenHint { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsed { get; set; }

    public const string Prefix = "lo_";

    public static string NewToken() =>
        Prefix + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}

/// <summary>Учётка со своим TOTP: локальный админ и локальные пользователи.</summary>
public interface ITotpAccount
{
    string Login { get; }
    string TotpSecretEnc { get; set; }
    bool TotpConfirmed { get; set; }
    long TotpLastStep { get; set; }
}

/// <summary>
/// Локальный пользователь сервиса (не AD): пароль и TOTP с QR-кодом. Заводит тот, у кого право «Настройки»;
/// права — назначениями, как у людей AD. Без второго фактора не входит (лабораторного режима нет).
/// </summary>
public sealed class LocalUser : ITotpAccount
{
    public string Login { get; set; } = "";
    public string Display { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string PasswordHash { get; set; } = "";
    public string TotpSecretEnc { get; set; } = "";
    public bool TotpConfirmed { get; set; }
    public long TotpLastStep { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>Логин: латиница, цифры, . _ - ; 2–64 символа (без @ и \ — не спутать с доменным).</summary>
    public static bool ValidLogin(string login) =>
        System.Text.RegularExpressions.Regex.IsMatch(login, "^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$");

    public const int MinPassword = 12;
}

/// <summary>Старая запись роли (до 0.4.0): группы и область внутри роли — только для переноса в назначения.</summary>
public sealed class LegacyRole
{
    public string Id { get; set; } = "";
    public List<string> Folders { get; set; } = new();
    public List<string> Hosts { get; set; } = new();
    public List<string> AdGroups { get; set; } = new();
    public List<string> AdUsers { get; set; } = new();
}

public enum LdapSecurity { Ldaps, StartTls, None }

/// <summary>Настройки входа (JSON в settings, ключ auth).</summary>
public sealed class AuthSettings
{
    public bool AdEnabled { get; set; }
    /// <summary>Контроллер(ы) домена через запятую: dc-01.test.loc,192.168.0.175.</summary>
    public string AdServers { get; set; } = "";
    public int AdPort { get; set; } = 636;
    public LdapSecurity AdSecurity { get; set; } = LdapSecurity.Ldaps;
    /// <summary>DNS-имя домена: test.loc — для входа user@test.loc.</summary>
    public string AdDomain { get; set; } = "";
    /// <summary>Где искать пользователей и группы: DC=test,DC=loc (пусто — из домена).</summary>
    public string AdBaseDn { get; set; } = "";
    /// <summary>Учётка для поиска групп и людей в настройках (только чтение каталога). Пусто — поиск выключен.</summary>
    public string AdLookupUser { get; set; } = "";
    /// <summary>Пароль учётки поиска, зашифрован (SecretBox).</summary>
    public string AdLookupPasswordEnc { get; set; } = "";
    /// <summary>Сессия без действий, минут.</summary>
    public int IdleMinutes { get; set; } = 30;
    /// <summary>Сессия всего, часов.</summary>
    public int MaxHours { get; set; } = 10;

    /// <summary>Второй фактор для входа пользователей AD — API MK 2FA. Выключен — AD входят только паролем.</summary>
    public bool MfaEnabled { get; set; }
    /// <summary>Адрес API: https://&lt;панель&gt;/api/v1/mfa</summary>
    public string MfaUrl { get; set; } = "";
    /// <summary>Секрет сервиса (mfa_…), зашифрован (SecretBox).</summary>
    public string MfaSecretEnc { get; set; } = "";
    /// <summary>Что видит человек в сообщении Express.</summary>
    public string MfaAction { get; set; } = "Вход в LinuxOps Web";

    public string BaseDn => !string.IsNullOrWhiteSpace(AdBaseDn) ? AdBaseDn
        : string.Join(",", AdDomain.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(p => "DC=" + p));
}

/// <summary>Локальный админ — аварийный вход. Пароль и TOTP задаются только из CLI на сервере.</summary>
public sealed class LocalAdmin : ITotpAccount
{
    public string Login { get; set; } = "admin";
    public bool Enabled { get; set; }
    public string PasswordHash { get; set; } = "";
    /// <summary>Секрет TOTP зашифрован (SecretBox). Пусто — привязать при следующем входе.</summary>
    public string TotpSecretEnc { get; set; } = "";
    public bool TotpConfirmed { get; set; }
    public long TotpLastStep { get; set; }
    /// <summary>Лабораторный режим: вход паролем без TOTP (только CLI: admin lab on). В шапке — плашка «ЛАБА».</summary>
    public bool NoTotp { get; set; }
    public bool HasPassword => PasswordHash.Length > 0;
}

/// <summary>Одно действующее назначение пользователя: права роли на объект.</summary>
public sealed record Grant(string RoleName, HashSet<string> Perms, string Scope, string ObjectId);

/// <summary>Кто вошёл: из cookie; назначения перечитываются при открытии окна и на каждом запросе.</summary>
public sealed class UserInfo
{
    public string Login { get; init; } = "";
    public string Display { get; init; } = "";
    /// <summary>UserKind: local (админ) | user (локальный) | ad | api (сервисная учётка)</summary>
    public string Kind { get; init; } = "";
    /// <summary>Группы AD на момент входа (для назначений на группы).</summary>
    public List<string> Groups { get; init; } = new();
    public List<Grant> Grants { get; init; } = new();

    /// <summary>Есть ли право где-нибудь (для показа вкладок и кнопок; на объекте проверяет WebSession).</summary>
    public bool Can(string perm) => Perm.Global.Contains(perm)
        ? Grants.Any(g => g.Scope == Scope.All && g.Perms.Contains(perm))
        : Grants.Any(g => g.Perms.Contains(perm));

    /// <summary>Видит не все хосты — только назначенные папки и хосты.</summary>
    public bool Limited => !Grants.Any(g => g.Scope == Scope.All && g.Perms.Contains(Perm.HostsView));

    public string RolesText => Grants.Count == 0 ? "без роли"
        : string.Join(", ", Grants.Select(g => g.RoleName + (g.Scope == Scope.All ? "" : "*")).Distinct());

    public static UserInfo Build(string login, string display, string kind, List<string> groups, List<Role> roles, List<Assignment> assignments)
    {
        var grants = new List<Grant>();
        foreach (var a in assignments.Where(a => a.Matches(login, groups, kind)))
            if (roles.FirstOrDefault(r => r.Id == a.RoleId) is { } role)
                grants.Add(new Grant(role.Name, role.Perms.ToHashSet(), a.Scope, a.ObjectId));
        return new UserInfo { Login = login, Display = display, Kind = kind, Groups = groups, Grants = grants };
    }

    /// <summary>Локальный админ: «Админ» на всё.</summary>
    public static UserInfo LocalAdmin(string login) => new()
    {
        Login = login, Display = "Локальный админ", Kind = "local",
        Grants = { new Grant("Админ", Perm.All.Select(p => p.Id).ToHashSet(), Scope.All, "") }
    };
}
