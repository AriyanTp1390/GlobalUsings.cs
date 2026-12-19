using System.Windows;
using System.Windows.Threading;
using CpuCleaner.Core;

namespace CpuCleaner;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task: " + e.Exception); e.SetObserved(); };
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Write("ui: " + e.Exception);
        MessageBox.Show("یک خطای غیرمنتظره رخ داد و ثبت شد:\n" + e.Exception.Message + "\n\nمسیر گزارش: " + Log.Dir,
            "CPU Cleaner", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
