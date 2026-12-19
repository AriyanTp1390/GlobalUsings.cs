using System.Windows;

namespace CpuCleaner;

public sealed record ReportRow(string Label, string Value);

public partial class ReportWindow : Window
{
    readonly Action? extra;

    public ReportWindow(string title, IEnumerable<ReportRow> rows, string? note = null, string? extraText = null, Action? extraAction = null)
    {
        InitializeComponent();
        Title = title; tbTitle.Text = title;
        icRows.ItemsSource = rows.ToList();
        tbNote.Text = note ?? "";
        if (extraText != null && extraAction != null)
        {
            btnExtra.Content = extraText; btnExtra.Visibility = Visibility.Visible; extra = extraAction;
        }
    }

    void Ok_Click(object s, RoutedEventArgs e) => Close();
    void Extra_Click(object s, RoutedEventArgs e) { extra?.Invoke(); Close(); }
}
