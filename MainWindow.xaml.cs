using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CpuCleaner.Core;

namespace CpuCleaner;

public sealed record ScanRow(string Name, int Pid, double Cpu, double Ram, string Category, string Reason, SafetyLevel Level);
public sealed record CloseOutcome(List<ProcItem> Closed, List<ProcItem> Failed, double CpuBefore, double CpuAfter,
                                  double RamFreedMeasured, double RamClosedSum, int Remaining);

public partial class MainWindow : Window
{
    // services
    readonly SystemMeter meter = new();
    readonly ProcessService procSvc = new();
    readonly HardwareService hwSvc = new();
    readonly GameLibrary library = GameLibrary.Load();
    readonly BoostService boost = new();

    // live data
    readonly ObservableCollection<ProcItem> procs = new();
    readonly Dictionary<int, ProcItem> map = new();
    readonly ObservableCollection<StartupEntry> startupItems = new();
    readonly ListCollectionView procView;
    readonly List<double> cpuHistory = new();
    readonly DispatcherTimer timer = new();
    bool busy, actionRunning;
    SysSnapshot sys = new(0, 0, 0, 0, 0);
    HwSample hw = HwSample.Empty;
    List<RawProc> lastRaw = new();
    GameSession? session;
    int page;
    UIElement[] pages = Array.Empty<UIElement>();
    readonly bool isAdmin;

    public MainWindow()
    {
        InitializeComponent();
        pages = new UIElement[] { pageDash, pageScan, pageProc, pageStart, pageGame };
        isAdmin = IsAdministrator();

        procView = (ListCollectionView)CollectionViewSource.GetDefaultView(procs);
        procView.IsLiveSorting = true;
        procView.LiveSortingProperties.Add("Cpu"); procView.LiveSortingProperties.Add("Ram"); procView.LiveSortingProperties.Add("Name");
        procView.Filter = o =>
        {
            var q = tbSearch.Text.Trim();
            if (q.Length == 0) return true;
            var p = (ProcItem)o;
            return p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || p.Pid.ToString().Contains(q);
        };
        ApplySort("Cpu");
        dgProcs.ItemsSource = procView;
        dgStartup.ItemsSource = startupItems;
        icGames.ItemsSource = library.Games;

        timer.Interval = TimeSpan.FromSeconds(2);
        timer.Tick += async (_, _) => await TickAsync();
    }

