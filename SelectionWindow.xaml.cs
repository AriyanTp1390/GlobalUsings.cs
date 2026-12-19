using System.Windows;
using CpuCleaner.Core;

namespace CpuCleaner;

public sealed class SelectableProc
{
    public ProcItem Item { get; }
    public bool IsSelected { get; set; }
    public string Reason { get; }
    public SelectableProc(ProcItem item, bool selected, string reason) { Item = item; IsSelected = selected; Reason = reason; }
    public string Name => $"{Item.Name}  (PID {Item.Pid})";
    public string CpuText => $"CPU {Item.Cpu:F1}%";
    public string RamText => $"RAM {Item.Ram:F0} MB";
}

public sealed class SelectableStartup
{
    public StartupEntry Entry { get; }
    public bool IsSelected { get; set; }
    public SelectableStartup(StartupEntry e) { Entry = e; }
    public string Name => Entry.Name;
    public string Detail => Entry.Command;
}

public partial class SelectionWindow : Window
{
    readonly List<SelectableProc> procs;
    readonly List<SelectableStartup>? startups;

    public IEnumerable<ProcItem> SelectedProcs => procs.Where(p => p.IsSelected).Select(p => p.Item);
    public IEnumerable<StartupEntry> SelectedStartups => startups?.Where(s => s.IsSelected).Select(s => s.Entry) ?? Enumerable.Empty<StartupEntry>();

    public SelectionWindow(string title, string desc, List<SelectableProc> procs, List<SelectableStartup>? startups, string confirmText)
    {
        InitializeComponent();
        Title = title; tbTitle.Text = title; tbDesc.Text = desc; btnConfirm.Content = confirmText;
        this.procs = procs; this.startups = startups;
        icProcs.ItemsSource = procs;
        if (procs.Count == 0) hdrProcs.Visibility = Visibility.Collapsed;
        if (startups is { Count: > 0 })
        {
            icStart.ItemsSource = startups;
            hdrStart.Visibility = Visibility.Visible; icStart.Visibility = Visibility.Visible;
        }
    }

    void Refresh() { icProcs.Items.Refresh(); icStart.Items.Refresh(); }
    void SelAll_Click(object s, RoutedEventArgs e) { procs.ForEach(p => p.IsSelected = true); startups?.ForEach(p => p.IsSelected = true); Refresh(); }
    void SelNone_Click(object s, RoutedEventArgs e) { procs.ForEach(p => p.IsSelected = false); startups?.ForEach(p => p.IsSelected = false); Refresh(); }
    void Confirm_Click(object s, RoutedEventArgs e) { DialogResult = true; }
    void Cancel_Click(object s, RoutedEventArgs e) { DialogResult = false; }
}
