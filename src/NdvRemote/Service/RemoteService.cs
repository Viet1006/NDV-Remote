using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using static NdvRemote.Service.ServiceNative;

namespace NdvRemote.Service;

/// <summary>Service nền: giữ cho tiến trình Agent luôn chạy trong phiên đang hiện trên màn hình, kể cả khi chưa đăng nhập.</summary>
internal sealed class RemoteService : ServiceBase
{
    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _sessionChanged = new(false);
    private Thread? _thread;

    public RemoteService()
    {
        ServiceName = ServiceInfo.Name;
        CanHandleSessionChangeEvent = CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        ServiceInfo.Log("Service khởi động.");
        _thread = new Thread(Supervise) { IsBackground = true };
        _thread.Start();
    }

    protected override void OnSessionChange(SessionChangeDescription change) => _sessionChanged.Set();
    protected override void OnShutdown() => OnStop();

    protected override void OnStop()
    {
        _stop.Set();
        _thread?.Join(5000);
    }

    private void Supervise()
    {
        var job = CreateKillOnCloseJob(); // service chết bất ngờ thì Agent cũng phải tắt theo
        var agent = IntPtr.Zero;
        uint agentSession = NoSession;
        int failures = 0;
        long startedAt = 0;
        WaitHandle[] signals = [_stop, _sessionChanged];
        while (!_stop.WaitOne(0))
        {
            uint session = WTSGetActiveConsoleSessionId();
            bool exited = agent != IntPtr.Zero && WaitForSingleObject(agent, 0) == 0;
            if (agent != IntPtr.Zero && (exited || session != agentSession))
            {
                if (exited) failures = Stopwatch.GetElapsedTime(startedAt).TotalSeconds < 30 ? failures + 1 : 0;
                ServiceInfo.Log(exited ? "Agent đã dừng, mở lại." : $"Chuyển từ phiên {agentSession} sang {session}.");
                Stop(ref agent);
                // Hỏng liên tục thì giãn dần ra, tối đa 30 giây.
                if (exited && _stop.WaitOne(Math.Min(30_000, 1000 << Math.Min(failures, 5)))) break;
                continue;
            }
            if (agent == IntPtr.Zero && session != NoSession)
            {
                try
                {
                    agent = StartAgent(session, job);
                    (agentSession, startedAt) = (session, Stopwatch.GetTimestamp());
                }
                catch (Win32Exception e)
                {
                    ServiceInfo.Log($"Không mở được Agent trong phiên {session}: {e.Message} ({e.NativeErrorCode})");
                    if (_stop.WaitOne(3000)) break;
                }
            }
            WaitHandle.WaitAny(signals, 1000);
        }
        Stop(ref agent);
        CloseHandle(job);
        ServiceInfo.Log("Service dừng.");
    }

    private static void Stop(ref IntPtr agent)
    {
        if (agent == IntPtr.Zero) return;
        TerminateProcess(agent, 0);
        WaitForSingleObject(agent, 3000);
        CloseHandle(agent);
        agent = IntPtr.Zero;
    }

    private static unsafe IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        var limits = new JobLimits { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ };
        if (!SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, &limits, sizeof(JobLimits)))
            ServiceInfo.Log("Không đặt được job: " + Marshal.GetLastPInvokeErrorMessage());
        return job;
    }

    private static unsafe IntPtr StartAgent(uint session, IntPtr job)
    {
        const uint allAccess = 0xF01FF;
        if (!OpenProcessToken(GetCurrentProcess(), allAccess, out var own)) throw new Win32Exception();
        try
        {
            if (!DuplicateTokenEx(own, allAccess, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out var token)) throw new Win32Exception();
            try
            {
                if (!SetTokenInformation(token, 12 /* TokenSessionId */, &session, sizeof(uint))) throw new Win32Exception();
                fixed (char* app = ServiceInfo.ExePath, command = $"\"{ServiceInfo.ExePath}\" --agent", desktop = @"winsta0\default", directory = ServiceInfo.Directory)
                {
                    StartupInfo startup = default;
                    startup.Size = sizeof(StartupInfo);
                    startup.Desktop = desktop;
                    ProcessInfo process;
                    const uint flags = 0x4 /* SUSPENDED */ | 0x08000000 /* NO_WINDOW */;
                    if (!CreateProcessAsUser(token, app, command, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, directory, &startup, &process)) throw new Win32Exception();
                    AssignProcessToJobObject(job, process.Process);
                    ResumeThread(process.Thread);
                    CloseHandle(process.Thread);
                    return process.Process;
                }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(own); }
    }
}
