using System.Diagnostics;
using System.Management;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace CpuCleaner.Core;

// ───────────────────────── CPU / RAM ─────────────────────────
public sealed class CpuMeter
{
    ulong pi, pk, pu; bool first = true;
    public double Next()
    {
        if (!Native.SystemTimes(out var i, out var k, out var u)) return 0;
        double r = 0;
        if (!first)
        {
            double dIdle = i - pi, dTot = (k - pk) + (u - pu);
            r = dTot <= 0 ? 0 : Math.Clamp((dTot - dIdle) * 100.0 / dTot, 0, 100);
        }
        pi = i; pk = k; pu = u; first = false;
        return r;
    }
}

public sealed class SystemMeter
{
    readonly CpuMeter cpu = new();
    public SysSnapshot Read()
    {
        double c = cpu.Next();
        var (total, avail) = Native.Memory();
        double used = total - avail;
        return new SysSnapshot(c, used, total, avail, total > 0 ? used / total * 100 : 0);
    }
}

// ───────────────────────── Safety ─────────────────────────
public static class SafetyClassifier
{
    static readonly HashSet<string> Critical = new(StringComparer.OrdinalIgnoreCase)
    {
        "system","idle","system idle process","registry","memory compression","secure system","smss","csrss","wininit",
        "winlogon","services","lsass","lsaiso","svchost","explorer","dwm","fontdrvhost","sihost","ctfmon","audiodg",
        "spoolsv","wmiprvse","wudfhost","dllhost","conhost","taskhostw","runtimebroker","searchindexer","searchhost",
        "startmenuexperiencehost","shellexperiencehost","textinputhost","applicationframehost","lockapp","logonui",
        "userinit","backgroundtaskhost","smartscreen","sgrmbroker","unsecapp","wlanext","dashost","dwminit","fontdrvhost",
        "msdtc","vmcompute","vmms","winlogon","werfault","taskmgr","systemsettings","ntoskrnl"
    };
    static readonly HashSet<string> Security = new(StringComparer.OrdinalIgnoreCase)
    {
        "msmpeng","nissrv","securityhealthservice","securityhealthsystray","msseces","mpdefendercoreservice",
        "mpcmdrun","mssense","sense","smartscreen","windowsdefender"
    };

    public static void Classify(RawProc r, HashSet<int> servicePids, bool servicesKnown, int mySession, string winDir)
    {
        string? path = r.Path;
        if (r.Pid == Environment.ProcessId) { Set(r, SafetyLevel.Critical, "این برنامه است"); return; }
        if (r.Pid <= 4 || Critical.Contains(r.Key)) { Set(r, SafetyLevel.Critical, "پردازش حیاتی ویندوز؛ هرگز بسته نمی‌شود"); return; }
        if (Security.Contains(r.Key) || (path != null && (path.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase)
                                       || path.Contains("Windows Security", StringComparison.OrdinalIgnoreCase)
                                       || path.Contains("Microsoft Security Client", StringComparison.OrdinalIgnoreCase))))
        { Set(r, SafetyLevel.Security, "ابزار امنیتی؛ هرگز بسته نمی‌شود"); return; }
        if (path == null) { Set(r, SafetyLevel.Unknown, "مسیر فایل قابل خواندن نیست؛ ایمنی تشخیص داده نشد"); return; }
        if (servicePids.Contains(r.Pid)) { Set(r, SafetyLevel.Service, "این پردازش یک سرویس ویندوز را اجرا می‌کند"); return; }
        if (path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) { Set(r, SafetyLevel.Critical, "فایل داخل پوشه ویندوز است"); return; }
        if (r.Session != mySession) { Set(r, SafetyLevel.Unknown, "متعلق به نشست (Session) دیگری است"); return; }
        if (r.HasWindow) { Set(r, SafetyLevel.App, "برنامه‌ای که کاربر اجرا کرده و پنجره دارد"); return; }
        if (!servicesKnown) { Set(r, SafetyLevel.Unknown, "فهرست سرویس‌ها در دسترس نبود؛ برای ایمنی Unknown شد"); return; }
        Set(r, SafetyLevel.Background, "برنامه پس‌زمینه کاربر (بدون پنجره و بدون سرویس)");
    }
    static void Set(RawProc r, SafetyLevel l, string reason) { r.Level = l; r.Reason = reason; }
}

