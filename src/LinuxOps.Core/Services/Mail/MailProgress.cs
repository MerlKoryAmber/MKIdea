using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace LinuxOps.Services.Mail;

/// <summary>Ход поиска: первая строка — общий счёт и время, дальше по строке на ящик, который проверяется сейчас, и чем именно он занят.</summary>
internal sealed class MailProgress(int boxes)
{
    private sealed class Row(int order) { public readonly int Order = order; public string Stage = "список папок, жду ответа Exchange"; public long Read; }

    private readonly ConcurrentDictionary<string, Row> _now = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _started, _done;
    private long _read, _found;

    public void Start(string box) => _now[box] = new Row(Interlocked.Increment(ref _started));
    public void Stage(string box, string stage) { if (_now.TryGetValue(box, out var r)) Volatile.Write(ref r.Stage, stage); }
    /// <summary>Просмотрено ещё столько писем: Exchange назвал их подходящими или у них надо сверить вложения.</summary>
    public void Read(string box, int count)
    {
        Interlocked.Add(ref _read, count);
        if (_now.TryGetValue(box, out var r)) Interlocked.Add(ref r.Read, count);
    }
    public void Found(int count) => Interlocked.Add(ref _found, count);
    public void Finish(string box) { if (_now.TryRemove(box, out _)) Interlocked.Increment(ref _done); }

    public string Text(int limit) => Text(limit, _clock.Elapsed);

    internal string Text(int limit, TimeSpan time)
    {
        var lines = new List<string> { $"Готово ящиков: {_done} из {boxes} · просмотрено писем: {N(Interlocked.Read(ref _read))} · найдено: {N(Math.Min(Interlocked.Read(ref _found), limit))} · {(int)time.TotalMinutes}:{time.Seconds:00}" };
        foreach (var (box, row) in _now.OrderBy(x => x.Value.Order))
        {
            var read = Interlocked.Read(ref row.Read);
            lines.Add($"{box}: {Volatile.Read(ref row.Stage)}" + (read > 0 ? $", просмотрено писем {N(read)}" : ""));
        }
        return string.Join('\n', lines);
    }

    private static readonly NumberFormatInfo Numbers = new() { NumberGroupSeparator = " " };
    private static string N(long n) => n.ToString("#,0", Numbers);
}
