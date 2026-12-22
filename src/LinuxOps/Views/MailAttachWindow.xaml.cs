using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using LinuxOps.Services.Mail;

namespace LinuxOps.Views;

public partial class MailAttachRow(MailAttachment file, Action changed) : ObservableObject
{
    public MailAttachment File => file;
    public bool Free => file.Locked.Length == 0;
    [ObservableProperty] private bool isChecked;
    partial void OnIsCheckedChanged(bool value) => changed();
}

public sealed record MailAttachPlan(List<MailAttachment> Files, string ExportTo, bool Note);

/// <summary>Выбор вложений для удаления: по умолчанию не отмечено ничего, картинки из текста маской не цепляются.</summary>
public partial class MailAttachWindow : Window
{
    private readonly List<MailAttachRow> _rows;
    private bool _bulk;
    public MailAttachPlan? Plan { get; private set; }

    public MailAttachWindow(IReadOnlyList<MailAttachment> files, IReadOnlyList<string> errors, string mask)
    {
        InitializeComponent();
        _rows = files.Select(f => new MailAttachRow(f, Count)).ToList();
        Rows.ItemsSource = _rows;
        MaskBox.Text = mask;
        FolderBox.Text = MailDialogs.ExportTo;
        ErrorText.Text = errors.Count == 0 ? "" : $"Не прочитано писем: {errors.Count}. " + string.Join("; ", errors.Take(3));
        Count();
    }

    private List<MailAttachment> Chosen => _rows.Where(r => r.IsChecked).Select(r => r.File).ToList();

    private void Count()
    {
        if (_bulk) return;
        var c = Chosen;
        CountText.Text = $"Отмечено вложений: {c.Count} из {_rows.Count}" + (c.Count > 0 ? $", писем: {c.Select(a => (a.Hit.Mailbox, a.Hit.Id)).Distinct().Count()}, ящиков: {c.Select(a => a.Hit.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase).Count()}" : "");
        Number_Changed(this, null);
    }

    private void Set(Func<MailAttachRow, bool> value)
    {
        _bulk = true;
        foreach (var r in _rows) r.IsChecked = value(r);
        _bulk = false;
        Count();
    }

    private void Mask_Click(object sender, RoutedEventArgs e)
    {
        var masks = MailQuery.Split(MaskBox.Text);
        if (masks.Length == 0) { AppDialog.Info(this, "Введите маску, например *.docm, или часть имени.", "Mail"); return; }
        Set(r => r.IsChecked || r.Free && !r.File.Inline && masks.Any(m => MailQuery.NameMatches(r.File.Name, m)));
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => Set(_ => false);

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для копии писем" };
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void Number_Changed(object sender, System.Windows.Controls.TextChangedEventArgs? e) =>
        OkBtn.IsEnabled = _rows.Count(r => r.IsChecked) is > 0 and var n && NumberBox.Text.Trim() == n.ToString();

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var to = CopyBox.IsChecked == true ? FolderBox.Text.Trim() : "";
        if (CopyBox.IsChecked == true && MailDialogs.PrepareFolder(to) is { } bad) { AppDialog.Info(this, bad, "Mail"); return; }
        Plan = new MailAttachPlan(Chosen, to, NoteBox.IsChecked == true);
        DialogResult = true;
    }
}