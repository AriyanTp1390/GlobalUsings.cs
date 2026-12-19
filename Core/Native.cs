using System.Runtime.InteropServices;
using System.Text;

namespace CpuCleaner.Core;

public sealed record WinInfo(IntPtr Hwnd, int Pid, string Title);

public static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct FT
    {
        public uint Low; public uint High;
        public ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    public sealed class MemStatus
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MemStatus));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                     ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out FT idle, out FT kernel, out FT user);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out FT c, out FT e, out FT k, out FT u);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx([In, Out] MemStatus s);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    const uint QUERY_LIMITED = 0x1000;
    const uint WM_CLOSE = 0x0010;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x80;
    const int WS_EX_APPWINDOW = 0x40000;

    public static bool SystemTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        bool ok = GetSystemTimes(out var i, out var k, out var u);
        idle = i.Value; kernel = k.Value; user = u.Value;
        return ok;
    }

    public static (double totalMB, double availMB) Memory()
    {
        var m = new MemStatus();
        if (!GlobalMemoryStatusEx(m)) return (0, 0);
        return (m.ullTotalPhys / 1048576.0, m.ullAvailPhys / 1048576.0);
    }

    /// <summary>Limited-rights query that also works for most elevated processes.</summary>
    public static bool QueryProcess(int pid, bool wantPath, out ulong cpu100ns, out ulong startKey, out string? path)
    {
        cpu100ns = 0; startKey = 0; path = null;
        IntPtr h = OpenProcess(QUERY_LIMITED, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (GetProcessTimes(h, out var c, out _, out var k, out var u))
            {
                cpu100ns = k.Value + u.Value;
                startKey = c.Value;
            }
            if (wantPath)
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size)) path = sb.ToString(0, size);
            }
            return true;
        }
        finally { CloseHandle(h); }
    }

    public static int ForegroundPid()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(h, out int pid);
        return pid;
    }

    public static bool IsHung(IntPtr h) { try { return IsHungAppWindow(h); } catch { return false; } }

    public static List<WinInfo> VisibleWindows()
    {
        var list = new List<WinInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
            int ex = GetWindowLong(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            if (DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            GetWindowThreadProcessId(h, out int pid);
            list.Add(new WinInfo(h, pid, sb.ToString()));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Politely asks every visible window of the process to close (same as clicking X).</summary>
    public static int PostCloseToWindows(int pid)
    {
        int n = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out int p);
            if (p == pid && IsWindowVisible(h)) { if (PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) n++; }
            return true;
        }, IntPtr.Zero);
        return n;
    }
}

public static class Log
{
    static readonly object gate = new();
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CPUCleaner");
    public static void Write(string msg)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Dir);
                var f = Path.Combine(Dir, "log.txt");
                if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
