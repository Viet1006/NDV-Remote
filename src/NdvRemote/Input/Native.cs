using System.Runtime.InteropServices;

namespace NdvRemote.Input;

internal static unsafe partial class Native
{
    /// <summary>Dấu gắn vào sự kiện do app tự tạo, để hook bàn phím không gửi ngược lại chính nó.</summary>
    public static readonly nuint InjectedTag = 0x4E445652;

    public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 1, ES_DISPLAY_REQUIRED = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput { public int X, Y; public int Data; public uint Flags, Time; public nuint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public nuint Extra; }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Key; }

    [StructLayout(LayoutKind.Sequential)]
    public struct InputEvent { public uint Type; public InputUnion U; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KbdHook { public uint Vk, Scan, Flags, Time; public nuint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CursorInfo { public int Size; public uint Flags; public IntPtr Cursor; public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct IconInfo { public int IsIcon; public int HotX, HotY; public IntPtr Mask, Color; }

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", SetLastError = true)] public static partial uint SendInput(uint count, InputEvent* inputs, int size);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] public static partial IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UnhookWindowsHookEx(IntPtr hook);
    [LibraryImport("user32.dll")] public static partial IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")] public static partial IntPtr GetModuleHandle(IntPtr name);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorInfo(ref CursorInfo info);
    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")] public static partial IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [LibraryImport("user32.dll")] public static partial IntPtr CopyIcon(IntPtr icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetIconInfo(IntPtr icon, out IconInfo info);
    [LibraryImport("user32.dll")] public static partial IntPtr CreateIconIndirect(ref IconInfo info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyIcon(IntPtr icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step, IntPtr brush, uint flags);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteObject(IntPtr obj);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool AddClipboardFormatListener(IntPtr window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool RemoveClipboardFormatListener(IntPtr window);
    [LibraryImport("kernel32.dll")] public static partial uint SetThreadExecutionState(uint flags);
    [LibraryImport("winmm.dll")] public static partial uint timeBeginPeriod(uint ms);
    [LibraryImport("winmm.dll")] public static partial uint timeEndPeriod(uint ms);
}
