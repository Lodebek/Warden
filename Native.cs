using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Warden;

static class Native
{
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    // Reads the caption Windows already has cached, without messaging the (possibly hung) window.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int InternalGetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);
    // Undocumented but exported since Vista: maps Windows' "(Not Responding)" ghost window,
    // which belongs to dwm.exe, back to the frozen app window it stands in for.
    [DllImport("user32.dll")] static extern IntPtr HungWindowFromGhostWindow(IntPtr hwndGhost);
    static bool _ghostApiMissing;

    static IntPtr RealWindowForGhost(IntPtr ghost)
    {
        if (_ghostApiMissing) return IntPtr.Zero;
        try { return HungWindowFromGhostWindow(ghost); }
        catch (EntryPointNotFoundException) { _ghostApiMissing = true; return IntPtr.Zero; }
    }

    public sealed record HungWindow(int Pid, string Title);

    /// <summary>Top-level, titled, visible windows whose app has stopped pumping messages.</summary>
    public static List<HungWindow> FindHungWindows()
    {
        var found = new Dictionary<int, string>();
        int self = Environment.ProcessId;
        // Ghost windows belong to dwm.exe. One that can't be mapped back to its app must not be
        // reported as "dwm is not responding": the frozen app's own window is reported anyway.
        var dwm = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("dwm")) using (p) dwm.Add((uint)p.Id);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || !IsHungAppWindow(hWnd)) return true;

            var cls = new StringBuilder(64);
            GetClassName(hWnd, cls, cls.Capacity);
            if (cls.ToString() == "Ghost")
            {
                hWnd = RealWindowForGhost(hWnd);
                if (hWnd == IntPtr.Zero) return true;
            }

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == self || dwm.Contains(pid)) return true;

            var text = new StringBuilder(256);
            InternalGetWindowText(hWnd, text, text.Capacity);
            var title = text.ToString().Trim();
            if (title.Length > 0) found.TryAdd((int)pid, title);
            return true;
        }, IntPtr.Zero);

        return found.Select(kv => new HungWindow(kv.Key, kv.Value)).ToList();
    }
}
