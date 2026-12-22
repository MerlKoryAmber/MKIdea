namespace LinuxOps.Services.Mail;

/// <summary>Сохранённый запрос вкладки «Mail». Период хранится днями назад, чтобы «за 7 дней» не устаревало; свои даты — как введены.</summary>
public sealed class MailSavedQuery
{
    public string Name { get; set; } = "";
    /// <summary>Пусто — «где искать» не меняется (готовые запросы).</summary>
    public string Scope { get; set; } = "";
    public string ScopeValue { get; set; } = "";
    public int? Days { get; set; }
    public string DateFrom { get; set; } = "";
    public string DateTo { get; set; } = "";
    public MailQuery Query { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore] public bool BuiltIn { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string Title => BuiltIn ? Name : "★ " + Name;

    public static IReadOnlyList<MailSavedQuery> Presets { get; } =
    [
        new() { Name = "Новый запрос", BuiltIn = true, Days = 30, Query = new() { Archive = true } },
        new() { Name = "Опасные вложения, 7 дней", BuiltIn = true, Days = 7, Query = new() { Archive = true, Attachment = "*.exe;*.scr;*.js;*.jse;*.vbs;*.vbe;*.wsf;*.hta;*.bat;*.cmd;*.ps1;*.lnk;*.iso;*.img;*.one;*.chm;*.jar;*.msi" } },
        new() { Name = "Документы с макросами, 30 дней", BuiltIn = true, Days = 30, Query = new() { Archive = true, Attachment = "*.docm;*.dotm;*.xlsm;*.xltm;*.xlam;*.xlsb;*.pptm;*.potm" } },
        new() { Name = "Просят пароль, 7 дней", BuiltIn = true, Days = 7, Query = new() { Archive = true, Text = "подтвердите пароль;обновите пароль;введите пароль;пароль истекает;учётная запись будет заблокирована;verify your password;password expires;confirm your account" } },
        new() { Name = "Крупные письма от 20 МБ, год", BuiltIn = true, Days = 365, Query = new() { Archive = true, MinSizeKb = 20480 } }
    ];
}