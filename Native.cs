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

    // ---- open app windows, for the list Warden reopens after a restart ----

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPLACEMENT { public int Length, Flags, ShowCmd; public POINT Min, Max; public RECT Normal; }

    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint size);

    public sealed record AppWindow(IntPtr Handle, int Pid, string Title, Rectangle Bounds, string State);

    /// <summary>The windows a person would call "open apps": visible, titled, top-level, not tool windows.</summary>
    public static List<AppWindow> AppWindows()
    {
        const uint GW_OWNER = 4;
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        var list = new List<AppWindow>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;
            long ex = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
            if ((ex & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0) return true;

            var text = new StringBuilder(256);
            InternalGetWindowText(hWnd, text, text.Capacity);
            var title = text.ToString().Trim();
            if (title.Length == 0) return true;

            string state = IsIconic(hWnd) ? "minimized" : IsZoomed(hWnd) ? "maximized" : "normal";
            var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            RECT r;
            // A minimized window sits far off-screen; where it comes back to is the useful place.
            if (state == "minimized" && GetWindowPlacement(hWnd, ref placement)) r = placement.Normal;
            else if (!GetWindowRect(hWnd, out r)) return true;
            if (r.Right - r.Left < 40 || r.Bottom - r.Top < 40) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            list.Add(new AppWindow(hWnd, (int)pid, title,
                Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), state));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Asks a window to close, the way its own X button does.</summary>
    public static void CloseWindow(IntPtr hWnd) => PostMessage(hWnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Full path of a process's exe, or null. Works for elevated processes too.</summary>
    public static string? ProcessPath(int pid)
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            uint size = (uint)path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    public static HashSet<string> RunningExes()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p)
                if (ProcessPath(p.Id) is { } path) set.Add(path);
        return set;
    }

    // The taskbar identity of a window. Browsers give each profile its own, which is the only outside sign of
    // which profile a window belongs to.
    [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid FormatId; public uint PropertyId; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PROPVARIANT { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    static extern int SHGetPropertyStoreForWindow(IntPtr hWnd, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT value);

    /// <summary>The window's AppUserModelID, or "" when it has none or it cannot be read.</summary>
    public static string AppUserModelId(IntPtr hWnd)
    {
        const ushort VT_LPWSTR = 31;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hWnd, ref iid, out var store) != 0 || store is null) return "";
            try
            {
                var key = new PROPERTYKEY { FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 5 };
                if (store.GetValue(ref key, out var value) != 0) return "";
                try
                {
                    return value.Type == VT_LPWSTR && value.Pointer != IntPtr.Zero
                        ? Marshal.PtrToStringUni(value.Pointer) ?? "" : "";
                }
                finally { PropVariantClear(ref value); }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch { return ""; }
    }
}
