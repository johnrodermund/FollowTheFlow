using System.Runtime.InteropServices;
using System.Text;

namespace FlowTray;

/// <summary>The few Windows calls the popup needs to keep its place among other windows.</summary>
static class Native
{
    public static readonly IntPtr Topmost = new(-1);
    public static readonly IntPtr NotTopmost = new(-2);
    /// <summary>No move, no resize, no taking the keyboard.</summary>
    public const uint KeepPlace = 0x0001 | 0x0002 | 0x0010;
    public const uint EventForeground = 0x0003;
    public const uint EventMoveSizeEnd = 0x000B;

    // The desktop and the taskbar span the screen but are not "an app in the same area".
    static readonly HashSet<string> Shell =
    [
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
    ];

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hook);

    /// <summary>
    /// Whether `other` is another program's window lying over part of `mine`.
    /// This app's own windows (its menu), the desktop and the taskbar never count.
    /// </summary>
    public static bool SharesArea(IntPtr mine, IntPtr other)
    {
        GetWindowThreadProcessId(other, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        var name = new StringBuilder(128);
        GetClassName(other, name, name.Capacity);
        if (Shell.Contains(name.ToString())) return false;
        if (!GetWindowRect(mine, out var a) || !GetWindowRect(other, out var b)) return false;
        return FlowTray.Core.Area.Overlaps((a.Left, a.Top, a.Right, a.Bottom), (b.Left, b.Top, b.Right, b.Bottom));
    }
}
