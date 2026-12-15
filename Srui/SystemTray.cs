using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Srui.Core;

namespace Srui;

/// <summary>One line of the notification-area icon's menu: the id that
/// comes back in <see cref="HostEvent.TrayCommand"/>, and what it
/// says.</summary>
public readonly record struct TrayMenuItem(int Id, string Label);

/// <summary>The window's place in the notification area (the system
/// tray), and the hiding that goes with it: a program that stays
/// running with no window on screen, reached again through its icon -
/// Windows+B, then Enter - or a system-wide hotkey. The window's host
/// implements it; a headless host has none. Activating the icon
/// arrives as <see cref="HostEvent.TrayActivated"/> and a menu choice
/// as <see cref="HostEvent.TrayCommand"/>, on the app thread. What
/// either does is the host program's policy.</summary>
public interface ISystemTray
{
    /// <summary>Put the icon in the notification area, or replace the
    /// one there. The tooltip is its accessible name; the menu is what
    /// the context-menu key or a right click opens. Null on success;
    /// otherwise the spoken reason there is no icon.</summary>
    string? ShowIcon(string tooltip, IReadOnlyList<TrayMenuItem> menu);

    /// <summary>Take the icon away. Nothing when there is none.</summary>
    void RemoveIcon();

    /// <summary>Whether the icon is there.</summary>
    bool HasIcon { get; }

    /// <summary>Take the window off the screen and the taskbar. The
    /// loop keeps running: tickers fire, hotkeys answer, speech is
    /// heard.</summary>
    void HideWindow();

    /// <summary>Put the window back if it was hidden, and bring it to
    /// the front.</summary>
    void ShowWindow();

    /// <summary>Whether <see cref="HideWindow"/> is in effect.</summary>
    bool IsWindowHidden { get; }
}

public sealed partial class SdlHost : ISystemTray
{
    /// <summary>The callback message the icon's notifications arrive
    /// as, from the range a window class may use for itself. SDL uses
    /// none of WM_APP.</summary>
    private const uint TrayMessage = User32.WmApp + 0x51;

    private const uint TrayIconId = 1;

    /// <summary>The host whose window carries the procedure below:
    /// static for the reason <see cref="FiredHotkeys"/> is, one
    /// windowed host per process.</summary>
    private static SdlHost? _hooked;

    /// <summary>SDL's window procedure, which ours calls on.</summary>
    private static nint _previousProc;

    /// <summary>The message Explorer broadcasts when the taskbar is
    /// made again - Explorer restarted - and every icon has to be
    /// added afresh.</summary>
    private static uint _taskbarCreated;

    private bool _hasIcon;
    private string _tooltip = "";
    private IReadOnlyList<TrayMenuItem> _menu = Array.Empty<TrayMenuItem>();
    private bool _windowHidden;

    /// <summary>What the icon's notifications left for the pump: an
    /// activation, and where a menu was asked for.</summary>
    private bool _trayActivated;
    private (int X, int Y)? _menuAt;

    /// <summary>The Windows session is ending - shutdown, restart, sign
    /// out - and the process goes when this returns. Called on the app
    /// thread from inside the pump, with no chance to refuse or to put
    /// anything in front of the user: save what there is to save.</summary>
    public Action? SessionEnding { get; set; }

    /// <summary>Put our procedure in front of SDL's. The message hook
    /// sees only what is posted to the thread's queue; the icon's
    /// notifications, the taskbar's broadcast and the end of the
    /// session are sent to the window, and SDL's procedure drops all
    /// three.</summary>
    private unsafe void InstallWindowProc()
    {
        _taskbarCreated = User32.RegisterWindowMessage("TaskbarCreated");
        _hooked = this;
        _previousProc = User32.SetWindowLongPtr(
            _hwnd, User32.GwlpWndProc,
            (nint)(delegate* unmanaged[Stdcall]<IntPtr, uint, nuint, nint, nint>)&WindowProc);
    }