// ───────────────────────── Process sampling ─────────────────────────
public sealed class ProcessService
{
    readonly Dictionary<int, (ulong cpu, long ts, ulong start)> prev = new();
    readonly Dictionary<int, (ulong start, string? path)> pathCache = new();
    HashSet<int> servicePids = new(); bool servicesKnown; DateTime lastSvc = DateTime.MinValue;
    readonly int cores = Environment.ProcessorCount;
    readonly string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    readonly int mySession = Process.GetCurrentProcess().SessionId;

    void RefreshServices()
    {
        if ((DateTime.UtcNow - lastSvc).TotalSeconds < 20) return;
        lastSvc = DateTime.UtcNow;
        try
        {
            var set = new HashSet<int>();
            using var s = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Service WHERE State='Running'");
            foreach (ManagementBaseObject o in s.Get())
            {
                using (o) { if (o["ProcessId"] is uint id && id > 0) set.Add((int)id); }
            }
            servicePids = set; servicesKnown = set.Count > 0;
        }
        catch (Exception ex) { Log.Write("services: " + ex.Message); }
    }

    public List<RawProc> Sample(double totalCpu)
    {
        RefreshServices();
        var windows = Native.VisibleWindows();
        var winByPid = new Dictionary<int, WinInfo>();
        foreach (var w in windows) winByPid.TryAdd(w.Pid, w);
        int fgPid = Native.ForegroundPid();

        var result = new List<RawProc>(320);
        var alive = new HashSet<int>();
        long ts = Stopwatch.GetTimestamp();

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                int pid; string pname; double ramMb; int session;
                try { pid = p.Id; pname = p.ProcessName; ramMb = p.WorkingSet64 / 1048576.0; session = p.SessionId; }
                catch { continue; }
                alive.Add(pid);

                bool wantPath = !pathCache.TryGetValue(pid, out var pc);
                bool ok = Native.QueryProcess(pid, wantPath, out ulong cpu, out ulong start, out string? path);
                if (wantPath) pathCache[pid] = (start, path);
                else
                {
                    if (ok && pc.start != start && start != 0)
                    {
                        Native.QueryProcess(pid, true, out _, out _, out path);
                        pathCache[pid] = (start, path);
                    }
                    else path = pc.path;
                }

                double pct = 0;
                if (pid == 0) pct = Math.Max(0, 100 - totalCpu);
                else if (ok)
                {
                    if (prev.TryGetValue(pid, out var pv) && pv.start == start)
                    {
                        double dWall = (ts - pv.ts) * 1e7 / Stopwatch.Frequency;
                        double dCpu = (double)cpu - (double)pv.cpu;
                        if (dWall > 0) pct = Math.Clamp(dCpu / dWall / cores * 100.0, 0, 100);
                    }
                    prev[pid] = (cpu, ts, start);
                }

                winByPid.TryGetValue(pid, out var win);
                string display = pid == 0 ? "System Idle Process"
                    : path != null ? Path.GetFileName(path)
                    : (pname is "System" or "Registry" or "Memory Compression" or "Secure System") ? pname : pname + ".exe";

                var r = new RawProc
                {
                    Pid = pid, Name = display, Key = pid == 0 ? "idle" : pname.ToLowerInvariant(), Path = path,
                    StartKey = start, Cpu = pct, RamMB = ramMb, Session = session,
                    HasWindow = win != null, Title = win?.Title ?? "", Foreground = pid == fgPid,
                    Hung = win != null && Native.IsHung(win.Hwnd)
                };
                SafetyClassifier.Classify(r, servicePids, servicesKnown, mySession, winDir);
                result.Add(r);
            }
        }
        foreach (var k in prev.Keys.Where(k => !alive.Contains(k)).ToList()) prev.Remove(k);
        foreach (var k in pathCache.Keys.Where(k => !alive.Contains(k)).ToList()) pathCache.Remove(k);
        return result;
    }
}

