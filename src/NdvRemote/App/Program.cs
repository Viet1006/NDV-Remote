using System.ComponentModel;
using System.Diagnostics;
using NdvRemote.Net;
using NdvRemote.Service;

namespace NdvRemote.App;

/// <summary>Tham số dòng lệnh, chủ yếu để thử nghiệm trên một máy.</summary>
/// <param name="Loopback">--loopback: chỉ kết nối trong chính máy này qua 127.0.0.1.</param>
/// <param name="StartHidden">--tray: chỉ hiện biểu tượng ở khay, dùng khi tự chạy cùng Windows.</param>
internal sealed record AppOptions(string DataDirectory, bool Loopback, int Port, bool StartHidden = false)
{
    public bool IsTest => Loopback;

    public static AppOptions Parse(string[] args)
    {
        string Value(string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NDV Remote");
        return new AppOptions(Value("--data", data), args.Contains("--loopback"), int.TryParse(Value("--port", ""), out var p) ? p : Protocol.Port,
            args.Contains("--tray"));
    }
}

internal static class AppIcon
{
    public static Icon Load()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("app.ico")!;
        return new Icon(stream);
    }
}

/// <summary>Chỉ cho chạy một bản; mở lần hai thì hiện cửa sổ của bản đang chạy.</summary>
internal static class SingleInstance
{
    private const string Name = @"Local\NdvRemote.SingleInstance";
    private static EventWaitHandle? _event;
    private static RegisteredWaitHandle? _wait;

    public static bool TryAcquire(Action onSecondLaunch, bool showExisting = true)
    {
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, Name, out bool created);
        if (!created)
        {
            if (showExisting) handle.Set();
            handle.Dispose();
            return false;
        }
        _event = handle;
        _wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => onSecondLaunch(), null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }

    public static void ShowExisting()
    {
        if (EventWaitHandle.TryOpenExisting(Name, out var handle)) using (handle) handle.Set();
    }

    public static void Release()
    {
        _wait?.Unregister(null);
        _event?.Dispose();
        _event = null;
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "--service":
                System.ServiceProcess.ServiceBase.Run(new RemoteService());
                return 0;
            case "--agent":
                ApplicationConfiguration.Initialize();
                return Agent.Run();
            case "--install-service" or "--uninstall-service":
                ApplicationConfiguration.Initialize();
                RunSetup(args[0]);
                return 0;
        }
        var options = AppOptions.Parse(args);
        ApplicationConfiguration.Initialize();
        MainForm? form = null;
        try
        {
            void OnSecondLaunch() => form?.ShowWindowFromOtherInstance();
            if (!options.IsTest && !SingleInstance.TryAcquire(OnSecondLaunch, showExisting: false) &&
                !(!options.StartHidden && ReplaceOldInstance() && SingleInstance.TryAcquire(OnSecondLaunch, showExisting: false)))
            {
                if (!options.StartHidden) SingleInstance.ShowExisting();
                return 0;
            }
        }
        catch (UnauthorizedAccessException) { return 0; } // bản đang chạy có quyền admin nên bản này không chạm vào được
        form = new MainForm(Settings.Load(options.DataDirectory), options);
        Application.Run(form);
        SingleInstance.Release();
        return 0;
    }

    /// <summary>Mở bản mới khi bản khác đang chạy ở khay: hỏi rồi thay luôn, khỏi phải tự đi thoát bản cũ.</summary>
    private static bool ReplaceOldInstance()
    {
        using var current = Process.GetCurrentProcess();
        var others = Process.GetProcessesByName(current.ProcessName).Where(p => p.Id != current.Id && p.SessionId == current.SessionId).ToArray();
        try
        {
            foreach (var other in others)
            {
                string? version;
                // Tiến trình của service và cửa sổ cài đặt có quyền cao hơn nên không đọc được: bỏ qua, chỉ tìm app ở khay.
                try { version = other.MainModule?.FileVersionInfo.ProductVersion?.Split('+')[0]; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { continue; }
                if (version == null || version == ServiceInfo.ThisVersion) continue;
                if (MessageBox.Show($"NDV Remote bản {version} đang chạy. Tắt nó để dùng bản {ServiceInfo.ThisVersion}?\n\nKết nối và file đang chuyển (nếu có) sẽ bị ngắt.",
                        "NDV Remote", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return false;
                try { other.Kill(); return other.WaitForExit(5000); }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return other.HasExited; }
            }
            return false;
        }
        finally { foreach (var p in others) p.Dispose(); }
    }

    private static void RunSetup(string command)
    {
        if (!Installer.IsAdmin()) // mở từ Settings > Apps thì Windows không tự xin quyền
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, command) { UseShellExecute = true, Verb = "runas" }); }
            catch (Win32Exception) { }
            return;
        }
        if (command != "--uninstall-service")
        {
            // Máy do tổ chức quản lý thì hỏi lại; máy cá nhân cài thẳng, cửa sổ chính sẽ tự báo kết quả.
            if (!ServiceInfo.IsInstalled && Installer.IsManagedDevice()) Application.Run(new SetupForm());
            else Report(Installer.Install, null, "Không bật được điều khiển UAC và màn hình khóa: ");
            return;
        }
        if (MessageBox.Show("Gỡ chế độ hệ thống của NDV Remote? Sau đó máy khác không điều khiển được UAC và màn hình khóa nữa.",
                "NDV Remote", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        Report(Installer.Uninstall, "Đã gỡ xong.", "Không gỡ được: ");
    }

    private static void Report(Action action, string? done, string failed)
    {
        try
        {
            action();
            if (done != null) MessageBox.Show(done, "NDV Remote", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            MessageBox.Show(failed + e.Message, "NDV Remote", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
