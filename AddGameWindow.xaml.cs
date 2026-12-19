using System.Diagnostics;
using System.Windows;
using CpuCleaner.Core;
using Microsoft.Win32;

namespace CpuCleaner;

public partial class AddGameWindow : Window
{
    public GameEntry? Result { get; private set; }

    public AddGameWindow() { InitializeComponent(); }

    void BrowseExe_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Game executable (*.exe)|*.exe", Title = "انتخاب فایل EXE بازی" };
        if (d.ShowDialog(this) != true) return;
        tbExe.Text = d.FileName;
        if (string.IsNullOrWhiteSpace(tbName.Text))
        {
            string name = "";
            try { name = FileVersionInfo.GetVersionInfo(d.FileName).ProductName ?? ""; } catch { }
            tbName.Text = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(d.FileName) : name;
        }
    }

    void BrowseImg_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*", Title = "انتخاب تصویر بازی" };
        if (d.ShowDialog(this) == true) tbImg.Text = d.FileName;
    }

    void Ok_Click(object s, RoutedEventArgs e)
    {
        if (!File.Exists(tbExe.Text) || !tbExe.Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        { MessageBox.Show(this, "یک فایل EXE معتبر انتخاب کنید.", "افزودن بازی"); return; }
        if (string.IsNullOrWhiteSpace(tbName.Text))
        { MessageBox.Show(this, "نام بازی را وارد کنید.", "افزودن بازی"); return; }
        Result = new GameEntry { Name = tbName.Text.Trim(), ExePath = tbExe.Text, ImagePath = string.IsNullOrWhiteSpace(tbImg.Text) ? null : tbImg.Text };
        DialogResult = true;
    }

    void Cancel_Click(object s, RoutedEventArgs e) { DialogResult = false; }
}
