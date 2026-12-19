using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CpuCleaner.Core;

public enum SafetyLevel { Critical, Service, Security, Unknown, App, Background }

public abstract class Obs : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RawProc
{
    public int Pid;
    public string Name = "";
    public string Key = "";
    public string? Path;
    public ulong StartKey;
    public double Cpu;
    public double RamMB;
    public bool HasWindow;
    public string Title = "";
    public bool Hung;
    public bool Foreground;
    public int Session;
    public SafetyLevel Level;
    public string Reason = "";
}

public sealed class ProcItem : Obs
{
    public int Pid { get; private init; }
    public string Name { get; private init; } = "";
    public string Key { get; private init; } = "";
    public ulong StartKey { get; private init; }
    public string? Path { get; private set; }

    double cpu, ram; string status = "", reason = "", title = ""; SafetyLevel level; bool hasWindow, foreground;

    public double Cpu { get => cpu; private set => Set(ref cpu, value); }
    public double Ram { get => ram; private set => Set(ref ram, value); }
    public string Status { get => status; private set => Set(ref status, value); }
    public string Reason { get => reason; private set => Set(ref reason, value); }
    public string Title { get => title; private set => Set(ref title, value); }
    public bool HasWindow { get => hasWindow; private set => Set(ref hasWindow, value); }
    public bool IsForeground { get => foreground; private set => Set(ref foreground, value); }
    public SafetyLevel Level
    {
        get => level;
        private set { if (Set(ref level, value)) { Raise(nameof(LevelText)); Raise(nameof(Closable)); } }
    }
    public string LevelText => level switch
    {
        SafetyLevel.Critical => "حیاتی ویندوز (محافظت‌شده)",
        SafetyLevel.Service => "سرویس ویندوز (محافظت‌شده)",
        SafetyLevel.Security => "امنیتی (محافظت‌شده)",
        SafetyLevel.Unknown => "Unknown (ناشناس)",
        SafetyLevel.App => "برنامه کاربر (قابل بستن)",
        _ => "پس‌زمینه کاربر (قابل بستن)"
    };
    public bool Closable => level is SafetyLevel.App or SafetyLevel.Background;

    public static ProcItem From(RawProc r)
    {
        var p = new ProcItem { Pid = r.Pid, Name = r.Name, Key = r.Key, StartKey = r.StartKey };
        p.Update(r);
        return p;
    }

    public void Update(RawProc r)
    {
        Path = r.Path;
        Cpu = Math.Round(r.Cpu, 1);
        Ram = Math.Round(r.RamMB, 1);
        HasWindow = r.HasWindow;
        Title = r.Title;
        IsForeground = r.Foreground;
        Level = r.Level;
        Reason = r.Reason;
        Status = r.Hung ? "پاسخ نمی‌دهد" : r.HasWindow ? "در حال اجرا (پنجره‌دار)" : "پس‌زمینه";
    }
}

public sealed record SysSnapshot(double Cpu, double RamUsedMB, double RamTotalMB, double RamAvailMB, double RamPercent);

public sealed record HwSample(double? CpuTemp, double? GpuLoad, double? GpuTemp, double? VramUsedMB, double? VramTotalMB, bool Available)
{
    public static readonly HwSample Empty = new(null, null, null, null, null, false);
    public double? VramPercent => (VramUsedMB.HasValue && VramTotalMB is > 0) ? VramUsedMB / VramTotalMB * 100.0 : null;
}

public sealed class GameEntry
{
    public string Name { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string? ImagePath { get; set; }

    [JsonIgnore] public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[..1].ToUpperInvariant();

    ImageSource? thumb;
    [JsonIgnore]
    public ImageSource? Thumb
    {
        get
        {
            if (thumb == null && !string.IsNullOrEmpty(ImagePath) && File.Exists(ImagePath))
            {
                try
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.CacheOption = BitmapCacheOption.OnLoad;
                    b.DecodePixelWidth = 380;
                    b.UriSource = new Uri(ImagePath);
                    b.EndInit();
                    b.Freeze();
                    thumb = b;
                }
                catch (Exception ex) { Log.Write("thumb: " + ex.Message); }
            }
            return thumb;
        }
    }
}

public sealed class GameSession
{
    public int Pid;
    public string Name = "";
    public string Path = "";
    public DateTime Start;
    public readonly List<double> Cpu = new(), Gpu = new(), Ram = new(), Vram = new(), CpuT = new(), GpuT = new();
}

public enum StartupSource { UserRun, MachineRun, MachineRun32, UserFolder, CommonFolder }

public sealed class StartupEntry : Obs
{
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string? ExePath { get; init; }
    public StartupSource Source { get; init; }
    public string ValueName { get; init; } = "";
    bool enabled;
    public bool Enabled { get => enabled; set { if (Set(ref enabled, value)) Raise(nameof(StatusText)); } }
    public string StatusText => Enabled ? "فعال" : "غیرفعال";
    public string Location => Source switch
    {
        StartupSource.UserRun => "Registry (کاربر فعلی)",
        StartupSource.MachineRun => "Registry (همه کاربران)",
        StartupSource.MachineRun32 => "Registry (۳۲ بیتی، همه کاربران)",
        StartupSource.UserFolder => "پوشه Startup کاربر",
        _ => "پوشه Startup همه کاربران"
    };
    public bool NeedsAdmin => Source is StartupSource.MachineRun or StartupSource.MachineRun32 or StartupSource.CommonFolder;
    public string Key => $"{Source}|{ValueName}";
}

public sealed class PriorityChange { public int Pid { get; set; } public string Name { get; set; } = ""; public ulong StartKey { get; set; } public string Original { get; set; } = ""; }
public sealed class ClosedApp { public string Name { get; set; } = ""; public string Path { get; set; } = ""; }
public sealed class BoostSnapshot
{
    public DateTime Time { get; set; }
    public string? Game { get; set; }
    public List<PriorityChange> Priorities { get; set; } = new();
    public List<ClosedApp> Closed { get; set; } = new();
    public List<string> DisabledStartup { get; set; } = new();
}