// ───────────────────────── Closing processes ─────────────────────────
public static class CleanService
{
    static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    static bool Allowed(ProcItem it)
    {
        if (!it.Closable || it.Pid == Environment.ProcessId) return false;
        // Re-verify right before acting: path must still be readable and outside the Windows folder.
        if (!Native.QueryProcess(it.Pid, true, out _, out _, out var path)) return true; // already gone / handled by Open()
        return path != null && !path.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase);
    }

    static Process? Open(ProcItem it)
    {
        try
        {
            var p = Process.GetProcessById(it.Pid);
            if (!string.Equals(p.ProcessName, it.Key, StringComparison.OrdinalIgnoreCase)) { p.Dispose(); return null; }
            if (it.StartKey != 0 && Native.QueryProcess(it.Pid, false, out _, out var st, out _) && st != it.StartKey) { p.Dispose(); return null; }
            return p;
        }
        catch { return null; }
    }

    /// <summary>Step 1 – "Close Main Window" (WM_CLOSE). Nothing is killed here.</summary>
    public static async Task<(List<ProcItem> closed, List<ProcItem> failed)> CloseGracefullyAsync(IEnumerable<ProcItem> items)
    {
        var closed = new List<ProcItem>(); var failed = new List<ProcItem>();
        foreach (var it in items)
        {
            if (!Allowed(it)) { failed.Add(it); continue; }
            using var p = Open(it);
            if (p == null) { closed.Add(it); continue; }
            if (Native.PostCloseToWindows(it.Pid) == 0) { failed.Add(it); continue; }
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200);
                try { p.Refresh(); if (p.HasExited) break; } catch { break; }
            }
            bool exited; try { exited = p.HasExited; } catch { exited = false; }
            (exited ? closed : failed).Add(it);
        }
        return (closed, failed);
    }

    /// <summary>Step 2 – End Process. Only called after a second explicit confirmation from the user.</summary>
    public static (List<ProcItem> killed, List<ProcItem> failed) ForceKill(IEnumerable<ProcItem> items)
    {
        var killed = new List<ProcItem>(); var failed = new List<ProcItem>();
        foreach (var it in items)
        {
            if (!Allowed(it)) { failed.Add(it); continue; }
            using var p = Open(it);
            if (p == null) { killed.Add(it); continue; }
            try { p.Kill(); p.WaitForExit(3000); killed.Add(it); }
            catch (Exception ex) { Log.Write($"kill {it.Name}: {ex.Message}"); failed.Add(it); }
        }
        return (killed, failed);
    }
}

// ───────────────────────── Hardware (GPU / temperatures) ─────────────────────────
public sealed class HardwareService : IDisposable
{
    Computer? pc; bool tried;

    void Init()
    {
        tried = true;
        try { pc = new Computer { IsCpuEnabled = true, IsGpuEnabled = true }; pc.Open(); }
        catch (Exception ex) { Log.Write("hw: " + ex.Message); pc = null; }
    }

    static int GpuPrio(HardwareType t) => t is HardwareType.GpuNvidia or HardwareType.GpuAmd ? 2 : t == HardwareType.GpuIntel ? 1 : 0;

    static IEnumerable<ISensor> All(IHardware h)
    {
        h.Update();
        foreach (var s in h.Sensors) yield return s;
        foreach (var sub in h.SubHardware)
        {
            sub.Update();
            foreach (var s in sub.Sensors) yield return s;
        }
    }

    public HwSample Read()
    {
        if (!tried) Init();
        if (pc == null) return HwSample.Empty;
        double? cpuT = null, gLoad = null, gTemp = null, vUsed = null, vTotal = null;
        try
        {
            IHardware? gpu = null;
            foreach (var hw in pc.Hardware)
            {
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    var temps = All(hw).Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue).ToList();
                    var pick = temps.FirstOrDefault(s => s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)
                                                      || s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase)
                                                      || s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase));
                    if (pick != null) cpuT = pick.Value;
                    else if (temps.Count > 0) cpuT = temps.Max(s => s.Value!.Value);
                }
                else if (GpuPrio(hw.HardwareType) > 0 && (gpu == null || GpuPrio(hw.HardwareType) > GpuPrio(gpu.HardwareType)))
                    gpu = hw;
            }
            if (gpu != null)
            {
                var sens = All(gpu).Where(s => s.Value.HasValue).ToList();
                double? Find(SensorType t, params string[] names)
                {
                    foreach (var n in names)
                    {
                        var s = sens.FirstOrDefault(x => x.SensorType == t && x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                        if (s != null) return s.Value;
                    }
                    return null;
                }
                gLoad = Find(SensorType.Load, "GPU Core", "D3D 3D") ?? sens.FirstOrDefault(s => s.SensorType == SensorType.Load)?.Value;
                gTemp = Find(SensorType.Temperature, "GPU Core", "GPU Hot Spot") ?? sens.FirstOrDefault(s => s.SensorType == SensorType.Temperature)?.Value;
                vUsed = Find(SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used", "D3D Shared Memory Used");
                vTotal = Find(SensorType.SmallData, "GPU Memory Total", "D3D Dedicated Memory Total", "D3D Shared Memory Total");
            }
        }
        catch (Exception ex) { Log.Write("hw read: " + ex.Message); }
        return new HwSample(cpuT, gLoad, gTemp, vUsed, vTotal, true);
    }

    public void Dispose() { try { pc?.Close(); } catch { } }
}

