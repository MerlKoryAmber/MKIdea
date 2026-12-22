using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security;
using System.Text;
using System.Text.Json;

namespace LinuxOps.PsHost;

/// <summary>
/// Exchange PowerShell для вкладки «Mail» (журнал доставки, выгрузка в PST). Строка JSON на входе — строка JSON на выходе.
/// Первая строка — подключение, дальше команды. Команды собираются из имён и параметров, а не из текста: значение из окна не станет кодом.
/// </summary>
public static class ExchangeMode
{
    public static int Run()
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        void Answer(object o) => writer.WriteLine(JsonSerializer.Serialize(o));

        Runspace? rs = null;
        try
        {
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (rs is null)
                    {
                        rs = Open(doc.RootElement);
                        Answer(new { Rows = Array.Empty<object>(), Errors = Array.Empty<string>() });
                    }
                    else
                    {
                        var (rows, errors) = Invoke(rs, doc.RootElement);
                        Answer(new { Rows = rows, Errors = errors });
                    }
                }
                catch (Exception ex) { Answer(new { Rows = Array.Empty<object>(), Errors = new[] { ex.Message } }); }
            }
        }
        finally { rs?.Dispose(); }
        return 0;
    }

    private static Runspace Open(JsonElement c)
    {
        // без имени — учётка, под которой запущена программа
        var user = c.GetProperty("User").GetString() ?? "";
        var password = new SecureString();
        foreach (var ch in c.GetProperty("Password").GetString() ?? "") password.AppendChar(ch);
        var info = new WSManConnectionInfo(new Uri(c.GetProperty("Uri").GetString()!), "http://schemas.microsoft.com/powershell/Microsoft.Exchange",
            user.Length == 0 ? null : new PSCredential(user, password))
        {
            AuthenticationMechanism = c.GetProperty("Basic").GetBoolean() ? AuthenticationMechanism.Basic : AuthenticationMechanism.Kerberos,
            // Exchange пересобирает даты фильтра PST в культуре сеанса, а читает как MM/dd: с русской культурой день и месяц менялись местами
            Culture = CultureInfo.GetCultureInfo("en-US"), UICulture = CultureInfo.GetCultureInfo("en-US"),
            OpenTimeout = 60_000, OperationTimeout = 180_000, MaximumConnectionRedirectionCount = 0 // учётка не должна уйти на другой адрес
        };
        if (c.GetProperty("IgnoreCert").GetBoolean()) info.SkipCACheck = info.SkipCNCheck = info.SkipRevocationCheck = true;
        var rs = RunspaceFactory.CreateRunspace(info);
        try { rs.Open(); }
        catch { rs.Dispose(); throw; }
        return rs;
    }

    private static (List<Dictionary<string, string>> Rows, List<string> Errors) Invoke(Runspace rs, JsonElement request)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = rs;
        foreach (var cmd in request.GetProperty("Pipeline").EnumerateArray())
        {
            ps.AddCommand(cmd.GetProperty("Name").GetString()!);
            foreach (var a in cmd.GetProperty("Args").EnumerateObject()) ps.AddParameter(a.Name, Value(a.Value));
        }
        var errors = new List<string>();
        var rows = new List<Dictionary<string, string>>();
        try
        {
            var select = request.GetProperty("Select").EnumerateArray().Select(e => e.GetString()!).ToArray();
            foreach (var o in ps.Invoke())
                if (o is not null) rows.Add(select.ToDictionary(n => n, n => Text(o.Properties[n]?.Value)));
        }
        catch (RuntimeException ex) { errors.Add(ex.Message); }
        errors.AddRange(ps.Streams.Error.Select(e => e.Exception?.Message ?? e.ToString()));
        return (rows, errors.Distinct().ToList());
    }

    private static object? Value(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => v.GetInt32(),
        JsonValueKind.Object => v.GetProperty("Date").GetDateTime().ToLocalTime(),
        _ => v.GetString()
    };

    private static string Text(object? v) => (v is PSObject p ? p.BaseObject is PSCustomObject ? p.ToString() : p.BaseObject : v) switch
    {
        null => "",
        string s => s,
        DateTime d => d.ToString("o", CultureInfo.InvariantCulture),
        IEnumerable list => string.Join("\n", list.Cast<object?>().Select(Text)),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        var o => o.ToString() ?? ""
    };
}