    static bool IsAdministrator()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try { int v = 1; Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref v, 4); } catch { }
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        tbAdmin.Text = isAdmin ? "✔ اجرا با دسترسی Administrator" : "اجرا بدون Administrator (دمای CPU و بعضی موارد Startup نیاز به دسترسی دارند)";
        btnAdmin.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;
        tbHwNote.Text = isAdmin ? "" : "برای نمایش دمای CPU لازم است برنامه با Administrator اجرا شود. در صورت نبود سنسور، مقدار N/A نمایش داده می‌شود.";
        UpdateAccent();
        UpdateBoostInfo();
        await TickAsync();
        timer.Start();
    }

    void Window_Closing(object? sender, CancelEventArgs e) { timer.Stop(); hwSvc.Dispose(); }

    void Window_StateChanged(object? sender, EventArgs e)
        => timer.Interval = TimeSpan.FromSeconds(WindowState == WindowState.Minimized && session == null ? 6 : 2);

    // ───────────────────────── live update ─────────────────────────
    async Task TickAsync()
    {
        if (busy) return;
        busy = true;
        try
        {
            bool needHw = page == 4 || session != null;
            var res = await Task.Run(() =>
            {
                var s = meter.Read();
                var raw = procSvc.Sample(s.Cpu);
                HwSample? h = needHw ? hwSvc.Read() : null;
                return (s, raw, h);
            });
            Apply(res.s, res.raw, res.h);
        }
        catch (Exception ex) { Log.Write("tick: " + ex); }
        finally { busy = false; }
    }

    void Apply(SysSnapshot s, List<RawProc> raw, HwSample? h)
    {
        sys = s; lastRaw = raw; if (h != null) hw = h;
        cpuHistory.Add(s.Cpu); if (cpuHistory.Count > 30) cpuHistory.RemoveAt(0);

        var seen = new HashSet<int>();
        foreach (var r in raw)
        {
            seen.Add(r.Pid);
            if (map.TryGetValue(r.Pid, out var it))
            {
                if (it.StartKey == r.StartKey && it.Key == r.Key) { it.Update(r); continue; }
                procs.Remove(it);
            }
            var n = ProcItem.From(r);
            map[r.Pid] = n; procs.Add(n);
        }
        foreach (var pid in map.Keys.Where(k => !seen.Contains(k)).ToList()) { procs.Remove(map[pid]); map.Remove(pid); }

        // dashboard
        int apps = raw.Count(r => r.HasWindow);
        tbProcCount.Text = raw.Count.ToString();
        tbCpu.Text = $"{s.Cpu:F0} %";
        tbRam.Text = $"{s.RamUsedMB / 1024:F1} / {s.RamTotalMB / 1024:F1} GB ({s.RamPercent:F0}%)";
        tbApps.Text = apps.ToString();
        tbBg.Text = (raw.Count - apps).ToString();
        if (s.Cpu > 85 || s.RamPercent > 90) { tbHealth.Text = "سنگین"; tbHealth.Foreground = (Brush)FindResource("BadBrush"); }
        else if (s.Cpu > 60 || s.RamPercent > 80) { tbHealth.Text = "متوسط"; tbHealth.Foreground = (Brush)FindResource("WarnBrush"); }
        else { tbHealth.Text = "عالی"; tbHealth.Foreground = (Brush)FindResource("GoodBrush"); }
        tbCpuNow.Text = $"{s.Cpu:F0}%"; tbRamNow.Text = $"{s.RamPercent:F0}%";
        chartCpu.Push(s.Cpu); chartRam.Push(s.RamPercent);

        if (page == 2) tbProcInfo.Text = $"{procView.Count} از {procs.Count} پردازش نمایش داده می‌شود.";

        DetectGame(raw);
        if (page == 4 || session != null) UpdateGamingUi(raw);
    }

    // ───────────────────────── navigation ─────────────────────────
    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        SetPage(int.Parse((string)rb.Tag));
    }

    void SetPage(int idx)
    {
        page = idx;
        for (int i = 0; i < pages.Length; i++) pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
        pages[idx].BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        UpdateAccent();
        if (idx == 3) _ = RefreshStartupAsync();
        if (idx == 4 || idx == 2) _ = TickAsync();
    }

    void UpdateAccent()
    {
        bool red = page == 4 || session != null;
        var c = red ? Color.FromRgb(0xEF, 0x44, 0x44) : Color.FromRgb(0x3B, 0x82, 0xF6);
        Application.Current.Resources["AccentColor"] = c;
        Application.Current.Resources["AccentBrush"] = new SolidColorBrush(c);
        foreach (var b in new[] { btnScan, btnClean, btnScan2, btnClean2, btnBoost })
            b.Effect = new DropShadowEffect { Color = c, BlurRadius = 22, ShadowDepth = 0, Opacity = 0.5 };
    }

    void BtnAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "برنامه با دسترسی Administrator دوباره اجرا می‌شود. ادامه می‌دهید؟", "CPU Cleaner",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Exception ex) { MessageBox.Show(this, "اجرای مجدد انجام نشد (احتمالاً UAC لغو شد):\n" + ex.Message); }
    }

    // ───────────────────────── process list ─────────────────────────
    void ApplySort(string prop)
    {
        procView.SortDescriptions.Clear();
        procView.SortDescriptions.Add(new SortDescription(prop, prop == "Name" ? ListSortDirection.Ascending : ListSortDirection.Descending));
    }

    void Sort_Checked(object sender, RoutedEventArgs e)
    {
        if (procView == null) return;
        ApplySort(sender == rbSortRam ? "Ram" : sender == rbSortName ? "Name" : "Cpu");
    }

    void Search_Changed(object sender, TextChangedEventArgs e) => procView?.Refresh();

    void BtnDetails_Click(object sender, RoutedEventArgs e)
    {
        if (dgProcs.SelectedItem is not ProcItem p) { if (sender is Button) MessageBox.Show(this, "ابتدا یک پردازش را انتخاب کنید."); return; }
        var rows = new List<ReportRow>
        {
            new("نام", p.Name), new("PID", p.Pid.ToString()),
            new("مسیر فایل", p.Path ?? "قابل دسترسی نیست"),
            new("وضعیت ایمنی", p.LevelText), new("دلیل", p.Reason),
            new("مصرف CPU", $"{p.Cpu:F1} %"), new("مصرف RAM", $"{p.Ram:F0} MB"),
            new("عنوان پنجره", string.IsNullOrEmpty(p.Title) ? "—" : p.Title),
        };
        try
        {
            using var pr = Process.GetProcessById(p.Pid);
            try { rows.Add(new("زمان شروع", pr.StartTime.ToString("yyyy-MM-dd HH:mm:ss"))); } catch { }
            try { rows.Add(new("تعداد Thread", pr.Threads.Count.ToString())); } catch { }
            try { rows.Add(new("تعداد Handle", pr.HandleCount.ToString())); } catch { }
            try
            {
                if (p.Path != null)
                {
                    var vi = FileVersionInfo.GetVersionInfo(p.Path);
                    if (!string.IsNullOrEmpty(vi.CompanyName)) rows.Add(new("سازنده", vi.CompanyName!));
                    if (!string.IsNullOrEmpty(vi.FileDescription)) rows.Add(new("توضیح فایل", vi.FileDescription!));
                }
            }
            catch { }
        }
        catch { rows.Add(new("توجه", "این پردازش دیگر در حال اجرا نیست.")); }
        new ReportWindow("جزئیات پردازش", rows) { Owner = this }.ShowDialog();
    }

    async void BtnEndTask_Click(object sender, RoutedEventArgs e)
    {
        if (actionRunning) return;
        if (dgProcs.SelectedItem is not ProcItem p) { MessageBox.Show(this, "ابتدا یک پردازش را انتخاب کنید."); return; }
        if (!p.Closable)
        {
            MessageBox.Show(this, $"«{p.Name}» محافظت‌شده یا ناشناس است و بسته نمی‌شود.\n\nدلیل: {p.Reason}", "حفاظت سیستم",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this, $"برنامه «{p.Name}» بسته شود؟\n\nCPU: {p.Cpu:F1}%   RAM: {p.Ram:F0} MB\n\nابتدا درخواست بستن عادی پنجره ارسال می‌شود.",
                "تأیید", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var outcome = await RunWithLock(() => CloseFlowAsync(new List<ProcItem> { p }));
        if (outcome != null) ShowCloseReport("گزارش End Task", outcome);
    }

    // ───────────────────────── SCAN NOW ─────────────────────────
    async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (actionRunning) return;
        SetPageNav(1);
        tbScanSummary.Text = "در حال اسکن… (اندازه‌گیری مصرف واقعی در ۱٫۵ ثانیه)";
        List<RawProc> raw;
        try { raw = await RunWithLock(() => MeasureProcessesAsync()) ?? new(); }
        catch (Exception ex) { Log.Write("scan: " + ex); tbScanSummary.Text = "اسکن با خطا مواجه شد: " + ex.Message; return; }

        string Cat(RawProc r)
        {
            bool heavy = r.Cpu >= 10 || r.RamMB >= 500;
            return r.Level switch
            {
                SafetyLevel.App or SafetyLevel.Background => heavy ? "پرمصرف و قابل بستن" : "قابل بستن",
                SafetyLevel.Unknown => heavy ? "پرمصرف — ناشناس (Unknown)" : "ناشناس (Unknown)",
                _ => heavy ? "پرمصرف — سیستمی/محافظت‌شده" : "سیستمی/محافظت‌شده"
            };
        }
        var rows = raw.OrderByDescending(r => (r.Cpu >= 10 || r.RamMB >= 500) ? 1 : 0).ThenByDescending(r => r.Cpu).ThenByDescending(r => r.RamMB)
                      .Select(r => new ScanRow(r.Name, r.Pid, Math.Round(r.Cpu, 1), Math.Round(r.RamMB), Cat(r), r.Reason, r.Level)).ToList();
        dgScan.ItemsSource = rows;
        int heavyN = raw.Count(r => r.Cpu >= 10 || r.RamMB >= 500);
        int closable = raw.Count(r => r.Level is SafetyLevel.App or SafetyLevel.Background);
        int prot = raw.Count(r => r.Level is SafetyLevel.Critical or SafetyLevel.Service or SafetyLevel.Security);
        int unk = raw.Count(r => r.Level == SafetyLevel.Unknown);
        double closableRam = raw.Where(r => r.Level is SafetyLevel.App or SafetyLevel.Background).Sum(r => r.RamMB);
        tbScanSummary.Text = $"{raw.Count} پردازش بررسی شد  •  پرمصرف: {heavyN}  •  قابل بستن: {closable} ({closableRam:F0} MB RAM)  •  سیستمی/محافظت‌شده: {prot}  •  ناشناس: {unk}";
    }

    void SetPageNav(int idx)
    {
        var rb = new[] { navDash, navScan, navProc, navStart, navGame }[idx];
        if (rb.IsChecked != true) rb.IsChecked = true; else SetPage(idx);
    }

    static async Task<List<RawProc>> MeasureProcessesAsync()
    {
        return await Task.Run(async () =>
        {
            var svc = new ProcessService();
            var cpu = new CpuMeter(); cpu.Next();
            svc.Sample(0);
            await Task.Delay(1500);
            double total = cpu.Next();
            return svc.Sample(total);
        });
    }

    async Task<T?> RunWithLock<T>(Func<Task<T>> f)
    {
        actionRunning = true; Cursor = Cursors.Wait;
        try { return await f(); }
        finally { actionRunning = false; Cursor = null; }
    }

    // ───────────────────────── SMART CLEAN ─────────────────────────
    async void BtnClean_Click(object sender, RoutedEventArgs e)
    {
        if (actionRunning) return;
        List<RawProc> raw;
        try { raw = await RunWithLock(() => MeasureProcessesAsync()) ?? new(); }
        catch (Exception ex) { Log.Write("clean scan: " + ex); MessageBox.Show(this, ex.Message); return; }

        var cands = raw.Where(r => r.Level is SafetyLevel.App or SafetyLevel.Background && (r.Cpu >= 2 || r.RamMB >= 150))
                       .OrderByDescending(r => r.Cpu * 10 + r.RamMB / 50).Select(ProcItem.From).ToList();
        if (cands.Count == 0)
        {
            MessageBox.Show(this, "برنامه پرمصرف و قابل‌بستنی پیدا نشد. سیستم شما در وضعیت مناسبی است.", "SMART CLEAN");
            return;
        }
        var list = cands.Select(c => new SelectableProc(c, c.Cpu >= 5 || c.Ram >= 500, c.Reason)).ToList();
        var dlg = new SelectionWindow("SMART CLEAN",
            "این برنامه‌ها پرمصرف یا غیرضروری به نظر می‌رسند. نام و مصرف هر مورد نمایش داده شده است؛ فقط موارد تیک‌خورده و پس از تأیید شما بسته می‌شوند. ابتدا روش Close Main Window استفاده می‌شود.",
            list, null, "بستن موارد انتخاب‌شده") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var chosen = dlg.SelectedProcs.ToList();
        if (chosen.Count == 0) return;
        if (MessageBox.Show(this, $"{chosen.Count} برنامه بسته می‌شود:\n\n" + string.Join("\n", chosen.Select(c => $"• {c.Name}  (CPU {c.Cpu:F1}% / RAM {c.Ram:F0} MB)")) +
                "\n\nتأیید می‌کنید؟", "تأیید نهایی", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var outcome = await RunWithLock(() => CloseFlowAsync(chosen));
        if (outcome != null) ShowCloseReport("گزارش پاک‌سازی", outcome);
    }

    /// <summary>Graceful close first, End Process only after a second explicit confirmation. All numbers are measured.</summary>
    async Task<CloseOutcome> CloseFlowAsync(List<ProcItem> chosen)
    {
        double cpuBefore = cpuHistory.Count > 0 ? cpuHistory.TakeLast(3).Average() : sys.Cpu;
        double availBefore = Native.Memory().availMB;

        var (closed, failed) = await CleanService.CloseGracefullyAsync(chosen);

        if (failed.Count > 0)
        {
            string names = string.Join("\n", failed.Select(f => $"• {f.Name}  (CPU {f.Cpu:F1}% / RAM {f.Ram:F0} MB)"));
            var ans = MessageBox.Show(this,
                "این برنامه‌ها با روش عادی بسته نشدند (ممکن است کار ذخیره‌نشده داشته باشند یا پنجره‌ای نداشته باشند):\n\n" + names +
                "\n\nآیا با End Process به‌صورت اجباری بسته شوند؟ (داده‌های ذخیره‌نشده از بین می‌رود)",
                "تأیید مجدد End Process", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (ans == MessageBoxResult.Yes)
            {
                var (killed, still) = CleanService.ForceKill(failed);
                closed.AddRange(killed); failed = still;
            }
        }

        await Task.Delay(2500);
        double cpuAfter = await MeasureCpuAsync(3, 800);
        double availAfter = Native.Memory().availMB;
        int remaining; try { var all = Process.GetProcesses(); remaining = all.Length; foreach (var p in all) p.Dispose(); } catch { remaining = lastRaw.Count; }

        return new CloseOutcome(closed, failed, cpuBefore, cpuAfter, availAfter - availBefore, closed.Sum(c => c.Ram), remaining);
    }

    static Task<double> MeasureCpuAsync(int samples, int intervalMs) => Task.Run(async () =>
    {
        var m = new CpuMeter(); m.Next();
        double sum = 0;
        for (int i = 0; i < samples; i++) { await Task.Delay(intervalMs); sum += m.Next(); }
        return sum / samples;
    });

    List<ReportRow> OutcomeRows(CloseOutcome o)
    {
        var rows = new List<ReportRow>
        {
            new("تعداد برنامه‌های بسته‌شده", o.Closed.Count.ToString()),
            new("RAM آزادشده (اندازه‌گیری واقعی RAM آزاد سیستم)", $"{o.RamFreedMeasured:+0;-0;0} MB"),
            new("مجموع RAM آخرین مصرف برنامه‌های بسته‌شده", $"{o.RamClosedSum:F0} MB"),
            new("مصرف CPU قبل از عملیات", $"{o.CpuBefore:F1} %"),
            new("مصرف CPU بعد از عملیات", $"{o.CpuAfter:F1} %"),
            new("تعداد پردازش‌های باقی‌مانده", o.Remaining.ToString()),
        };
        if (o.Closed.Count > 0) rows.Add(new("برنامه‌های بسته‌شده", string.Join("، ", o.Closed.Select(c => c.Name))));
        if (o.Failed.Count > 0) rows.Add(new("بسته نشدند", string.Join("، ", o.Failed.Select(c => c.Name))));
        return rows;
    }

    void ShowCloseReport(string title, CloseOutcome o, IEnumerable<ReportRow>? extra = null, string? note = null)
    {
        var rows = OutcomeRows(o); if (extra != null) rows.AddRange(extra);
        new ReportWindow(title, rows, note ?? "همه اعداد از اطلاعات واقعی سیستم گرفته شده‌اند. تغییر RAM آزاد ممکن است تحت تأثیر سایر فعالیت‌های سیستم هم باشد.") { Owner = this }.ShowDialog();
    }

    // ───────────────────────── Startup manager ─────────────────────────
    async Task RefreshStartupAsync()
    {
        try
        {
            var list = await Task.Run(StartupService.ReadAll);
            startupItems.Clear(); foreach (var s in list) startupItems.Add(s);
            tbStartInfo.Text = $"{list.Count} مورد Startup پیدا شد ({list.Count(l => l.Enabled)} فعال).  غیرفعال کردن فقط پرچم اجرای خودکار را تغییر می‌دهد؛ فایل برنامه و ورودی Run حذف نمی‌شوند.";
        }
        catch (Exception ex) { Log.Write("startup: " + ex); }
    }

    void BtnStRefresh_Click(object s, RoutedEventArgs e) => _ = RefreshStartupAsync();

    void ToggleStartup(bool enable)
    {
        if (dgStartup.SelectedItem is not StartupEntry st) { MessageBox.Show(this, "ابتدا یک مورد را انتخاب کنید."); return; }
        if (!enable && MessageBox.Show(this, $"اجرای خودکار «{st.Name}» غیرفعال شود؟\n(فایل برنامه حذف نمی‌شود و هر زمان قابل فعال‌سازی مجدد است.)",
                "تأیید", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!StartupService.SetEnabled(st, enable, out var err)) MessageBox.Show(this, err, "Startup Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    void BtnStDisable_Click(object s, RoutedEventArgs e) => ToggleStartup(false);
    void BtnStEnable_Click(object s, RoutedEventArgs e) => ToggleStartup(true);

    // ───────────────────────── Gaming: detection / session ─────────────────────────
    static readonly string[] NotGameWords = { "launcher", "crash", "helper", "redist", "setup", "unins", "eac", "easyanticheat", "battleye", "service", "vc_redist", "dxsetup" };

    static bool LooksLikeGame(RawProc r)
    {
        if (r.Path == null || !r.HasWindow || r.Level is not (SafetyLevel.App or SafetyLevel.Background)) return false;
        string p = r.Path;
        bool inLib = p.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase)
                  || p.Contains(@"\GOG Galaxy\Games\", StringComparison.OrdinalIgnoreCase)
                  || p.Contains(@"\GOG Games\", StringComparison.OrdinalIgnoreCase)
                  || (p.Contains(@"\Epic Games\", StringComparison.OrdinalIgnoreCase) && !p.Contains(@"\Epic Games\Launcher\", StringComparison.OrdinalIgnoreCase));
        if (!inLib) return false;
        string f = Path.GetFileNameWithoutExtension(p);
        return !NotGameWords.Any(w => f.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    void DetectGame(List<RawProc> raw)
    {
        if (session != null)
        {
            if (!raw.Any(r => string.Equals(r.Path, session.Path, StringComparison.OrdinalIgnoreCase))) EndSession();
            return;
        }
        foreach (var r in raw)
        {
            if (r.Path == null || r.Level is SafetyLevel.Critical or SafetyLevel.Service or SafetyLevel.Security) continue;
            if (library.Contains(r.Path) || LooksLikeGame(r)) { StartSession(r); break; }
        }
    }

    void StartSession(RawProc r)
    {
        string name = library.Find(r.Path)?.Name ?? Path.GetFileNameWithoutExtension(r.Path ?? r.Name);
        session = new GameSession { Pid = r.Pid, Name = name, Path = r.Path!, Start = DateTime.Now };
        foreach (var c in new[] { chGCpu, chGGpu, chGRam, chGVram }) c.Clear();
        // Only what the user asked for: High priority if the checkbox is ticked. Nothing sensitive is touched automatically.
        string pr = "";
        if (chkHigh.IsChecked == true) pr = boost.SetHigh(r.Pid, name) ? " — اولویت High (طبق درخواست شما)" : " — تنظیم اولویت ممکن نشد";
        tbGameState.Text = $"GAMING MODE فعال — {name}{pr}";
        UpdateAccent(); UpdateBoostInfo();
        timer.Interval = TimeSpan.FromSeconds(2);
    }

    void UpdateGamingUi(List<RawProc> raw)
    {
        gCpu.Text = $"{sys.Cpu:F0} %";
        gRam.Text = $"{sys.RamPercent:F0} % ({sys.RamUsedMB / 1024:F1} GB)";
        gProcs.Text = raw.Count.ToString();
        string? gPath = session?.Path; string? gDir = gPath == null ? null : Path.GetDirectoryName(gPath);
        double bg = raw.Where(r => r.Level is SafetyLevel.App or SafetyLevel.Background
                                   && !(gDir != null && r.Path != null && r.Path.StartsWith(gDir, StringComparison.OrdinalIgnoreCase)))
                       .Sum(r => r.RamMB);
        gBgRam.Text = $"{bg:F0} MB";

        string T(double? v, string fmt) => v.HasValue ? string.Format(fmt, v.Value) : "N/A";
        gGpu.Text = T(hw.GpuLoad, "{0:F0} %");
        gCpuT.Text = T(hw.CpuTemp, "{0:F0} °C");
        gGpuT.Text = T(hw.GpuTemp, "{0:F0} °C");
        gVram.Text = hw.VramPercent.HasValue ? $"{hw.VramPercent.Value:F0} % ({hw.VramUsedMB!.Value:F0} MB)"
                   : hw.VramUsedMB.HasValue ? $"{hw.VramUsedMB.Value:F0} MB" : "N/A";

        chGCpu.Push(sys.Cpu); chGRam.Push(sys.RamPercent);
        if (hw.GpuLoad.HasValue) chGGpu.Push(hw.GpuLoad.Value);
        if (hw.VramPercent.HasValue) chGVram.Push(hw.VramPercent.Value);

        if (session != null)
        {
            session.Cpu.Add(sys.Cpu); session.Ram.Add(sys.RamPercent);
            if (hw.GpuLoad.HasValue) session.Gpu.Add(hw.GpuLoad.Value);
            if (hw.VramPercent.HasValue) session.Vram.Add(hw.VramPercent.Value);
            if (hw.CpuTemp.HasValue) session.CpuT.Add(hw.CpuTemp.Value);
            if (hw.GpuTemp.HasValue) session.GpuT.Add(hw.GpuTemp.Value);
        }
    }

    void EndSession()
    {
        var s = session; if (s == null) return;
        session = null;
        int restored = boost.RestorePriorities();       // temporary changes only
        tbGameState.Text = "GAMING MODE غیرفعال — منتظر اجرای بازی";
        UpdateAccent(); UpdateBoostInfo();

        string Stat(List<double> l, string unit) => l.Count == 0 ? "N/A" : $"میانگین {l.Average():F0}{unit} — حداکثر {l.Max():F0}{unit}";
        var d = DateTime.Now - s.Start;
        var rows = new List<ReportRow>
        {
            new("بازی", s.Name),
            new("مدت اجرا", $"{(int)d.TotalMinutes} دقیقه و {d.Seconds} ثانیه"),
            new("CPU", Stat(s.Cpu, " %")),
            new("GPU", Stat(s.Gpu, " %")),
            new("RAM", Stat(s.Ram, " %")),
            new("VRAM", Stat(s.Vram, " %")),
            new("دمای CPU", s.CpuT.Count == 0 ? "N/A" : $"میانگین {s.CpuT.Average():F0} — حداکثر {s.CpuT.Max():F0} °C"),
            new("دمای GPU", s.GpuT.Count == 0 ? "N/A" : $"میانگین {s.GpuT.Average():F0} — حداکثر {s.GpuT.Max():F0} °C"),
            new("FPS", "دریافت نشد (بدون عدد ساختگی)"),
            new("تنظیمات موقت بازگردانده‌شده", restored > 0 ? $"اولویت {restored} پردازش به حالت قبل برگشت" : "تغییر موقتی وجود نداشت"),
        };
        var closed = boost.Current?.Closed;
        string? extraText = closed is { Count: > 0 } ? "اجرای مجدد برنامه‌های بسته‌شده" : null;
        new ReportWindow("گزارش عملکرد بازی", rows,
            "Gaming Mode غیرفعال شد. آنتی‌ویروس، سرویس‌ها و تنظیمات امنیتی ویندوز در هیچ مرحله‌ای تغییر نکردند.",
            extraText, extraText == null ? null : () => RelaunchClosed()) { Owner = this }.Show();
    }

    // ───────────────────────── Gaming: boost / restore ─────────────────────────
    async void BtnBoost_Click(object sender, RoutedEventArgs e)
    {
        if (actionRunning) return;
        string? gDir = session == null ? null : Path.GetDirectoryName(session.Path);
        List<RawProc> raw;
        try { raw = await RunWithLock(() => MeasureProcessesAsync()) ?? new(); }
        catch (Exception ex) { Log.Write("boost scan: " + ex); MessageBox.Show(this, ex.Message); return; }

        var cands = raw.Where(r => r.Level is SafetyLevel.App or SafetyLevel.Background && (r.Cpu >= 1 || r.RamMB >= 80)
                                   && !(gDir != null && r.Path != null && r.Path.StartsWith(gDir, StringComparison.OrdinalIgnoreCase)))
                       .OrderByDescending(r => r.Cpu * 10 + r.RamMB / 50).Select(ProcItem.From).ToList();
        var list = cands.Select(c => new SelectableProc(c, c.Cpu >= 2 || c.Ram >= 250, c.Reason)).ToList();

        List<StartupEntry> st;
        try { st = await Task.Run(StartupService.ReadAll); } catch { st = new(); }
        var stList = st.Where(StartupService.IsSuggestable).Select(x => new SelectableStartup(x)).ToList();

        if (list.Count == 0 && stList.Count == 0)
        {
            MessageBox.Show(this, "مورد غیرضروری برای پیشنهاد پیدا نشد. سیستم برای بازی آماده است.", "BOOST FOR GAMING");
            return;
        }

        var dlg = new SelectionWindow("BOOST FOR GAMING",
            "برنامه‌های پس‌زمینه‌ای که می‌توانید برای آزاد شدن منابع ببندید و برنامه‌های Startup که می‌توانید برای دفعات بعد غیرفعال کنید. هیچ چیز بدون انتخاب و تأیید شما تغییر نمی‌کند و پردازش‌های حیاتی، سرویس‌ها و آنتی‌ویروس در فهرست نیستند.",
            list, stList, "اعمال انتخاب‌ها") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var chosenProcs = dlg.SelectedProcs.ToList();
        var chosenStart = dlg.SelectedStartups.ToList();
        if (chosenProcs.Count == 0 && chosenStart.Count == 0 && chkHigh.IsChecked != true) return;

        if (MessageBox.Show(this,
                $"برنامه‌هایی که بسته می‌شوند: {chosenProcs.Count}\nStartup هایی که غیرفعال می‌شوند: {chosenStart.Count}\n" +
                (chkHigh.IsChecked == true ? "اولویت بازی در صورت اجرا روی High تنظیم می‌شود.\n" : "") +
                "\nتنظیمات قبلی ذخیره می‌شود تا قابل بازگردانی باشد. ادامه می‌دهید؟",
                "تأیید", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var snap = boost.Ensure(session?.Name);
        var extra = new List<ReportRow>();

        // 1) priority (only when asked and a game is running)
        if (chkHigh.IsChecked == true)
        {
            if (session != null) extra.Add(new("اولویت بازی", boost.SetHigh(session.Pid, session.Name) ? "High (قابل بازگردانی)" : "تنظیم نشد"));
            else extra.Add(new("اولویت بازی", "بازی در حال اجرا نیست؛ پس از اجرای بازی خودکار روی High تنظیم می‌شود"));
        }

        // 2) startup (reversible)
        var errs = new List<string>(); int disabled = 0;
        foreach (var s in chosenStart)
        {
            if (StartupService.SetEnabled(s, false, out var err)) { snap.DisabledStartup.Add(s.Key); disabled++; }
            else errs.Add($"{s.Name}: {err}");
        }
        if (chosenStart.Count > 0) extra.Add(new("Startup غیرفعال‌شده", $"{disabled} از {chosenStart.Count}" + (errs.Count > 0 ? "\n" + string.Join("\n", errs) : "")));

        // 3) close apps
        CloseOutcome? outcome = null;
        if (chosenProcs.Count > 0)
        {
            outcome = await RunWithLock(() => CloseFlowAsync(chosenProcs));
            if (outcome != null)
                foreach (var c in outcome.Closed.Where(c => c.Path != null))
                    snap.Closed.Add(new ClosedApp { Name = c.Name, Path = c.Path! });
        }
        boost.Save(); UpdateBoostInfo();

        if (outcome != null) ShowCloseReport("گزارش BOOST FOR GAMING", outcome, extra,
            "تنظیمات قبلی ذخیره شد. با دکمه «بازگردانی» یا پایان بازی می‌توانید همه‌چیز را برگردانید.");
        else new ReportWindow("گزارش BOOST FOR GAMING", extra.Count > 0 ? extra : new List<ReportRow> { new("نتیجه", "تغییری اعمال نشد") }) { Owner = this }.ShowDialog();
    }

    void UpdateBoostInfo()
    {
        if (boost.HasPending)
        {
            var c = boost.Current!;
            tbBoostInfo.Text = $"تنظیمات ذخیره‌شده از {c.Time:yyyy-MM-dd HH:mm}: اولویت‌ها {c.Priorities.Count}، برنامه‌های بسته‌شده {c.Closed.Count}، Startup غیرفعال‌شده {c.DisabledStartup.Count}. با دکمه بازگردانی همه برمی‌گردند.";
            btnRestore.IsEnabled = true;
        }
        else
        {
            tbBoostInfo.Text = "BOOST فقط پیشنهاد می‌دهد؛ هیچ برنامه‌ای بدون تأیید شما بسته نمی‌شود و پردازش‌های حیاتی ویندوز/آنتی‌ویروس هرگز دست نمی‌خورند.";
            btnRestore.IsEnabled = false;
        }
    }

    void RelaunchClosed()
    {
        var c = boost.Current; if (c == null) return;
        foreach (var a in c.Closed.ToList())
        {
            try
            {
                if (File.Exists(a.Path))
                    Process.Start(new ProcessStartInfo(a.Path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(a.Path) ?? "" });
            }
            catch (Exception ex) { Log.Write("relaunch: " + ex.Message); }
        }
        c.Closed.Clear(); boost.Save(); UpdateBoostInfo();
    }

    async void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        var c = boost.Current; if (c == null) return;
        if (MessageBox.Show(this, $"بازگردانی انجام شود؟\n\n• اولویت‌ها: {c.Priorities.Count}\n• اجرای مجدد برنامه‌های بسته‌شده: {c.Closed.Count}\n• فعال‌سازی مجدد Startup ها: {c.DisabledStartup.Count}",
                "بازگردانی", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        int pr = boost.RestorePriorities();
        int re = 0;
        if (c.DisabledStartup.Count > 0)
        {
            var all = await Task.Run(StartupService.ReadAll);
            foreach (var key in c.DisabledStartup.ToList())
            {
                var st = all.FirstOrDefault(x => x.Key == key);
                if (st != null && StartupService.SetEnabled(st, true, out _)) { c.DisabledStartup.Remove(key); re++; }
            }
        }
        int launched = c.Closed.Count;
        RelaunchClosed();
        boost.Save(); UpdateBoostInfo();
        _ = RefreshStartupAsync();
        MessageBox.Show(this, $"بازگردانی انجام شد.\nاولویت‌ها: {pr}  •  Startup فعال‌شده: {re}  •  برنامه اجراشده مجدد: {launched}", "بازگردانی");
    }

    // ───────────────────────── Gaming: launcher ─────────────────────────
    void BtnAddGame_Click(object sender, RoutedEventArgs e)
    {
        var w = new AddGameWindow { Owner = this };
        if (w.ShowDialog() != true || w.Result == null) return;
        if (library.Contains(w.Result.ExePath)) { MessageBox.Show(this, "این بازی قبلاً اضافه شده است."); return; }
        library.Games.Add(w.Result); library.Save();
    }

    void GameCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not GameEntry g) return;
        if (!File.Exists(g.ExePath)) { MessageBox.Show(this, "فایل بازی پیدا نشد:\n" + g.ExePath, "Game Launcher"); return; }
        try
        {
            Process.Start(new ProcessStartInfo(g.ExePath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(g.ExePath) ?? "" });
        }
        catch (Exception ex) { MessageBox.Show(this, "اجرای بازی ممکن نشد:\n" + ex.Message, "Game Launcher"); }
    }

    void GameRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not GameEntry g) return;
        if (MessageBox.Show(this, $"«{g.Name}» از لیست حذف شود؟\n(فایل‌های بازی حذف نمی‌شوند.)", "حذف از لیست",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        library.Games.Remove(g); library.Save();
    }
}