// ───────────────────────── Startup manager (reversible) ─────────────────────────
public static class StartupService
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Run32Key = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    static (RegistryKey root, string sub) ApprovedKey(StartupSource s) => s switch
    {
        StartupSource.UserRun => (Registry.CurrentUser, Approved + "Run"),
        StartupSource.MachineRun => (Registry.LocalMachine, Approved + "Run"),
        StartupSource.MachineRun32 => (Registry.LocalMachine, Approved + "Run32"),
        StartupSource.UserFolder => (Registry.CurrentUser, Approved + "StartupFolder"),
        _ => (Registry.LocalMachine, Approved + "StartupFolder")
    };

    static bool IsEnabled(StartupSource s, string valueName)
    {
        try
        {
            var (root, sub) = ApprovedKey(s);
            using var k = root.OpenSubKey(sub);
            if (k?.GetValue(valueName) is byte[] b && b.Length > 0) return (b[0] & 1) == 0;
        }
        catch { }
        return true;
    }

    static string? ExtractExe(string cmd)
    {
        try
        {
            cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (cmd.StartsWith('"')) { int e = cmd.IndexOf('"', 1); return e > 1 ? cmd[1..e] : null; }
            int i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? cmd[..(i + 4)] : cmd.Split(' ')[0];
        }
        catch { return null; }
    }

    static string? ShortcutTarget(string lnk)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return null;
            dynamic shell = Activator.CreateInstance(t)!;
            dynamic sc = shell.CreateShortcut(lnk);
            string target = sc.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch { return null; }
    }

    static IEnumerable<StartupEntry> ReadRun(RegistryKey root, string sub, StartupSource src)
    {
        var list = new List<StartupEntry>();
        try
        {
            using var k = root.OpenSubKey(sub);
            if (k == null) return list;
            foreach (var n in k.GetValueNames())
            {
                string cmd = k.GetValue(n)?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(n) && string.IsNullOrWhiteSpace(cmd)) continue;
                list.Add(new StartupEntry
                {
                    Name = n, ValueName = n, Command = cmd, ExePath = ExtractExe(cmd), Source = src,
                    Enabled = IsEnabled(src, n)
                });
            }
        }
        catch (Exception ex) { Log.Write("startup read: " + ex.Message); }
        return list;
    }

    static IEnumerable<StartupEntry> ReadFolder(string dir, StartupSource src)
    {
        var list = new List<StartupEntry>();
        try
        {
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir))
            {
                var fn = Path.GetFileName(f);
                if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                string target = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? (ShortcutTarget(f) ?? f) : f;
                list.Add(new StartupEntry
                {
                    Name = Path.GetFileNameWithoutExtension(f), ValueName = fn, Command = f, ExePath = target,
                    Source = src, Enabled = IsEnabled(src, fn)
                });
            }
        }
        catch (Exception ex) { Log.Write("startup folder: " + ex.Message); }
        return list;
    }

    public static List<StartupEntry> ReadAll()
    {
        var all = new List<StartupEntry>();
        all.AddRange(ReadRun(Registry.CurrentUser, RunKey, StartupSource.UserRun));
        all.AddRange(ReadRun(Registry.LocalMachine, RunKey, StartupSource.MachineRun));
        all.AddRange(ReadRun(Registry.LocalMachine, Run32Key, StartupSource.MachineRun32));
        all.AddRange(ReadFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupSource.UserFolder));
        all.AddRange(ReadFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupSource.CommonFolder));
        return all.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Uses the same "StartupApproved" flag Task Manager uses. The program file and the Run entry are never deleted.</summary>
    public static bool SetEnabled(StartupEntry e, bool enable, out string error)
    {
        error = "";
        try
        {
            var (root, sub) = ApprovedKey(e.Source);
            using var k = root.CreateSubKey(sub, true);
            if (k == null) { error = "کلید رجیستری باز نشد."; return false; }
            var data = new byte[12];
            if (enable) data[0] = 2;
            else { data[0] = 3; BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4); }
            k.SetValue(e.ValueName, data, RegistryValueKind.Binary);
            e.Enabled = enable;
            return true;
        }
        catch (UnauthorizedAccessException) { error = "برای تغییر این مورد باید برنامه را با دسترسی Administrator اجرا کنید."; return false; }
        catch (System.Security.SecurityException) { error = "برای تغییر این مورد باید برنامه را با دسترسی Administrator اجرا کنید."; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>Startup items that are reasonable to suggest turning off (never security / Windows ones).</summary>
    public static bool IsSuggestable(StartupEntry e)
    {
        string probe = (e.Name + " " + e.Command).ToLowerInvariant();
        string[] protectedWords = { "securityhealth", "defender", "antivirus", "antimalware", "windows security", "ctfmon" };
        if (protectedWords.Any(probe.Contains)) return false;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (e.ExePath != null && e.ExePath.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return false;
        return e.Enabled;
    }
}

// ───────────────────────── Game library ─────────────────────────
public sealed class GameLibrary
{
    static string FilePath => Path.Combine(Log.Dir, "games.json");
    public System.Collections.ObjectModel.ObservableCollection<GameEntry> Games { get; } = new();

    public static GameLibrary Load()
    {
        var lib = new GameLibrary();
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<GameEntry>>(File.ReadAllText(FilePath));
                if (list != null) foreach (var g in list) lib.Games.Add(g);
            }
        }
        catch (Exception ex) { Log.Write("games load: " + ex.Message); }
        return lib;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Games.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write("games save: " + ex.Message); }
    }

    public bool Contains(string? exe) => exe != null && Games.Any(g => string.Equals(g.ExePath, exe, StringComparison.OrdinalIgnoreCase));
    public GameEntry? Find(string? exe) => exe == null ? null : Games.FirstOrDefault(g => string.Equals(g.ExePath, exe, StringComparison.OrdinalIgnoreCase));
}

