using System.Text.Json.Serialization;

namespace LinuxOps.Services.Projects;

/// <summary>Проект во вкладке «Проекты»: репозиторий GitHub или GitLab и где он развёрнут.</summary>
public sealed class ProjectConfig
{
    /// <summary>«владелец/имя»; в GitLab — путь со всеми группами.</summary>
    public string Repo { get; set; } = "";
    /// <summary>github или gitlab. Нет в файле (до 0.3.69) — GitHub.</summary>
    public string Source { get; set; } = RepoSources.GitHub;
    /// <summary>Адрес GitLab, с которого добавлен проект; у GitHub пусто.</summary>
    public string Server { get; set; } = "";
    [JsonIgnore] public string Key => RepoSources.Key(Source, Server, Repo);
    [JsonIgnore] public string SourceName => RepoSources.Name(Source, Server);
    public List<ProjectDeploy> Deploys { get; set; } = new();
}

/// <summary>Развёртывание проекта: хост Inventory и контейнер (docker/podman) или папка приложения на хосте.</summary>
public sealed class ProjectDeploy
{
    /// <summary>Хост Inventory: имя, а если имени нет — адрес (как Title хоста).</summary>
    public string Host { get; set; } = "";
    /// <summary>container — Target это имя контейнера; path — папка приложения (venv, publish .NET, node_modules).</summary>
    public string Kind { get; set; } = "container";
    public string Target { get; set; } = "";

    [JsonIgnore] public string Display => Kind == "path" ? $"{Host} · папка {Target}" : $"{Host} · контейнер {Target}";
}

/// <summary>Уязвимость пакета по OSV.dev.</summary>
public sealed record DepVuln(string Id, string Cve, string Severity, double Score, string Summary, string Fixed, bool Kev, string Also = "")
{
    /// <summary>CRITICAL / HIGH или атакуют на практике (CISA KEV).</summary>
    [JsonIgnore] public bool Serious => Kev || (Severity.Length > 0 ? Severity is "CRITICAL" or "HIGH" : Score >= 7);

    [JsonIgnore] public string SeverityText => Kev ? "атакуют"
        : Severity switch { "CRITICAL" => "критическая", "HIGH" => "высокая", "MODERATE" or "MEDIUM" => "средняя", "LOW" => "низкая", _ => Score > 0 ? "CVSS " + Score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "оценки нет" };

    [JsonIgnore] public string Line =>
        string.Join(" · ", new[] { (Cve.Length > 0 && Cve != Id ? $"{Cve} ({Id})" : Id) + (Also.Length > 0 ? $", связана с {Also}" : ""), SeverityText,
            Fixed.Length > 0 ? $"исправлено в {Fixed}" : "исправления нет", Summary }.Where(s => s.Length > 0));
}

