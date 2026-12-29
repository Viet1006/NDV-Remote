using System.Runtime.InteropServices;

namespace NdvRemote.Service;

internal static unsafe partial class ServiceNative
{
    public const uint NoSession = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfo
    {
        public int Size;
        public char* Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public byte* Reserved2;
        public IntPtr Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public fixed ulong IoCounters[6];
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [LibraryImport("kernel32.dll")] public static partial uint WTSGetActiveConsoleSessionId();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetNamedPipeClientSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint session);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint session);
    [LibraryImport("kernel32.dll")] public static partial IntPtr GetCurrentProcess();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(IntPtr handle);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool TerminateProcess(IntPtr process, uint code);
    [LibraryImport("kernel32.dll")] public static partial uint WaitForSingleObject(IntPtr handle, uint ms);
    [LibraryImport("kernel32.dll")] public static partial uint ResumeThread(IntPtr thread);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)] public static partial IntPtr CreateJobObject(IntPtr attributes, IntPtr name);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetInformationJobObject(IntPtr job, int type, JobLimits* info, int size);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool MoveFileEx(string from, string? to, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetTokenInformation(IntPtr token, int info, uint* value, int size);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateProcessAsUser(IntPtr token, char* app, char* commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, char* directory, StartupInfo* startup, ProcessInfo* process);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true)] public static partial IntPtr OpenSCManager(IntPtr machine, IntPtr database, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr CreateService(IntPtr manager, string name, string displayName, uint access, uint type, uint start, uint error, string path,
        IntPtr group, IntPtr tag, string dependencies, IntPtr account, IntPtr password);
    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] public static partial IntPtr OpenService(IntPtr manager, string name, uint access);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteService(IntPtr service);
    [LibraryImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseServiceHandle(IntPtr handle);

    [LibraryImport("user32.dll", SetLastError = true)] public static partial IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetThreadDesktop(IntPtr desktop);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseDesktop(IntPtr desktop);
    [LibraryImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetUserObjectInformation(IntPtr obj, int index, char* buffer, int bytes, out int needed);
}
