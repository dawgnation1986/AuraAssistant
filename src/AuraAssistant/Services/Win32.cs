using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AuraAssistant.Services;

/// <summary>Win32 P/Invoke 集合：悬浮窗样式、热键、键鼠模拟、窗口枚举、全屏检测等。</summary>
public static class Win32
{
    // ---------- Window style ----------
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const long WS_CAPTION = 0x00C00000L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_TOPMOST = 0x00000008L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;

    public const int WM_HOTKEY = 0x0312;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;
    public const int WM_WINDOWPOSCHANGING = 0x0046;

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int value);

    public static long GetWindowLongPtr(IntPtr hWnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, index).ToInt64() : GetWindowLong32(hWnd, index);

    public static void SetWindowLongPtr(IntPtr hWnd, int index, long value)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hWnd, index, new IntPtr(value));
        else SetWindowLong32(hWnd, index, (int)value);
    }

    /// <summary>悬浮窗不抢焦点、不进 Alt+Tab、不显示在任务栏。</summary>
    public static void MakeNonActivatingOverlay(IntPtr hwnd)
    {
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex);
    }

    /// <summary>窗口不参与屏幕捕获（WDA_EXCLUDEFROMCAPTURE = 0x11，Win10 2004+）。
    /// 液态玻璃需要实时采样窗口背后的桌面像素，排除自身可避免“镜中镜”自采样。</summary>
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    // ---------- Hotkey ----------
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static bool TryParseHotkey(string? text, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = raw.Trim().ToLowerInvariant();
            switch (p)
            {
                case "ctrl": case "control": modifiers |= MOD_CONTROL; continue;
                case "alt": modifiers |= MOD_ALT; continue;
                case "shift": modifiers |= MOD_SHIFT; continue;
                case "win": case "windows": case "win键": case "超键": modifiers |= MOD_WIN; continue;
            }
            if (vk != 0 || !TryParseKey(p, out var code)) return false;
            vk = code;
        }
        if (vk == 0) return false;
        modifiers |= MOD_NOREPEAT;
        return true;
    }

    public static bool TryParseKey(string? key, out byte vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var k = key.Trim().ToLowerInvariant();
        if (k.Length == 1)
        {
            char c = k[0];
            if (c >= 'a' && c <= 'z') { vk = (byte)(0x41 + (c - 'a')); return true; }
            if (c >= '0' && c <= '9') { vk = (byte)(0x30 + (c - '0')); return true; }
            switch (c)
            {
                case ';': vk = 0xBA; return true;
                case '=': vk = 0xBB; return true;
                case ',': vk = 0xBC; return true;
                case '-': vk = 0xBD; return true;
                case '.': vk = 0xBE; return true;
                case '/': vk = 0xBF; return true;
                case '`': vk = 0xC0; return true;
                case '[': vk = 0xDB; return true;
                case '\\': vk = 0xDC; return true;
                case ']': vk = 0xDD; return true;
                case '\'': vk = 0xDE; return true;
            }
        }
        if (k.Length >= 2 && k[0] == 'f' && int.TryParse(k[1..], out int fn) && fn >= 1 && fn <= 12)
        {
            vk = (byte)(0x70 + fn - 1);
            return true;
        }
        vk = k switch
        {
            "enter" or "return" or "回车" => 0x0D,
            "tab" => 0x09,
            "space" or "空格" => 0x20,
            "backspace" or "back" or "退格" => 0x08,
            "delete" or "del" or "删除" => 0x2E,
            "esc" or "escape" => 0x1B,
            "up" or "上" => 0x26,
            "down" or "下" => 0x28,
            "left" or "左" => 0x25,
            "right" or "右" => 0x27,
            "home" => 0x24,
            "end" => 0x23,
            "pgup" or "pageup" => 0x21,
            "pgdn" or "pagedown" => 0x22,
            "insert" or "ins" => 0x2D,
            "capslock" => 0x14,
            "printscreen" or "prtsc" => 0x2C,
            "win" or "lwin" or "meta" or "cmd" => 0x5B,
            "ctrl" or "control" => 0x11,
            "alt" => 0x12,
            "shift" => 0x10,
            "volumeup" or "volup" => 0xAF,
            "volumedown" or "voldown" => 0xAE,
            "volumemute" or "mute" => 0xAD,
            _ => 0
        };
        return vk != 0;
    }

    private static bool IsExtendedKey(byte vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C or 0xAF or 0xAE or 0xAD or 0xB0 or 0xB1 or 0xB2 or 0xB3;

    // ---------- Keyboard / mouse ----------
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, int dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;

    public static void KeyDown(byte vk) => keybd_event(vk, 0, IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0, UIntPtr.Zero);
    public static void KeyUp(byte vk) => keybd_event(vk, 0, (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0) | KEYEVENTF_KEYUP, UIntPtr.Zero);

    /// <summary>发送组合键，例如 "ctrl+shift+s"、"win+d"、"alt+tab"、"enter"。</summary>
    public static bool SendHotkey(string keys)
    {
        var parts = keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<byte>();
        byte main = 0;
        foreach (var p in parts)
        {
            if (!TryParseKey(p, out var vk)) return false;
            if (vk is 0x11 or 0x12 or 0x10 or 0x5B or 0x5C) { if (!mods.Contains(vk)) mods.Add(vk); }
            else main = vk;
        }
        // 固定按下顺序 Ctrl → Alt → Shift → Win
        mods.Sort((a, b) => Order(a).CompareTo(Order(b)));
        foreach (var m in mods) { KeyDown(m); Thread.Sleep(10); }
        if (main != 0)
        {
            KeyDown(main); Thread.Sleep(25); KeyUp(main); Thread.Sleep(10);
        }
        for (int i = mods.Count - 1; i >= 0; i--) { KeyUp(mods[i]); Thread.Sleep(10); }
        return true;

        static int Order(byte vk) => vk switch { 0x11 => 0, 0x12 => 1, 0x10 => 2, _ => 3 };
    }

    public static void LeftClick(bool doubleClick)
    {
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        if (doubleClick)
        {
            Thread.Sleep(70);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        }
    }

    public static void RightClick()
    {
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
    }

    // ---------- Windows ----------
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool LockWorkStation();

    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_MAXIMIZE = 3;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOW = 5;
    public const int SW_MINIMIZE = 6;
    public const int SW_RESTORE = 9;
    public const uint WM_CLOSE = 0x0010;

    public sealed class WindowInfo
    {
        public IntPtr Handle { get; init; }
        public string Title { get; init; } = "";
        public string ProcessName { get; init; } = "";
        public uint Pid { get; init; }
    }

    public static List<WindowInfo> ListVisibleWindows(int max = 40)
    {
        var list = new List<WindowInfo>();
        var ownPid = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (IsIconic(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len <= 0 || len > 300) return true;
            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            var clsName = cls.ToString();
            if (clsName is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow" or "ApplicationManager_DesktopShellWindow") return true;

            var sb = new StringBuilder(len + 2);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0) return true;

            uint pid; GetWindowThreadProcessId(hwnd, out pid);
            if (pid == ownPid) return true;
            string pname = "";
            try { using var p = Process.GetProcessById((int)pid); pname = p.ProcessName; } catch { }

            list.Add(new WindowInfo { Handle = hwnd, Title = title, ProcessName = pname, Pid = pid });
            return true;
        }, IntPtr.Zero);
        return list.Count > max ? list.GetRange(0, max) : list;
    }

    public static WindowInfo? FindWindowByTitle(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return null;
        var key = keyword.Trim();
        WindowInfo? contains = null;
        foreach (var w in ListVisibleWindows(200))
        {
            if (w.Title.Equals(key, StringComparison.OrdinalIgnoreCase)) return w;
            if (contains == null && w.Title.Contains(key, StringComparison.OrdinalIgnoreCase)) contains = w;
        }
        return contains;
    }

    public static bool ForceForeground(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        else ShowWindow(hwnd, SW_SHOW);
        if (SetForegroundWindow(hwnd)) return true;
        // 解锁前台窗口限制：模拟一次 Alt 键
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        ShowWindow(hwnd, SW_SHOW);
        bool ok = SetForegroundWindow(hwnd);
        keybd_event(0x12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        return ok;
    }

    public static bool IsForegroundFullscreenExcluding(int excludePid, out string className)
    {
        className = "";
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == excludePid) return false;

        var cls = new StringBuilder(128);
        GetClassName(fg, cls, cls.Capacity);
        className = cls.ToString();
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow" or "ApplicationManager_DesktopShellWindow") return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var mon = MonitorFromWindow(fg, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (!GetMonitorInfo(mon, ref mi)) return false;
        if (!GetWindowRect(fg, out var rect)) return false;

        return rect.Left <= mi.rcMonitor.Left && rect.Top <= mi.rcMonitor.Top
               && rect.Right >= mi.rcMonitor.Right && rect.Bottom >= mi.rcMonitor.Bottom;
    }

    public static (int Width, int Height) GetPrimaryScreenSize() =>
        (Math.Max(GetSystemMetrics(0), 1), Math.Max(GetSystemMetrics(1), 1));

    /// <summary>返回指定窗口所在显示器的物理像素边界（多显示器 / 高 DPI 下不受 WPF SystemParameters 虚拟化影响）。</summary>
    public static bool TryGetMonitorBounds(IntPtr hwnd, out RECT bounds)
    {
        bounds = default;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return false;
        bounds = mi.rcMonitor;
        return true;
    }

    /// <summary>整个虚拟桌面（所有显示器）的物理像素边界：GetSystemMetrics 76..79。</summary>
    public static RECT GetVirtualScreenBoundsPhysical() => new RECT
    {
        Left = GetSystemMetrics(76),
        Top = GetSystemMetrics(77),
        Right = GetSystemMetrics(76) + Math.Max(GetSystemMetrics(78), 1),
        Bottom = GetSystemMetrics(77) + Math.Max(GetSystemMetrics(79), 1)
    };
}