/// <summary>Строка отчёта «Проекты»: пакет из файла зависимостей репозитория, с хоста или базовый образ Docker.</summary>
public sealed class DepItem
{
    /// <summary>NuGet, PyPI, npm или Docker.</summary>
    public string Eco { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Проверяемая версия: точная или нижняя граница диапазона.</summary>
    public string Version { get; set; } = "";
    /// <summary>Как записано в файле («==2.9.1», «&gt;=0.115.0», «^18.3.1»); пусто — версия точная.</summary>
    public string Spec { get; set; } = "";
    /// <summary>Версия задана диапазоном — проверена нижняя граница.</summary>
    public bool Range { get; set; }
    /// <summary>Прямая зависимость (в .csproj / requirements / package.json), а не вложенная.</summary>
    public bool Direct { get; set; } = true;
    public bool Dev { get; set; }
    /// <summary>Файл в репозитории или «хост · контейнер».</summary>
    public string Where { get; set; } = "";
    public bool FromHost { get; set; }

    public string Latest { get; set; } = "";
    /// <summary>Новейший выпуск в той же «мажорной» ветке, когда новейший вообще — уже следующая ветка (8.0.36 при 11.0.1).</summary>
    public string LatestSame { get; set; } = "";
    /// <summary>Новейшая версия — для следующей версии .NET (Microsoft.* / System.*): не «устарел», а переход платформы.</summary>
    public bool NextPlatform { get; set; }
    public List<DepVuln> Vulns { get; set; } = new();
    /// <summary>Версия, закрывающая все известные уязвимости (наибольшая из «исправлено в»).</summary>
    public string FixTo { get; set; } = "";
    /// <summary>bad — серьёзные уязвимости или образ без поддержки; warn — уязвимости, устарел; ok; none — не проверено.</summary>
    public string Severity { get; set; } = "none";
    public string StateText { get; set; } = "";
    public string Note { get; set; } = "";

    [JsonIgnore] public string NameText => Eco == "Docker" ? $"образ {Name}" : Name;
    [JsonIgnore] public string EcoText => Eco + (Direct ? "" : " · вложенная") + (Dev ? " · dev" : "");
    /// <summary>Вторая строка под именем: экосистема и где найден.</summary>
    [JsonIgnore] public string SubText => EcoText + " · " + Where;
    [JsonIgnore] public string VersionText => Range && Spec.Length > 0 ? Spec : Version.Length > 0 ? Version : Spec.Length > 0 ? Spec : "—";
    [JsonIgnore] public string VulnText => Vulns.Count > 0 ? $"{Vulns.Count} уязв." : "";
    [JsonIgnore] public string VulnTop => Vulns.Count > 0 ? (Vulns[0].Cve.Length > 0 ? Vulns[0].Cve : Vulns[0].Id) : "";
    [JsonIgnore] public string VulnTooltip => Vulns.Count > 0 ? string.Join("\n", Vulns.Select(v => v.Line)) : "";
    [JsonIgnore] public bool HasVulns => Vulns.Count > 0;
    [JsonIgnore] public string LatestText => Latest.Length > 0 ? Latest : "";

    /// <summary>Подробности для нижней панели: всё о пакете одной строкой на пункт.</summary>
    [JsonIgnore] public string Details
    {
        get
        {
            var lines = new List<string> { $"{NameText} {VersionText} — {Where}" };
            if (Range) lines.Add($"Версия задана диапазоном «{Spec}»: проверена нижняя граница {Version}. Что стоит на самом деле — по развёртыванию на хосте.");
            if (StateText.Length > 0) lines.Add(StateText);
            if (Note.Length > 0) lines.Add(Note);
            if (FixTo.Length > 0) lines.Add($"Обновить до {FixTo} — закроет все известные уязвимости.");
            if (Latest.Length > 0) lines.Add($"Последняя версия: {Latest}.");
            foreach (var v in Vulns) lines.Add("• " + v.Line);
            return string.Join("\n", lines);
        }
    }
}

/// <summary>Результат проверки проекта; хранится в файле и показывается с датой до следующей проверки.</summary>
public sealed class ProjectReport
{
    public string Repo { get; set; } = "";
    /// <summary>Проект, к которому относится отчёт (<see cref="ProjectConfig.Key"/>).</summary>
    public string Key { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Commit { get; set; } = "";
    public DateTime CheckedAt { get; set; }
    public List<string> Files { get; set; } = new();
    public List<DepItem> Items { get; set; } = new();
    /// <summary>Что не удалось: файл не разобран, база не ответила, хост недоступен.</summary>
    public List<string> Problems { get; set; } = new();
    /// <summary>Ответы баз взяты из устаревшего кэша (сеть не ответила).</summary>
    public DateTime? StaleSince { get; set; }

    [JsonIgnore] public int VulnPackages => Items.Count(i => i.HasVulns);
    [JsonIgnore] public int SeriousPackages => Items.Count(i => i.Vulns.Any(v => v.Serious));
    [JsonIgnore] public int OutdatedPackages => Items.Count(i => i.Latest.Length > 0 && i.Eco != "Docker" && !i.NextPlatform);
    [JsonIgnore] public int BadImages => Items.Count(i => i.Eco == "Docker" && i.Severity == "bad");

    [JsonIgnore] public string Summary
    {
        get
        {
            if (Items.Count == 0)
                return Files.Count == 0 ? "Файлов зависимостей не найдено (.csproj, requirements, pyproject, package-lock, Dockerfile)." : "Зависимостей в файлах не найдено.";
            var repo = Items.Count(i => !i.FromHost && i.Eco != "Docker");
            var host = Items.Count(i => i.FromHost);
            var img = Items.Count(i => i.Eco == "Docker");
            var parts = new List<string> { $"Пакетов: {repo}" + (host > 0 ? $" + с хостов {host}" : "") + (img > 0 ? $", образов: {img}" : "") };
            parts.Add(VulnPackages == 0 ? "уязвимостей нет" : $"уязвимы: {VulnPackages}" + (SeriousPackages > 0 ? $" (серьёзно: {SeriousPackages})" : ""));
            if (OutdatedPackages > 0) parts.Add($"устарели: {OutdatedPackages}");
            if (BadImages > 0) parts.Add($"образы без поддержки: {BadImages}");
            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore] public string SourceText =>
        (Branch.Length > 0 ? $"Ветка {Branch}" + (Commit.Length > 0 ? $" @ {Commit}" : "") + ", " : "")
        + $"проверено {CheckedAt:dd.MM.yyyy HH:mm}"
        + (StaleSince is { } s ? $" · часть ответов баз из кэша от {s:dd.MM HH:mm} (сеть не ответила)" : "");

    [JsonIgnore] public string ProblemsText => Problems.Count == 0 ? "" : "Не удалось: " + string.Join("; ", Problems);
}
