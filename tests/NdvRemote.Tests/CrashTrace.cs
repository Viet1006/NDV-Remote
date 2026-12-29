using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>In module và ngăn xếp khi crash trong thư viện native (driver, Media Foundation), nơi .NET không báo gì.</summary>
internal static unsafe partial class CrashTrace
{
    [LibraryImport("kernel32.dll")] private static partial IntPtr AddVectoredExceptionHandler(uint first, delegate* unmanaged<IntPtr*, int> handler);
    [LibraryImport("kernel32.dll")] private static partial void GetCurrentThreadStackLimits(nuint* low, nuint* high);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")] private static partial int GetModuleHandleEx(uint flags, IntPtr address, IntPtr* module);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW")] private static partial int GetModuleFileName(IntPtr module, char* name, int size);
    private static int _printed;

    public static void Install()
    {
        RuntimeHelpers.RunClassConstructor(typeof(Console).TypeHandle);
        AddVectoredExceptionHandler(1, &Handler);
    }

    [UnmanagedCallersOnly]
    private static int Handler(IntPtr* pointers)
    {
        var record = (uint*)pointers[0];
        if (record[0] != 0xC0000005) return 0;
        var address = *(IntPtr*)((byte*)record + 16);
        var where = Describe(address);
        // Lỗi trong mã .NET thì .NET tự đổi thành ngoại lệ thường, không phải crash.
        if (where == null || where.StartsWith("coreclr") || Interlocked.Exchange(ref _printed, 1) != 0) return 0;
        Console.WriteLine($"  CRASH native ở {where}, luồng '{Thread.CurrentThread.Name}'");
        // Không dùng hàm dò ngăn xếp của Windows vì nó dễ crash tiếp; quét các địa chỉ trả về còn nằm trên ngăn xếp là đủ.
        var context = (byte*)pointers[1];
        var rsp = *(IntPtr**)(context + 0x98);
        nuint low, high;
        GetCurrentThreadStackLimits(&low, &high);
        for (int i = 0, shown = 0; i < 4000 && shown < 45 && (nuint)(rsp + i) < high - 8; i++)
            if (Describe(rsp[i]) is { } frame) { Console.WriteLine($"    {frame}"); shown++; }
        Console.Out.Flush();
        return 0;
    }

    private static string? Describe(IntPtr address)
    {
        IntPtr module;
        if (GetModuleHandleEx(6, address, &module) == 0) return null;
        var name = stackalloc char[260];
        int length = GetModuleFileName(module, name, 260);
        return $"{Path.GetFileName(new string(name, 0, length))}+0x{address - module:X}";
    }
}