    private void RemoveWindowProc()
    {
        if (_previousProc != 0)
            User32.SetWindowLongPtr(_hwnd, User32.GwlpWndProc, _previousProc);
        _previousProc = 0;
        _hooked = null;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static nint WindowProc(IntPtr hwnd, uint message, nuint wParam, nint lParam)
    {
        // Nothing may unwind into Windows: an exception here would end
        // the process.
        try
        {
            if (_hooked is { } host)
            {
                if (message == TrayMessage)
                {
                    host.OnTrayNotification(wParam, lParam);
                    return 0;
                }
                if (message == _taskbarCreated && _taskbarCreated != 0)
                    host.AddIcon();
                else if (message == User32.WmEndSession && wParam != 0)
                    host.SessionEnding?.Invoke();
            }
        }
        catch
        {
        }
        return User32.CallWindowProc(_previousProc, hwnd, message, wParam, lParam);
    }

    /// <summary>Version 4's packing: the event in the low word of
    /// lParam, the anchor point in wParam as two signed words. Only
    /// recorded here; the pump acts, so a menu's own message loop never
    /// runs inside the window procedure.</summary>
    private void OnTrayNotification(nuint wParam, nint lParam)
    {
        var what = (uint)(lParam & 0xFFFF);
        if (what is Shell32.NinSelect or Shell32.NinKeySelect)
            _trayActivated = true;
        else if (what == User32.WmContextMenu)
            _menuAt = ((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
    }

    private bool TrayPending => _trayActivated || _menuAt is not null || _chosen is not null;

    private void DrainTray(List<HostEvent> output)
    {
        if (_trayActivated)
        {
            _trayActivated = false;
            output.Add(new HostEvent.TrayActivated());
        }
        if (_chosen is { } picked)
        {
            _chosen = null;
            output.Add(new HostEvent.TrayCommand(picked));
        }
        if (_menuAt is (var x, var y))
        {
            _menuAt = null;
            if (RunMenu(x, y) is { } chosen)
                output.Add(new HostEvent.TrayCommand(chosen));
        }
    }

    /// <summary>The icon's menu, a native popup the screen reader reads
    /// by itself. Blocks until an item is chosen or the menu is
    /// dismissed. The window is made the foreground one first and sent
    /// a message after: without the first the menu does not close when
    /// the user goes elsewhere, without the second the next one may not
    /// open.</summary>
    private int? RunMenu(int x, int y)
    {
        if (_menu.Count == 0)
            return null;
        var menu = User32.CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return null;
        try
        {
            foreach (var item in _menu)
                User32.AppendMenu(menu, User32.MfString, (nuint)item.Id, item.Label);
            User32.SetForegroundWindow(_hwnd);
            var chosen = User32.TrackPopupMenuEx(
                menu,
                User32.TpmReturnCmd | User32.TpmNoNotify | User32.TpmRightAlign | User32.TpmBottomAlign,
                x, y, _hwnd, IntPtr.Zero);
            User32.PostMessage(_hwnd, User32.WmNull, 0, 0);
            return chosen != 0 ? chosen : null;
        }
        finally
        {
            User32.DestroyMenu(menu);
        }
    }

    private Shell32.NotifyIconData IconData() => new()
    {
        Size = (uint)Marshal.SizeOf<Shell32.NotifyIconData>(),
        Hwnd = _hwnd,
        Id = TrayIconId,
        Flags = Shell32.NifMessage | Shell32.NifIcon | Shell32.NifTip | Shell32.NifShowTip,
        CallbackMessage = TrayMessage,
        Icon = ProgramIcon(),
        Tip = _tooltip,
        Info = "",
        InfoTitle = "",
        Version = Shell32.NotifyIconVersion4,
    };

    /// <summary>The executable's own icon where it has one, else the
    /// stock application icon.</summary>
    private static IntPtr ProgramIcon()
    {
        var own = User32.LoadIcon(User32.GetModuleHandle(IntPtr.Zero), User32.IdiApplication);
        return own != IntPtr.Zero ? own : User32.LoadIcon(IntPtr.Zero, User32.IdiApplication);
    }

    private bool AddIcon()
    {
        if (!_hasIcon)
            return false;
        var data = IconData();
        // A leftover from a taskbar that has since been made again
        // would refuse the add.
        Shell32.NotifyIcon(Shell32.NimDelete, ref data);
        if (!Shell32.NotifyIcon(Shell32.NimAdd, ref data))
            return false;
        Shell32.NotifyIcon(Shell32.NimSetVersion, ref data);
        return true;
    }

    /// <inheritdoc/>
    public string? ShowIcon(string tooltip, IReadOnlyList<TrayMenuItem> menu)
    {
        if (OperatingSystem.IsMacOS())
            return ShowMenuBarIcon(tooltip, menu);
        if (_hwnd == IntPtr.Zero)
            return "the system tray is not available here";
        _tooltip = tooltip;
        _menu = menu.ToArray();
        _hasIcon = true;
        if (AddIcon())
            return null;
        _hasIcon = false;
        return "the system tray did not take the icon";
    }

    /// <inheritdoc/>
    public void RemoveIcon()
    {
        if (!_hasIcon)
            return;
        _hasIcon = false;
        if (OperatingSystem.IsMacOS())
        {
            RemoveMenuBarIcon();
            return;
        }
        var data = IconData();
        Shell32.NotifyIcon(Shell32.NimDelete, ref data);
    }

    /// <inheritdoc/>
    public bool HasIcon => _hasIcon;

    /// <inheritdoc/>
    public void HideWindow()
    {
        if (_window == IntPtr.Zero || _windowHidden)
            return;
        _windowHidden = true;
        Sdl3.SDL_HideWindow(_window);
    }

    /// <inheritdoc/>
    public void ShowWindow() => RaiseWindow();

    /// <inheritdoc/>
    public bool IsWindowHidden => _windowHidden;

    // ---- macOS: the menu bar ----
    //
    // The Mac's notification area is the right of the menu bar, where an
    // icon (an NSStatusItem) opens its menu on a click and VoiceOver
    // reaches it with VO+M twice. SDL's tray is that item, and serves
    // here: the keyboard activation it drops on Windows has no
    // counterpart on the Mac. There is no activating the icon apart from
    // its menu, so the menu's first item is the activation, and the
    // program's items follow a separator.

    /// <summary>The host whose menu bar icon is up, for the menu's
    /// callback; static for the reason <see cref="_hooked"/> is.</summary>
    private static SdlHost? _trayHost;

    private IntPtr _tray;

    /// <summary>The menu bar icon's menu entry ids, by position: the
    /// activation, then <see cref="_menu"/>'s items.</summary>
    private const nint ActivateEntry = -1;

    private unsafe string? ShowMenuBarIcon(string tooltip, IReadOnlyList<TrayMenuItem> menu)
    {
        RemoveMenuBarIcon();
        _tooltip = tooltip;
        _menu = menu.ToArray();
        var tray = Sdl3.SDL_CreateTray(IntPtr.Zero, tooltip);
        if (tray == IntPtr.Zero)
            return "the menu bar did not take the icon";
        if (!DressMenuBarIcon(tray, tooltip))
        {
            Sdl3.SDL_DestroyTray(tray);
            return "the menu bar did not take the icon";
        }
        var trayMenu = Sdl3.SDL_CreateTrayMenu(tray);
        var pos = 0;
        AddEntry(trayMenu, pos++, $"Show {tooltip}", ActivateEntry);
        if (_menu.Count > 0)
            Sdl3.SDL_InsertTrayEntryAt(trayMenu, pos++, null, Sdl3.TrayEntryButton);
        for (var i = 0; i < _menu.Count; i++)
            AddEntry(trayMenu, pos++, _menu[i].Label, i);
        _tray = tray;
        _trayHost = this;
        _hasIcon = true;
        return null;

        static void AddEntry(IntPtr trayMenu, int pos, string label, nint index)
        {
            var entry = Sdl3.SDL_InsertTrayEntryAt(trayMenu, pos, label, Sdl3.TrayEntryButton);
            if (entry != IntPtr.Zero)
                Sdl3.SDL_SetTrayEntryCallback(entry, &OnMenuBarEntry, index);
        }
    }

    /// <summary>Gives the status item what SDL has no function for: the
    /// program's own icon, sized for the menu bar, and the tooltip as its
    /// accessible name, so VoiceOver says the program rather than
    /// "button". The item is the second pointer of SDL's SDL_Tray
    /// (src/tray/cocoa/SDL_tray.m, after the NSStatusBar), checked to be
    /// an NSStatusItem before anything is sent to it; false when it is
    /// not, as a different SDL would make it.</summary>
    private static bool DressMenuBarIcon(IntPtr tray, string tooltip)
    {
        var item = Marshal.ReadIntPtr(tray, IntPtr.Size);
        if (!ObjC.IsKindOf(item, "NSStatusItem"))
            return false;
        var button = ObjC.Send(item, ObjC.Sel("button"));
        if (button == IntPtr.Zero)
            return false;
        var app = ObjC.Send(ObjC.objc_getClass("NSApplication"), ObjC.Sel("sharedApplication"));
        var icon = ObjC.Send(app, ObjC.Sel("applicationIconImage"));
        if (icon != IntPtr.Zero)
        {
            icon = ObjC.Send(icon, ObjC.Sel("copy"));
            ObjC.SendSize(icon, ObjC.Sel("setSize:"), 18, 18);
            ObjC.Send(button, ObjC.Sel("setImage:"), icon);
            ObjC.Send(icon, ObjC.Sel("release"));
        }
        ObjC.Send(button, ObjC.Sel("setAccessibilityLabel:"), ObjC.NSString(tooltip));
        return true;
    }

    private void RemoveMenuBarIcon()
    {
        if (_tray != IntPtr.Zero)
            Sdl3.SDL_DestroyTray(_tray);
        _tray = IntPtr.Zero;
        if (_trayHost == this)
            _trayHost = null;
    }

    /// <summary>A menu bar menu choice, called inside SDL's pump, which is
    /// our wait; recorded for <see cref="DrainTray"/> like the Windows
    /// notifications.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnMenuBarEntry(IntPtr userdata, IntPtr entry)
    {
        try
        {
            if (_trayHost is not { } host)
                return;
            if (userdata == ActivateEntry)
                host._trayActivated = true;
            else if ((int)userdata < host._menu.Count)
                host._chosen = host._menu[(int)userdata].Id;
        }
        catch
        {
        }
    }

    /// <summary>A menu bar menu choice not yet drained.</summary>
    private int? _chosen;
}
