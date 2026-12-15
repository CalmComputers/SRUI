using System.Runtime.InteropServices;

namespace Srui.Core;

/// <summary>Hand-written P/Invoke over the Objective-C runtime, for the few
/// AppKit messages the host sends that SDL has no function for: the menu
/// bar icon's image and accessible name (SystemTray.cs). macOS-only; the
/// host checks the platform before calling. objc_msgSend is declared once
/// per signature, which is how a non-variadic call through it is made on
/// both arm64 and x86_64.</summary>
internal static class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    [DllImport(Lib)]
    public static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib)]
    public static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SendBool(IntPtr receiver, IntPtr selector, IntPtr arg);

    /// <summary>A message taking an NSSize, which both ABIs pass as two
    /// doubles in floating-point registers.</summary>
    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern void SendSize(IntPtr receiver, IntPtr selector, double width, double height);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    public static IntPtr Sel(string name) => sel_registerName(name);

    /// <summary>An autoreleased NSString holding text.</summary>
    public static IntPtr NSString(string text) =>
        SendUtf8(objc_getClass("NSString"), Sel("stringWithUTF8String:"), text);

    /// <summary>Whether obj is an instance of the named class or a
    /// subclass of it; false for a null pointer or a class not loaded.</summary>
    public static bool IsKindOf(IntPtr obj, string className)
    {
        var cls = objc_getClass(className);
        return obj != IntPtr.Zero && cls != IntPtr.Zero && SendBool(obj, Sel("isKindOfClass:"), cls);
    }
}
