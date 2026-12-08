namespace LinuxOps.Web.Services;

/// <summary>
/// Правила папки для делегатов Inventory (0.7.34): подсети, DNS-суффиксы, типы хостов.
/// Хранятся только в WebStore (таблица folder_policy); HostFolder в Core не трогаем.
/// </summary>
public sealed class FolderPolicy
{
    public List<string> Subnets { get; set; } = new();
    public List<string> DnsSuffixes { get; set; } = new();
    /// <summary>Разрешённые типы: linux, windows, network.</summary>
    public List<string> Kinds { get; set; } = new();

    public const string KindLinux = "linux";
    public const string KindWindows = "windows";
    public const string KindNetwork = "network";

    public bool IsEmpty => Subnets.Count == 0 && DnsSuffixes.Count == 0 && Kinds.Count == 0;

    /// <summary>Строка для окна «Хост»: «Разрешено: 10.20.0.0/16, *.net.example.loc; типы: Linux».</summary>
    public string HintText()
    {
        var parts = new List<string>();
        parts.AddRange(Subnets);
        parts.AddRange(DnsSuffixes.Select(s => s.StartsWith("*.", StringComparison.Ordinal) ? s : "*." + s.TrimStart('.')));
        var kinds = string.Join(", ", Kinds.Select(k => k switch
        {
            KindLinux => "Linux",
            KindWindows => "Windows",
            KindNetwork => "Сетевые устройства",
            _ => k
        }));
        var left = parts.Count == 0 ? "—" : string.Join(", ", parts);
        return kinds.Length == 0 ? $"Разрешено: {left}; типы: —" : $"Разрешено: {left}; типы: {kinds}";
    }
}
