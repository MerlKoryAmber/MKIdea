using System.IO.Compression;
using System.Text;
using System.Xml;

namespace LinuxOps.Services.Mail;

/// <summary>Чем показать вложение: image и pdf — сам файл с проверенным типом, text — извлечённый текст, none — только скачать (почему — в Note).</summary>
public sealed record MailPreviewData(string Kind, string ContentType, string Text, string Note);

/// <summary>
/// Просмотр вложений без сторонних библиотек. Файл прислан извне, поэтому тип определяется по содержимому, а не по имени,
/// HTML и SVG показываются только исходным текстом, а чтение архивов Office ограничено по объёму.
/// </summary>
public static class MailPreview
{
    public const int MaxText = 200_000;
    private const long MaxPart = 32L << 20;
    private const int MaxRows = 2000, MaxShared = 200_000;

    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".log", ".md", ".json", ".xml", ".html", ".htm", ".svg", ".css", ".js", ".ini", ".cfg", ".conf", ".yml", ".yaml", ".sql",
        ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".vbs", ".py", ".cs", ".eml", ".ics", ".vcf", ".reg", ".pem", ".crt"
    };

    static MailPreview() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static MailPreviewData Build(string name, byte[] data)
    {
        if (data.Length == 0) return None("Файл пустой.");
        if (Image(data) is { } type) return new("image", type, "", "");
        if (Starts(data, "%PDF-")) return new("pdf", "application/pdf", "", "");
        if (data.Length > 4 && data[0] == 'P' && data[1] == 'K' && data[2] == 3 && data[3] == 4)
            try { return Office(data) ?? None("Архив: просмотр не поддерживается, файл можно скачать."); }
            catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException or NotSupportedException or ArgumentException) { return None("Файл повреждён, защищён паролем или слишком велик для просмотра."); }
        if (data[0] == 0xD0 && data.Length > 8 && data[1] == 0xCF) return None("Старый формат Office (.doc, .xls), письмо Outlook или файл под паролем: просмотра нет, файл можно скачать.");
        if (TextTypes.Contains(Path.GetExtension(name))) return Limited(Decode(data), "");
        return None("Просмотр этого типа не поддерживается, файл можно скачать.");
    }

    private static MailPreviewData None(string why) => new("none", "", "", why);

    private static MailPreviewData Limited(string text, string note) => text.Length > MaxText
        ? new("text", "", text[..MaxText], (note + " Показано начало файла, полностью — после скачивания.").Trim()) : new("text", "", text, note);

    private static bool Starts(byte[] d, string s) => d.Length >= s.Length && s.Select((c, i) => d[i] == c).All(x => x);

    private static string? Image(byte[] d) =>
        d.Length > 8 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G' ? "image/png"
        : d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF ? "image/jpeg"
        : Starts(d, "GIF87a") || Starts(d, "GIF89a") ? "image/gif"
        : d.Length > 12 && Starts(d, "RIFF") && d[8] == 'W' && d[9] == 'E' && d[10] == 'B' && d[11] == 'P' ? "image/webp"
        : d.Length > 26 && Starts(d, "BM") && BitConverter.ToInt32(d, 6) == 0 ? "image/bmp" : null;

    /// <summary>По метке порядка байтов, иначе UTF-8, а если это не он — Windows-1251.</summary>
    internal static string Decode(byte[] d)
    {
        if (d.Length >= 2 && (d[0] == 0xFF && d[1] == 0xFE || d[0] == 0xFE && d[1] == 0xFF)) return (d[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(d, 2, d.Length - 2);
        var skip = d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF ? 3 : 0;
        try { return new UTF8Encoding(false, true).GetString(d, skip, d.Length - skip); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1251).GetString(d); }
    }

    // ---------- Word, Excel, PowerPoint: только текст ----------

    private static MailPreviewData? Office(byte[] data)
    {
        using var zip = new ZipArchive(new MemoryStream(data, writable: false), ZipArchiveMode.Read);
        const string note = "Только текст, без оформления и картинок.";
        if (zip.GetEntry("word/document.xml") is { } doc) return Limited(Paragraphs(doc), note);
        if (zip.GetEntry("xl/workbook.xml") is not null) return Limited(Sheets(zip), note + " Даты и формулы — сохранённым значением, дата может быть числом.");
        var slides = zip.Entries.Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal)).OrderBy(Number).ToList();
        if (slides.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var s in slides)
        {
            if (sb.Length > MaxText) break;
            sb.Append("— Слайд ").Append(Number(s)).Append(" —\n").Append(Paragraphs(s)).Append('\n');
        }
        return Limited(sb.ToString(), note);
    }

    private static int Number(ZipArchiveEntry e) => int.TryParse(new string(e.Name.Where(char.IsAsciiDigit).ToArray()), out var n) ? n : 0;

    private static XmlReader Xml(ZipArchiveEntry e) => XmlReader.Create(new Capped(e.Open(), MaxPart), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true });

    /// <summary>Абзацы Word и PowerPoint: одинаковые имена узлов t, tab, br, p.</summary>
    private static string Paragraphs(ZipArchiveEntry e)
    {
        var sb = new StringBuilder();
        using var x = Xml(e);
        var inText = false;
        while (x.Read() && sb.Length <= MaxText)
            if (x.NodeType == XmlNodeType.Element)
            {
                if (x.LocalName == "t") inText = !x.IsEmptyElement;
                else if (x.LocalName == "tab") sb.Append('\t');
                else if (x.LocalName is "br" or "cr") sb.Append('\n');
            }
            else if (x.NodeType == XmlNodeType.EndElement)
            {
                if (x.LocalName == "t") inText = false;
                else if (x.LocalName == "p") sb.Append('\n');
                else if (x.LocalName == "tc") sb.Append('\t');
            }
            else if (inText && x.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA) sb.Append(x.Value);
        return sb.ToString();
    }

    private static string Sheets(ZipArchive zip)
    {
        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is { } ss)
        {
            using var x = Xml(ss);
            var one = new StringBuilder();
            var (inText, phonetic) = (false, false);
            while (x.Read() && shared.Count < MaxShared)
                if (x.NodeType == XmlNodeType.Element) { if (x.LocalName == "si") { one.Clear(); if (x.IsEmptyElement) shared.Add(""); } else if (x.LocalName == "rPh") phonetic = true; else if (x.LocalName == "t") inText = !x.IsEmptyElement && !phonetic; }
                else if (x.NodeType == XmlNodeType.EndElement) { if (x.LocalName == "si") shared.Add(one.ToString()); else if (x.LocalName == "rPh") phonetic = false; else if (x.LocalName == "t") inText = false; }
                else if (inText && x.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace) one.Append(x.Value);
        }
        var sb = new StringBuilder();
        foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)).OrderBy(Number))
        {
            if (sb.Length > MaxText) break;
            sb.Append("— Лист ").Append(Number(e)).Append(" —\n");
            using var x = Xml(e);
            string type = "", value = "";
            var (rows, inValue, cells) = (0, false, 0);
            while (x.Read() && sb.Length <= MaxText)
                if (x.NodeType == XmlNodeType.Element)
                {
                    if (x.LocalName == "row") cells = 0;
                    else if (x.LocalName == "c")
                    {
                        // пустые ячейки в файле пропущены — держим столбцы на местах
                        for (var col = Column(x.GetAttribute("r")); cells < col && cells < 256; cells++) sb.Append('\t');
                        (type, value) = (x.GetAttribute("t") ?? "", "");
                    }
                    else if (x.LocalName is "v" or "t") inValue = !x.IsEmptyElement;
                }
                else if (x.NodeType == XmlNodeType.EndElement)
                {
                    if (x.LocalName is "v" or "t") inValue = false;
                    else if (x.LocalName == "c") sb.Append(type == "s" && int.TryParse(value, out var i) && i >= 0 && i < shared.Count ? shared[i] : value);
                    else if (x.LocalName == "row") { sb.Append('\n'); if (++rows >= MaxRows) { sb.Append("… дальше — после скачивания\n"); break; } }
                }
                else if (inValue && x.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace) value += x.Value;
        }
        return sb.ToString();
    }

    /// <summary>«C7» → 2: сколько столбцов левее.</summary>
    internal static int Column(string? r)
    {
        var n = 0;
        foreach (var c in r ?? "") { if (!char.IsAsciiLetterUpper(c) || n > 20_000) break; n = n * 26 + (c - 'A' + 1); }
        return Math.Max(0, n - 1);
    }

    /// <summary>Распаковка с пределом: маленький архив может раскрыться в гигабайты.</summary>
    private sealed class Capped(Stream inner, long left) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            return (left -= n) < 0 ? throw new InvalidDataException("слишком большой файл внутри архива") : n;
        }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}