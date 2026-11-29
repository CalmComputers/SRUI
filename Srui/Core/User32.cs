using System.Runtime.InteropServices;

namespace Srui.Core;

/// <summary>Hand-written P/Invoke over the slice of user32 the host
/// layer uses: system-wide hotkeys, the window procedure the host puts
/// in front of SDL's, and the notification-area icon's menu.
/// Windows-only; the host checks the platform before calling.
/// Constants from winuser.h.</summary>
internal static class User32
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    /// <summary>Holding the combo fires once, not on every auto-repeat.</summary>
    public const uint ModNoRepeat = 0x4000;

    public const uint WmHotkey = 0x0312;

    /// <summary>GetLastError after a refused RegisterHotKey when another
    /// window in the session already holds the combo.</summary>
    public const int ErrorHotkeyAlreadyRegistered = 1409;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    // ── The window procedure in front of SDL's ──

    public const int GwlpWndProc = -4;
    public const uint WmNull = 0x0000;
    public const uint WmEndSession = 0x0016;
    public const uint WmContextMenu = 0x007B;
    public const uint WmUser = 0x0400;
    public const uint WmApp = 0x8000;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern nint SetWindowLongPtr(IntPtr hwnd, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    public static extern nint CallWindowProc(nint previous, IntPtr hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessage(IntPtr hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    // ── Popup menus ──

    public const uint MfString = 0x0000;
    public const uint TpmRightAlign = 0x0008;
    public const uint TpmBottomAlign = 0x0020;
    public const uint TpmNoNotify = 0x0080;
    /// <summary>TrackPopupMenuEx returns the chosen item's id, or 0
    /// when the menu was dismissed, instead of posting WM_COMMAND.</summary>
    public const uint TpmReturnCmd = 0x0100;

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string text);

    [DllImport("user32.dll")]
    public static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyMenu(IntPtr menu);

    // ── Icons ──

    /// <summary>IDI_APPLICATION: the stock application icon when asked
    /// of the system, and the id .NET gives an executable's own icon.</summary>
    public const int IdiApplication = 32512;

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    public static extern IntPtr LoadIcon(IntPtr instance, nint name);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    public static extern IntPtr GetModuleHandle(IntPtr name);
}

/// <summary>The slice of shell32 behind the notification-area icon.
/// Constants and the structure from shellapi.h.</summary>
internal static class Shell32
{
    public const uint NimAdd = 0;
    public const uint NimDelete = 2;
    public const uint NimSetVersion = 4;

    public const uint NifMessage = 0x01;
    public const uint NifIcon = 0x02;
    public const uint NifTip = 0x04;
    /// <summary>Under version 4 the standard tooltip shows only when
    /// asked for; it is also the icon's accessible name.</summary>
    public const uint NifShowTip = 0x80;

    /// <summary>The Vista behaviour: keyboard activation and the
    /// context-menu key arrive as their own notifications, with the
    /// event in the low word of lParam and the anchor point in
    /// wParam.</summary>
    public const uint NotifyIconVersion4 = 4;

    /// <summary>The icon was activated with the mouse.</summary>
    public const uint NinSelect = User32.WmUser;
    /// <summary>The icon was activated from the keyboard, with Enter
    /// or Space - Enter sends it twice.</summary>
    public const uint NinKeySelect = User32.WmUser + 1;

    /// <summary>NOTIFYICONDATAW, 976 bytes on x64.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool NotifyIcon(uint message, ref NotifyIconData data);
}