// ───────────────────────── Boost snapshot / restore ─────────────────────────
public sealed class BoostService
{
    static string FilePath => Path.Combine(Log.Dir, "boost_snapshot.json");
    public BoostSnapshot? Current { get; private set; }

    public BoostService()
    {
        try { if (File.Exists(FilePath)) Current = JsonSerializer.Deserialize<BoostSnapshot>(File.ReadAllText(FilePath)); }
        catch (Exception ex) { Log.Write("snapshot load: " + ex.Message); }
    }

    public bool HasPending => Current != null && (Current.Priorities.Count + Current.Closed.Count + Current.DisabledStartup.Count) > 0;

    public BoostSnapshot Ensure(string? game) => Current ??= new BoostSnapshot { Time = DateTime.Now, Game = game };

    public void Save()
    {
        try
        {
            if (Current == null || !HasPending) { if (File.Exists(FilePath)) File.Delete(FilePath); if (!HasPending) Current = null; return; }
            Directory.CreateDirectory(Log.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write("snapshot save: " + ex.Message); }
    }

    public bool SetHigh(int pid, string game)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var orig = p.PriorityClass;
            if (orig is ProcessPriorityClass.High or ProcessPriorityClass.RealTime) return true;
            Native.QueryProcess(pid, false, out _, out var start, out _);
            p.PriorityClass = ProcessPriorityClass.High;
            Ensure(game).Priorities.Add(new PriorityChange { Pid = pid, Name = p.ProcessName, StartKey = start, Original = orig.ToString() });
            Save();
            return true;
        }
        catch (Exception ex) { Log.Write("priority: " + ex.Message); return false; }
    }

    public int RestorePriorities()
    {
        if (Current == null) return 0;
        int n = 0;
        foreach (var c in Current.Priorities.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(c.Pid);
                if (!string.Equals(p.ProcessName, c.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (Native.QueryProcess(c.Pid, false, out _, out var st, out _) && c.StartKey != 0 && st != c.StartKey) continue;
                p.PriorityClass = Enum.Parse<ProcessPriorityClass>(c.Original);
                n++;
            }
            catch { /* process already exited – nothing to restore */ }
        }
        Current.Priorities.Clear();
        Save();
        return n;
    }

    public void Clear() { Current = null; try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { } }
}
