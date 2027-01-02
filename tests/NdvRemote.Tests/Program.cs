// Chạy: dotnet run --project tests/NdvRemote.Tests -- [codec|capture|unit|auth|session|service|peer|peernet|peerui|clipboard|image|latency|perf|ram|close|ui]
// Không ghi tên nhóm thì chạy tất cả, trừ "latency", "perf", "ram", "close", "peernet", "peerui" và "ui" (mở cửa sổ thật).
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NdvRemote.App;
using NdvRemote.Input;
using NdvRemote.Net;
using NdvRemote.Service;
using NdvRemote.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Rectangle = System.Drawing.Rectangle;

internal static unsafe partial class Tests
{
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // Bộ dò này làm sập luôn cả lỗi null thông thường trong mã .NET, nên chỉ bật khi săn lỗi trong driver.
        if (Environment.GetEnvironmentVariable("NDV_CRASHTRACE") == "1") CrashTrace.Install();
        AppDomain.CurrentDomain.FirstChanceException += (_, e) => { if (e.Exception is NullReferenceException or AccessViolationException) Console.WriteLine("  LỖI NULL: " + e.Exception.Message + "\n" + new StackTrace(1)); };
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var groups = new Dictionary<string, Action> { ["codec"] = Codec, ["capture"] = Capture, ["unit"] = Unit, ["auth"] = Auth, ["session"] = Session, ["clipboard"] = ClipboardTest, ["image"] = ImageTest, ["latency"] = () => Latency(args), ["perf"] = () => Perf(args), ["ram"] = Ram, ["close"] = () => Close(args), ["service"] = () => ServiceMode(args), ["peer"] = () => Peer(args), ["peernet"] = PeerNet, ["peerui"] = () => PeerUi(args), ["ui"] = () => Ui(args) };
        foreach (var g in args.Length > 0 && groups.ContainsKey(args[0]) ? [args[0]] : groups.Keys.Where(k => k is not ("ui" or "peerui" or "peernet" or "latency" or "perf" or "ram" or "close")))
        {
            Console.WriteLine($"== {g}");
            try { groups[g](); }
            catch (Exception e) { Check(false, $"{g} ném lỗi: {e}"); }
        }
        Console.WriteLine(_failed == 0 ? "TẤT CẢ ĐẠT" : $"{_failed} LỖI");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  {(ok ? "đạt " : "LỖI ")} {what}");
        if (!ok) _failed++;
    }

    private static bool WaitFor(Func<bool> condition, int ms = 8000)
    {
        var w = Stopwatch.StartNew();
        while (w.ElapsedMilliseconds < ms)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    // ---- codec ----

    private static byte[] Pattern(int w, int h, int t)
    {
        var f = new byte[w * h * 3 / 2];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                f[y * w + x] = (byte)(((x + t * 4) / 24 + y / 24) % 2 == 0 ? 60 + x * 100 / w : 200 - y * 60 / h);
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w; x++) f[w * h + y * w + x] = (byte)(x % 2 == 0 ? 90 + x * 70 / w : 170 - y * 60 / h);
        return f;
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++) { double d = a[i] - b[i]; sum += d * d; }
        return sum == 0 ? 99 : 10 * Math.Log10(255 * 255 / (sum / a.Length));
    }

    private static byte[] Pack(byte* data, int stride, int coded, int w, int h)
    {
        var o = new byte[w * h * 3 / 2];
        for (int y = 0; y < h; y++) Marshal.Copy((nint)(data + y * stride), o, y * w, w);
        for (int y = 0; y < h / 2; y++) Marshal.Copy((nint)(data + (coded + y) * stride), o, w * h + y * w, w);
        return o;
    }

    /// <summary>Đọc khung giải nén về RAM để kiểm tra, dù khung nằm ở đâu.</summary>
    private sealed class Reader(GpuDevice? gpu) : IDisposable
    {
        private ComPtr<ID3D11Texture2D> _staging;

        public byte[] Read(in DecodedFrame f)
        {
            if (f.Texture == null) return Pack(f.Data, f.CodedWidth, f.CodedHeight, f.Width, f.Height);
            if (_staging.Get() == null && !Com.TryCreateTexture(gpu!.Device, (uint)f.CodedWidth, (uint)f.CodedHeight, DXGI_FORMAT.DXGI_FORMAT_NV12, D3D11_USAGE.D3D11_USAGE_STAGING, 0, 0x20000, ref _staging))
                throw new InvalidOperationException("staging");
            gpu!.Context->CopySubresourceRegion((ID3D11Resource*)_staging.Get(), 0, 0, 0, 0, (ID3D11Resource*)f.Texture, f.Slice, null);
            D3D11_MAPPED_SUBRESOURCE map;
            Com.Check(gpu.Context->Map((ID3D11Resource*)_staging.Get(), 0, D3D11_MAP.D3D11_MAP_READ, 0, &map), "Map");
            try { return Pack((byte*)map.pData, (int)map.RowPitch, f.CodedHeight, f.Width, f.Height); }
            finally { gpu.Context->Unmap((ID3D11Resource*)_staging.Get(), 0); }
        }

        public void Dispose() => _staging.Dispose();
    }

    private static void Codec()
    {
        using var gpu = new GpuDevice(null);
        foreach (var (w, h) in new[] { (1920, 1080), (1280, 720), (1366, 768) })
            foreach (var (hw, gpuDecode) in new[] { (true, true), (false, false), (false, true) })
            {
                using var enc = new H264Encoder(w, h, 30, 6_000_000, hw);
                if (hw && !enc.IsHardware) { Check(false, $"{w}x{h}: không mở được bộ nén phần cứng"); continue; }
                byte[]? last = null;
                int decoded = 0, sent = 0;
                using var reader = new Reader(gpu);
                using var dec = new H264Decoder(w, h, (in DecodedFrame f) => { decoded++; last = reader.Read(f); }, gpuDecode ? gpu : null);
                if (gpuDecode && !dec.UsesGpu) Check(false, "không giải nén được bằng card đồ họa");
                byte[] frame = [];
                double encMs = 0;
                const int n = 40;
                for (int i = 0; i < n; i++)
                {
                    frame = Pattern(w, h, Math.Min(i, 25));
                    var sw = Stopwatch.StartNew();
                    var packets = enc.Encode(frame);
                    encMs += sw.Elapsed.TotalMilliseconds;
                    foreach (var p in packets) { sent++; dec.Decode(p); }
                    if (i == 20) enc.SetBitrate(3_000_000);
                }
                double psnr = last == null ? 0 : Psnr(frame, last);
                Check(decoded >= n - 2 && psnr > 30, $"{w}x{h} [{enc.Name}, giải nén bằng {(dec.UsesGpu ? "card" : "CPU")}] nén {sent}, giải {decoded}/{n}, PSNR {psnr:0.0} dB, nén {encMs / n:0.0} ms/khung");
            }
    }

    private static void Capture()
    {
        using var cap = new ScreenCapturer();
        foreach (int maxH in new[] { 4096, 720 })
        {
            cap.SetOutputSize(maxH);
            var r = WaitCapture(cap);
            var nv12 = new byte[cap.Width * cap.Height * 3 / 2];
            var sw = Stopwatch.StartNew();
            cap.ReadNv12(nv12);
            double ms = sw.Elapsed.TotalMilliseconds;
            int distinct = nv12.AsSpan(0, cap.Width * cap.Height).ToArray().Distinct().Count();
            Check(distinct > 8, $"chụp {cap.ScreenWidth}x{cap.ScreenHeight} -> {cap.Width}x{cap.Height} ({r}), {distinct} mức sáng, đọc {ms:0.0} ms");
            byte[]? last = null;
            using var enc = new H264Encoder(cap.Width, cap.Height, 30, 12_000_000);
            using var dec = new H264Decoder(cap.Width, cap.Height, (in DecodedFrame f) => last = Pack(f.Data, f.CodedWidth, f.CodedHeight, f.Width, f.Height));
            for (int i = 0; i < 20; i++) foreach (var p in enc.Encode(nv12)) dec.Decode(p);
            double psnr = last == null ? 0 : Psnr(nv12, last);
            Check(psnr > 32, $"màn hình thật sau nén/giải nén: PSNR {psnr:0.0} dB");

            // Đường đi hoàn toàn trên card đồ họa, so với ảnh gốc đọc qua RAM
            using var genc = new H264Encoder(cap.Width, cap.Height, 30, 12_000_000, gpu: cap.Gpu);
            Check(genc.UsesGpuInput, "nén thẳng từ card đồ họa: " + genc.Name);
            if (!genc.UsesGpuInput) continue;
            using var reader = new Reader(cap.Gpu);
            byte[]? glast = null;
            int count = 0;
            using var gdec = new H264Decoder(cap.Width, cap.Height, (in DecodedFrame f) => { count++; glast = reader.Read(f); }, cap.Gpu);
            sw.Restart();
            for (int i = 0; i < 20; i++) foreach (var p in genc.Encode(cap.RenderNv12(i % ScreenCapturer.GpuSlots))) gdec.Decode(p);
            ms = sw.Elapsed.TotalMilliseconds / 20;
            psnr = glast == null ? 0 : Psnr(nv12, glast);
            Check(count == 20 && psnr > 32, $"toàn bộ trên card đồ họa: {count}/20 khung, PSNR {psnr:0.0} dB, cả vòng {ms:0.0} ms/khung");
        }
    }

    private static CaptureResult WaitCapture(ScreenCapturer cap)
    {
        var r = CaptureResult.NoChange;
        for (int i = 0; i < 20 && r == CaptureResult.NoChange; i++) r = cap.Capture(50);
        return r;
    }

    // ---- unit ----

    private static void Unit()
    {
        Check(Tailscale.IsTailnetAddress(IPAddress.Parse("100.64.0.1")) && Tailscale.IsTailnetAddress(IPAddress.Parse("100.127.255.254")), "nhận IP Tailscale");
        Check(!new[] { "100.63.1.1", "100.128.0.1", "192.168.1.5", "127.0.0.1", "8.8.8.8", "::1" }.Any(s => Tailscale.IsTailnetAddress(IPAddress.Parse(s))), "từ chối IP ngoài Tailscale");

        var peers = Tailscale.ParsePeers("""{"Self":{"HostName":"me"},"Peer":{"a":{"HostName":"cu","TailscaleIPs":["100.70.1.1"],"Online":false},"b":{"HostName":"may-nha","TailscaleIPs":["fd7a::1","100.80.2.3"],"Online":true},"c":{"HostName":"loi"}}}""");
        Check(peers.Count == 2 && peers[0].Name == "may-nha" && peers[0].Address.ToString() == "100.80.2.3", "đọc danh sách máy, máy đang bật lên đầu");
        Check(Tailscale.ParsePeers("""{"Peer":null}""").Count == 0, "danh sách máy rỗng");
        OwnDevicesTest();

        bool exact = true;
        foreach (int len in new[] { 1920, 1366, 2560, 3840, 1080 })
            for (int px = 0; px < len; px++) exact &= (int)((long)ViewerForm.Normalize(px, len) * len / 65536) == px;
        Check(exact, "tọa độ chuột tỉ lệ 1:1 trúng từng điểm ảnh");
        Check(VideoRenderer.Fit(1920, 1080, 1000, 1000) == new Rectangle(0, 219, 1000, 562), "giữ tỉ lệ hình");

        var hook = new KeyboardHook();
        var sent = new List<(ushort Vk, KeyFlags F)>();
        int toggles = 0;
        hook.KeyPressed += (vk, _, f) => sent.Add((vk, f));
        hook.ToggleFullScreen += () => toggles++;
        Native.KbdHook K(uint vk, bool up = false, bool ext = false) => new() { Vk = vk, Scan = 1, Flags = (up ? 0x80u : 0) | (ext ? 1u : 0) };
        Check(!hook.Process(K(0xA4, up: true)) && sent.Count == 0, "nhả phím nhấn từ trước không bị nuốt (Alt không kẹt)");
        Check(hook.Process(K(0xA4)) && hook.Process(K(0x09)) && hook.Process(K(0x5B)), "Alt+Tab, phím Windows gửi sang máy kia");
        hook.Process(K(0x09, true)); hook.Process(K(0x5B, true));
        hook.CaptureSystemKeys = false;
        Check(!hook.Process(K(0x09)) && !hook.Process(K(0x5B)) && !hook.Process(K(0x5B, true)) && hook.Process(K(0x41)), "tắt gửi phím hệ thống thì Alt+Tab, Windows ở lại máy này");
        hook.Process(K(0xA2)); hook.Process(K(0x0D)); hook.Process(K(0x0D));
        Check(toggles == 1 && sent.All(s => s.Vk != 0x0D), "Ctrl+Alt+Enter đổi toàn màn hình đúng một lần, không gửi đi");
        sent.Clear();
        hook.Process(K(0xA1, ext: true));
        Check(sent.Single().F == KeyFlags.None, "Shift phải không bị gắn cờ mở rộng");

        var dir = Path.Combine(Path.GetTempPath(), "ndv-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = Settings.Load(dir);
            s.AutoSystemMode = false;
            s.RememberDevice("100.80.2.3", "may-nha", "bí mật 123");
            var again = Settings.Load(dir);
            Check(!again.AutoSystemMode && again.GetDevicePassword("100.80.2.3") == "bí mật 123", "lưu và đọc lại cài đặt");
            var raw = File.ReadAllText(Path.Combine(dir, "settings.json"));
            Check(!raw.Contains("123\""), "mật khẩu không nằm dạng chữ thường trong file");
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{hỏng");
            Check(Settings.Load(dir) is { AutoSystemMode: true, Devices.Count: 0 }, "file cài đặt hỏng thì tạo lại");
        }
        finally { Directory.Delete(dir, true); }

        foreach (var id in CursorTracker.StandardIds)
        {
            var c = CursorTracker.Parse(new PacketWriter().U8(CursorTracker.Standard).U16(id).ToArray(), out _);
            if (c == null) Check(false, $"con trỏ {id}");
        }
        var bmp = CursorTracker.Parse(new PacketWriter().U8(CursorTracker.Bitmap).U16(32).U16(32).U16(3).U16(4).Bytes(new byte[32 * 32 * 4]).ToArray(), out var owned);
        Check(bmp != null && owned != IntPtr.Zero && bmp.HotSpot == new Point(3, 4), "dựng con trỏ tùy biến");
        Native.DestroyIcon(owned);
        bool threw = false;
        try { CursorTracker.Parse(new PacketWriter().U8(CursorTracker.Bitmap).U16(32).U16(32).U16(0).U16(0).ToArray(), out _); }
        catch (InvalidDataException) { threw = true; }
        Check(threw, "gói con trỏ thiếu dữ liệu bị từ chối");
    }

    // ---- auth ----

    private static (ViewerState State, string Text) TryLogin(int port, string password, string host = "127.0.0.1", bool loopback = true)
    {
        (ViewerState, string)? result = null;
        using var c = new ViewerClient(host, password, 0, loopback, port);
        c.StateChanged += (s, t) => { if (s != ViewerState.Connecting && result == null) result = (s, t); };
        c.Start();
        WaitFor(() => result != null, 12000);
        return result ?? (ViewerState.Connecting, "hết giờ");
    }

    private static void OwnDevicesTest()
    {
        const string status = """
            {"Self":{"UserID":7,"TailscaleIPs":["100.70.0.1"]},"Peer":{
              "a":{"UserID":7,"TailscaleIPs":["fd7a::1","100.70.0.2"]},
              "b":{"UserID":8,"TailscaleIPs":["100.70.0.3"]},
              "c":{"UserID":7,"Tags":["tag:server"],"TailscaleIPs":["100.70.0.4"]},
              "d":{"UserID":7,"ShareeNode":true,"TailscaleIPs":["100.70.0.5"]},
              "e":{"TailscaleIPs":["100.70.0.6"]}}}
            """;
        static IPAddress Ip(int last) => IPAddress.Parse("100.70.0." + last);
        var info = Tailscale.ParseInfo(status);
        Check(info is { Owner: 7 } && info.Devices.SequenceEqual([Ip(2)]), "chỉ tính máy cùng tài khoản, bỏ máy người khác, máy gắn tag, máy được chia sẻ");
        Check(Tailscale.ParseInfo("""{"Self":{"UserID":7,"Tags":["tag:x"]},"Peer":null}""") == null && Tailscale.ParseInfo("""{"Peer":null}""") == null && Tailscale.ParseInfo("[]") == null, "không rõ tài khoản thì không nhận ai");

        TailnetInfo? answer = info;
        var normal = new OwnDevices(null, () => answer);
        Check(normal.Contains(Ip(2)) && !normal.Contains(Ip(1)) && !normal.Contains(Ip(3)) && !normal.Contains(Ip(4)), "chế độ thường: nhận máy mình, từ chối máy lạ và chính máy này");
        answer = null;
        Check(!new OwnDevices(null, () => answer).Contains(Ip(2)), "chế độ thường: không hỏi được Tailscale thì từ chối");

        var saved = new TailnetInfo(7, [Ip(2)]);
        var pinned = new OwnDevices(saved, () => answer);
        Check(pinned.Contains(Ip(2)) && !pinned.Contains(Ip(3)), "chế độ hệ thống: không hỏi được thì dùng danh sách đã lưu");
        answer = new TailnetInfo(9, [Ip(2), Ip(3)]);
        pinned = new OwnDevices(saved, () => answer);
        Check(!pinned.Contains(Ip(2)) && !pinned.Contains(Ip(3)), "chế độ hệ thống: Tailscale đổi sang tài khoản khác thì từ chối hết");
        answer = new TailnetInfo(7, [Ip(9)]);
        TailnetInfo? updated = null;
        pinned = new OwnDevices(saved, () => answer);
        pinned.Updated += i => updated = i;
        Check(pinned.Contains(Ip(9)) && !pinned.Contains(Ip(2)) && updated == answer, "thêm máy mới, gỡ máy cũ trong Tailscale thì tự cập nhật");

        // Chạy thật qua địa chỉ Tailscale của máy này (cổng khác với app đang mở)
        if (Tailscale.GetLocalAddress() is not { } own) { Console.WriteLine("  BỎ QUA: máy này chưa bật Tailscale"); return; }
        var real = Tailscale.GetInfo();
        Check(real is { Owner: > 0 } && !real.Devices.Contains(own), $"hỏi Tailscale thật: {real?.Devices.Count} máy khác cùng tài khoản");
        foreach (bool allow in new[] { false, true })
        {
            int port = allow ? 47932 : 47931;
            var list = allow ? new OwnDevices(null, () => new TailnetInfo(1, [own])) : new OwnDevices(null, Tailscale.GetInfo);
            using var host = new HostServer(Protocol.OpenPassword, false, port) { Allowed = list };
            host.Start();
            WaitFor(() => host.Address != null);
            var (state, text) = TryLogin(port, Protocol.OpenPassword, own.ToString(), false);
            Check(allow ? state == ViewerState.Connected : text.Contains("cùng tài khoản"), allow ? "máy có trong danh sách thì vào thẳng" : "máy không có trong danh sách thì bị từ chối, báo rõ lý do");
        }
        using (var host = new HostServer(Protocol.OpenPassword, false, 47933))
        {
            host.Start();
            WaitFor(() => host.Address != null);
            Check(TryLogin(47933, Protocol.OpenPassword, own.ToString(), false).State == ViewerState.Failed, "quên đặt danh sách thì từ chối chứ không mở toang");
        }
    }

    private static void Auth()
    {
        const int port = 47921;
        Check(TryLogin(port, "x").Text.Contains("chưa bật"), "máy kia chưa bật: báo đúng lý do");
        Check(TryLogin(port, "x", "192.168.1.1", false).Text.Contains("không thuộc mạng Tailscale"), "không gửi gì ra ngoài mạng Tailscale");

        using var host = new HostServer("matkhau-dung", true, port);
        host.Start();
        Check(WaitFor(() => host.Address != null), "mở cổng chờ");

        using (var lan = new TcpClient())
        {
            var ip = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            bool open = false;
            if (ip != null) try { open = lan.ConnectAsync(ip, port).Wait(1500) && lan.Connected; } catch (AggregateException) { }
            Check(!open, "không mở cổng ra mạng LAN");
        }

        // Dữ liệu rác và gói quá dài trước khi đăng nhập
        foreach (var junk in new[] { new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 1 }, "GET / HTTP/1.1\r\n\r\n"u8.ToArray(), [2, 0, 0, 0, (byte)Msg.MouseMove, 0] })
        {
            using var t = new TcpClient("127.0.0.1", port) { ReceiveTimeout = 3000 };
            var st = t.GetStream();
            st.Write(junk);
            int read = 0, total = 0;
            var buf = new byte[256];
            try { while ((read = st.Read(buf)) > 0) total += read; } catch (IOException) { read = t.Connected && total == 0 ? -1 : 0; }
            Check(read == 0 && host.Session == null, $"ngắt kết nối gửi rác ({junk.Length} byte)");
        }

        Check(TryLogin(port, "matkhau-dung").State == ViewerState.Connected, "đúng mật khẩu thì vào được");
        for (int i = 0; i < 5; i++)
            if (TryLogin(port, "sai" + i).Text != "Sai mật khẩu.") Check(false, "sai mật khẩu lần " + i);
        Check(TryLogin(port, "matkhau-dung").Text.Contains("quá nhiều lần"), "sai 5 lần thì khóa 1 phút, kể cả đúng mật khẩu");

        // Máy giả mạo: chấp nhận mọi mật khẩu nhưng không chứng minh được là biết mật khẩu
        var fake = new TcpListener(IPAddress.Loopback, port + 1);
        fake.Start();
        var fakeTask = Task.Run(() =>
        {
            using var c = new Connection(fake.AcceptSocket());
            c.WriteNow(Msg.Challenge, new PacketWriter().U8(Protocol.Version).Bytes(new byte[32]).ToArray());
            c.Read(out _);
            c.WriteNow(Msg.LoginResult, new PacketWriter().U8(0).Bytes(new byte[32]).Text("gia-mao").ToArray());
            Thread.Sleep(500);
        });
        Check(TryLogin(port + 1, "matkhau-dung").Text.Contains("Không xác thực"), "từ chối máy giả mạo");
        fakeTask.Wait();
        fake.Stop();
    }

    // ---- session ----

    [DllImport("user32.dll")] private static extern int GetMessageW(out Message m, IntPtr w, uint a, uint b);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    /// <summary>Bắt rồi chặn các sự kiện do app giả lập, để thử được mà không đụng tới máy người dùng.</summary>
    private sealed class InputSink : IDisposable
    {
        public readonly List<(int X, int Y, int Msg, int Data)> Mouse = [];
        public readonly List<(uint Vk, uint Scan, uint Flags)> Keys = [];
        private readonly Native.HookProc _m, _k;
        private uint _thread;

        public InputSink()
        {
            _m = (c, w, l) =>
            {
                if (c == 0 && Marshal.ReadIntPtr(l, 24) == (nint)Native.InjectedTag)
                {
                    lock (Mouse) Mouse.Add((Marshal.ReadInt32(l), Marshal.ReadInt32(l, 4), (int)w, Marshal.ReadInt32(l, 8) >> 16));
                    return 1;
                }
                return Native.CallNextHookEx(0, c, w, l);
            };
            _k = (c, w, l) =>
            {
                var e = Marshal.PtrToStructure<Native.KbdHook>(l);
                if (c == 0 && e.Extra == Native.InjectedTag)
                {
                    lock (Keys) Keys.Add((e.Vk, e.Scan, e.Flags));
                    return 1;
                }
                return Native.CallNextHookEx(0, c, w, l);
            };
            using var ready = new ManualResetEventSlim();
            new Thread(() =>
            {
                _thread = GetCurrentThreadId();
                var h1 = Native.SetWindowsHookEx(14, _m, Native.GetModuleHandle(0), 0);
                var h2 = Native.SetWindowsHookEx(13, _k, Native.GetModuleHandle(0), 0);
                ready.Set();
                while (GetMessageW(out _, 0, 0, 0) > 0) { }
                Native.UnhookWindowsHookEx(h1);
                Native.UnhookWindowsHookEx(h2);
            }) { IsBackground = true }.Start();
            ready.Wait();
        }

        public void Dispose() => PostThreadMessageW(_thread, 0x12, 0, 0);
    }

    private static void Session()
    {
        const int port = 47931;
        using var sink = new InputSink();
        using var host = new HostServer("phien-thu-1", true, port);
        string? hostClip = null, viewerClip = null;
        host.ClipboardReceived += t => hostClip = t;
        host.Start();
        WaitFor(() => host.Address != null);

        using var viewer = new ViewerClient("127.0.0.1", "phien-thu-1", 1, true, port);
        int frames = 0, cursors = 0;
        Size size = default;
        ViewerStats? stats = null;
        var states = new List<ViewerState>();
        string lastText = "";
        viewer.FrameDecoded += (in DecodedFrame _) => Interlocked.Increment(ref frames);
        viewer.CursorChanged += _ => cursors++;
        viewer.VideoSizeChanged += s => size = s;
        viewer.StatsUpdated += s => stats = s;
        viewer.ClipboardReceived += t => viewerClip = t;
        viewer.StateChanged += (s, t) => { lock (states) states.Add(s); lastText = t; };
        var sw = Stopwatch.StartNew();
        viewer.Start();
        Check(WaitFor(() => frames > 0), $"khung hình đầu tiên sau {sw.ElapsedMilliseconds} ms");
        Check(WaitFor(() => frames >= 10), $"hình {size.Width}x{size.Height}, bộ nén: {viewer.EncoderName}");
        Check(cursors > 0, "nhận được hình con trỏ");
        Check(WaitFor(() => stats is { PingMs: > 0 }), $"ping {stats?.PingMs:0.00} ms");

        lock (sink.Mouse) sink.Mouse.Clear();
        viewer.SendMouseMove(ViewerForm.Normalize(500, size.Width), ViewerForm.Normalize(300, size.Height));
        Check(WaitFor(() => { lock (sink.Mouse) return sink.Mouse.Any(m => m is { Msg: 0x200, X: 500, Y: 300 }); }, 2000), "di chuột tới đúng điểm (500, 300)");
        ushort cx = ViewerForm.Normalize(640, size.Width), cy = ViewerForm.Normalize(360, size.Height);
        viewer.SendMouseButton(MouseBtn.Right, true, cx, cy);
        viewer.SendMouseButton(MouseBtn.Right, false, cx, cy);
        viewer.SendWheel(-120, false);
        Check(WaitFor(() => { lock (sink.Mouse) return sink.Mouse.Any(m => m.Msg == 0x204) && sink.Mouse.Any(m => m.Msg == 0x205) && sink.Mouse.Any(m => m is { Msg: 0x20A, Data: -120 }); }, 2000), "bấm chuột phải, lăn chuột");

        viewer.SendKey(0x41, 0x1E, KeyFlags.None);
        viewer.SendKey(0x41, 0x1E, KeyFlags.Up);
        viewer.SendKey(0x25, 0x4B, KeyFlags.Extended);
        viewer.SendKey(0x25, 0x4B, KeyFlags.Extended | KeyFlags.Up);
        viewer.SendKey(0xE7, 'ế', KeyFlags.Unicode);
        viewer.SendKey(0xE7, 'ế', KeyFlags.Unicode | KeyFlags.Up);
        Check(WaitFor(() => { lock (sink.Keys) return sink.Keys.Count >= 6; }, 2000), "nhận đủ phím");
        lock (sink.Keys)
        {
            Check(sink.Keys.Any(k => k is { Vk: 0x41, Scan: 0x1E }), "phím A");
            Check(sink.Keys.Any(k => k.Vk == 0x25 && (k.Flags & 1) != 0), "phím mũi tên trái (mở rộng)");
            Check(sink.Keys.Any(k => k.Vk == 0xE7 && k.Scan == 'ế'), "ký tự tiếng Việt 'ế'");
            sink.Keys.Clear();
        }

        viewer.SendClipboard("Xin chào từ máy điều khiển ✓");
        host.Session!.SendClipboard("Trả lời\r\ntừ máy kia");
        Check(WaitFor(() => hostClip == "Xin chào từ máy điều khiển ✓" && viewerClip == "Trả lời\r\ntừ máy kia", 2000), "clipboard hai chiều, có dấu");

        viewer.SetQuality(0);
        Check(WaitFor(() => size.Height == 720), "đổi chất lượng khi đang xem: " + size);
        int before = frames;
        Check(WaitFor(() => frames > before, 3000), "vẫn có hình sau khi đổi");

        // Đang giữ Shift mà rớt mạng thì máy kia phải tự nhả
        viewer.SendKey(0xA0, 0x2A, KeyFlags.None);
        WaitFor(() => { lock (sink.Keys) return sink.Keys.Count >= 1; }, 2000);
        var first = host.Session;
        typeof(ViewerClient).GetField("_connection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(viewer).As<Connection>().Close();
        Check(WaitFor(() => { lock (sink.Keys) return sink.Keys.Any(k => k.Vk is 0xA0 or 0x10 && (k.Flags & 0x80) != 0); }, 3000), "rớt mạng thì nhả phím đang giữ");
        Check(WaitFor(() => { lock (states) return states[^1] == ViewerState.Connected && states.Contains(ViewerState.Reconnecting); } , 10000) && host.Session != first, "tự kết nối lại");
        before = frames;
        Check(WaitFor(() => frames > before), "có hình sau khi kết nối lại");

        // Máy thứ hai vào thì máy đầu bị thay và không giành lại
        using var second = new ViewerClient("127.0.0.1", "phien-thu-1", 0, true, port);
        int secondFrames = 0;
        string secondText = "";
        second.FrameDecoded += (in DecodedFrame _) => Interlocked.Increment(ref secondFrames);
        second.StateChanged += (_, t) => secondText = t;
        second.Start();
        Check(WaitFor(() => secondFrames > 0) && WaitFor(() => lastText.Contains("thay thế")), "phiên mới thay phiên cũ, báo đúng lý do");
        host.Kick();
        Check(WaitFor(() => secondText.Contains("đã ngắt")) && WaitFor(() => host.Session == null), "máy bị điều khiển chủ động ngắt");
    }

    private static T As<T>(this object? o) => (T)o!;

    // ---- service ----

    /// <summary>Phần của chế độ hệ thống thử được mà không cần quyền admin. UAC và màn hình khóa phải thử tay sau khi cài.</summary>
    private static void ServiceMode(string[] args)
    {
        Check(sizeof(ServiceNative.StartupInfo) == 104 && sizeof(ServiceNative.ProcessInfo) == 24 && sizeof(ServiceNative.JobLimits) == 144, "cấu trúc Win32 đúng kích thước");

        var job = ServiceNative.CreateJobObject(0, 0);
        var limits = new ServiceNative.JobLimits { LimitFlags = 0x2000 };
        bool set = ServiceNative.SetInformationJobObject(job, 9, &limits, sizeof(ServiceNative.JobLimits));
        using (var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            bool assigned = ServiceNative.AssignProcessToJobObject(job, child.Handle);
            ServiceNative.CloseHandle(job);
            Check(set && assigned && child.WaitForExit(3000), "service tắt thì tiến trình con tắt theo");
        }

        InputDesktop.Enabled = true;
        bool first = false, second = true;
        string? name = null;
        var t = new Thread(() => { first = InputDesktop.Sync(); second = InputDesktop.Sync(); name = InputDesktop.CurrentName; });
        t.Start();
        t.Join();
        Check(first && !second && name == "Default", $"gắn luồng vào desktop đang hiện: {name}");

        const int port = 47981;
        string pipeName = "NdvRemote.Test." + Environment.ProcessId;
        var logs = new List<string>();
        using (var sink = new InputSink())
        using (var host = new HostServer(HostCredential.FromPassword("che-do-he-thong"), true, port))
        using (var pipe = new AgentPipeServer(host, pipeName))
        {
            host.Log += m => { lock (logs) logs.Add(m); };
            host.Start();
            pipe.Start();
            WaitFor(() => host.Address != null);
            AgentStatus? Status() => AgentPipeClient.GetStatusAsync(pipeName).GetAwaiter().GetResult();
            Check(Status() is { Address: "127.0.0.1", Viewer: null }, "hỏi trạng thái qua kênh nội bộ");
            int frames = 0;
            string text = "";
            using var viewer = new ViewerClient("127.0.0.1", "che-do-he-thong", 1, true, port);
            viewer.FrameDecoded += (in DecodedFrame _) => Interlocked.Increment(ref frames);
            viewer.StateChanged += (_, m) => text = m;
            viewer.Start();
            Check(WaitFor(() => frames > 5), "có hình khi bật theo dõi desktop");
            viewer.SendKey(0x41, 0x1E, KeyFlags.None);
            viewer.SendKey(0x41, 0x1E, KeyFlags.Up);
            Check(WaitFor(() => { lock (sink.Keys) return sink.Keys.Count(k => k.Vk == 0x41) >= 2; }, 2000), "phím vẫn tới nơi");
            Check(Status()?.Viewer == Environment.MachineName, "trạng thái báo đúng máy đang điều khiển");
            AgentPipeClient.KickAsync(pipeName).GetAwaiter().GetResult();
            Check(WaitFor(() => text.Contains("đã ngắt")), "ngắt được từ cửa sổ của người dùng");
            lock (logs) Check(logs.Any(l => l.Contains("bộ nén")) && !logs.Any(l => l.Contains("che-do-he-thong")), "nhật ký có thông tin cần, không lộ mật khẩu");
        }
        InputDesktop.Enabled = false;
        Check(AgentPipeClient.GetStatusAsync(pipeName).GetAwaiter().GetResult() == null, "service tắt thì báo không có trạng thái");

        using (var host = new HostServer(HostCredential.FromPassword("che-do-he-thong"), true, port + 1) { RejectLocal = true })
        {
            host.Start();
            WaitFor(() => host.Address != null);
            Check(TryLogin(port + 1, "che-do-he-thong").State == ViewerState.Failed && host.Session == null, "chế độ hệ thống từ chối kết nối từ chính máy đó, dù đúng mật khẩu");
        }

        if (args.Length < 2) return;
        void Shot(Form f, string file)
        {
            for (int i = 0; i < 60; i++) { Application.DoEvents(); Thread.Sleep(5); }
            using var b = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
            b.Save(Path.Combine(args[1], file));
        }
        using (var setup = new SetupForm())
        {
            setup.Show();
            Shot(setup, "setup-managed.png");
            if (Installer.IsAdmin()) Console.WriteLine("  BỎ QUA: đang có quyền admin nên không thử cài để tránh cài thật");
            else
            {
                bool before = ServiceInfo.IsInstalled;
                var apply = (Task)typeof(SetupForm).GetMethod("Apply", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(setup, null)!;
                while (!apply.IsCompleted) { Application.DoEvents(); Thread.Sleep(5); }
                Check(apply.IsCompletedSuccessfully && setup.Visible && ServiceInfo.IsInstalled == before, "thiếu quyền admin thì báo lỗi, không cài dở dang");
                Shot(setup, "setup-error.png");
            }
        }
        var dir = Path.Combine(Path.GetTempPath(), "ndv-svc-" + Guid.NewGuid().ToString("N"));
        var main = new MainForm(Settings.Load(dir), new AppOptions(dir, true, port + 2, StartHidden: true));
        main.Show();
        Check(!main.Visible, "tự chạy cùng Windows thì chỉ nằm ở khay");
        main.Show();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        for (int i = 0; i < 100; i++) { Application.DoEvents(); Thread.Sleep(5); }
        var link = (Control)typeof(MainForm).GetField("_serviceLink", flags)!.GetValue(main)!;
        link.Visible = true; // chế độ thử (loopback) giấu link này đi
        Shot(main, "main-install-link.png");
        Check(link.Parent!.Parent!.ClientRectangle.Contains(link.Parent.Parent.RectangleToClient(link.RectangleToScreen(link.ClientRectangle))), "link cài chế độ hệ thống không bị cắt");
        typeof(MainForm).GetField("_agent", flags)!.SetValue(main, new AgentStatus("100.90.1.2", "MAY-CUA-TOI", null));
        typeof(MainForm).GetField("_serviceMode", flags)!.SetValue(main, true);
        typeof(MainForm).GetMethod("UpdateHostUi", flags)!.Invoke(main, null);
        Shot(main, "main-service.png");
        typeof(MainForm).GetMethod("ExitApp", flags)!.Invoke(main, null);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // ---- clipboard ----

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowStationW(string? name, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);

    /// <summary>Chạy trong một window station riêng: clipboard ở đó tách hẳn, không đụng vào thứ người dùng đang copy.</summary>
    private static void ClipboardTest()
    {
        IntPtr own = GetProcessWindowStation(), station = CreateWindowStationW(null, 0, 0x037F, IntPtr.Zero);
        if (station == IntPtr.Zero || !SetProcessWindowStation(station)) { Check(false, $"không tạo được clipboard riêng (lỗi {Marshal.GetLastWin32Error()})"); return; }
        try
        {
            var desktop = CreateDesktopW("NdvTest", IntPtr.Zero, IntPtr.Zero, 0, 0x01FF, IntPtr.Zero);
            var thread = new Thread(() =>
            {
                try
                {
                    if (GetProcessWindowStation() == own || !SetThreadDesktop(desktop)) { Check(false, $"không vào được clipboard riêng (lỗi {Marshal.GetLastWin32Error()})"); return; }
                    WindowsFormsSynchronizationContext.AutoInstall = false; // nếu không DoEvents sẽ gỡ mất dòng dưới
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext()); // như trong cửa sổ app
                    ClipboardSteps();
                }
                catch (Exception e) { Check(false, $"clipboard ném lỗi: {e}"); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        finally { SetProcessWindowStation(own); }
    }

    private static void ClipboardSteps()
    {
        void Pump() { for (int i = 0; i < 60; i++) { Application.DoEvents(); Thread.Sleep(5); } }
        var copied = new List<string>();
        using (var sync = new ClipboardSync())
        {
            sync.TextCopied += copied.Add;
            Clipboard.SetText("người dùng copy");
            Pump();
            Check(copied.SequenceEqual(["người dùng copy"]), "phát hiện chữ vừa copy, báo đúng một lần");
            sync.Set("từ máy kia gửi sang");
            Pump();
            Check(ClipboardSync.Read() == "từ máy kia gửi sang" && copied.Count == 1, "chữ từ máy kia vào clipboard, không bị gửi ngược lại");
        }
        ClipboardImageTest(Pump);
        ClipboardAppTest(Pump);
    }

    // ---- latency ----

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);

    /// <summary>Đổi màu một ô nhỏ trên màn hình rồi đo xem bao lâu sau thì khung giải nén có màu mới.</summary>
    private static void Latency(string[] args)
    {
        using var host = new HostServer("do-do-tre-1", true, 47951);
        host.Start();
        WaitFor(() => host.Address != null);
        using var box = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(0, 0, 96, 96), TopMost = true, ShowInTaskbar = false, BackColor = Color.Black };
        box.Show();
        // Máy có thể đang được dùng: tìm chỗ mà ô màu không bị cửa sổ khác che.
        Point Centre() => new(box.Left + box.Width / 2, box.Top + box.Height / 2);
        var area = Screen.PrimaryScreen!.Bounds;
        bool visible = false;
        for (int n = 0; n < 12 && !visible; n++)
        {
            box.Location = new Point((area.Width - box.Width) * (n % 4) / 3, (area.Height - 140) * (n / 4) / 2);
            box.BringToFront();
            for (int i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(5); }
            visible = WindowFromPoint(Centre()) == box.Handle;
        }
        Check(visible, $"ô màu hiện rõ ở {box.Location}");
        if (!visible) return;
        var centre = Centre();
        foreach (int quality in args.Length > 1 ? [int.Parse(args[1])] : new[] { 1, 2, 4 })
        {
            int luma = -1, frames = 0;
            long changedAt = 0;
            var pings = new List<double>();
            using var gpu = new GpuDevice(null);
            using var reader = new Reader(gpu);
            using var viewer = new ViewerClient("127.0.0.1", "do-do-tre-1", quality, true, 47951);
            viewer.GpuProvider = () => gpu;
            viewer.FrameDecoded += (in DecodedFrame f) =>
            {
                frames++;
                int px = centre.X * f.Width / area.Width, py = centre.Y * f.Height / area.Height;
                int v = reader.Read(f)[py * f.Width + px] > 128 ? 1 : 0;
                if (v != luma) { luma = v; Volatile.Write(ref changedAt, Stopwatch.GetTimestamp()); }
            };
            viewer.StatsUpdated += s => { lock (pings) pings.Add(s.PingMs); };
            viewer.Start();
            WaitFor(() => frames > 20);
            var times = new List<double>();
            for (int i = 0; i < 24; i++)
            {
                bool white = i % 2 == 0;
                long start = Stopwatch.GetTimestamp();
                box.BackColor = white ? Color.White : Color.Black;
                box.Refresh();
                var w = Stopwatch.StartNew();
                while (luma != (white ? 1 : 0) && w.ElapsedMilliseconds < 1000) { Application.DoEvents(); Thread.Sleep(1); }
                if (luma == (white ? 1 : 0)) times.Add(Stopwatch.GetElapsedTime(start, Volatile.Read(ref changedAt)).TotalMilliseconds);
                for (int k = 0; k < 15 + i % 5 * 7; k++) { Application.DoEvents(); Thread.Sleep(5); }
            }
            // Chuyển động liên tục để đo số hình/giây
            int before = frames;
            var run = Stopwatch.StartNew();
            for (int i = 0; run.ElapsedMilliseconds < 3000; i++) { box.BackColor = Color.FromArgb(i * 3 % 256, 80, 80); box.Refresh(); Thread.Sleep(5); }
            double fps = (frames - before) / run.Elapsed.TotalSeconds;
            times.Sort();
            double p;
            lock (pings) p = pings.Skip(1).DefaultIfEmpty(-1).Average();
            if (WindowFromPoint(centre) != box.Handle) { Console.WriteLine("  BỎ QUA: ô màu bị che giữa chừng, cần đo lại"); continue; }
            Check(times.Count == 24 && times[12] < 100 && fps > QualityPreset.Get(quality).Fps * 0.8,
                $"{QualityPreset.Get(quality).Name}: trễ giữa {times.ElementAtOrDefault(12):0} ms, tệ nhất {times.LastOrDefault():0} ms, {fps:0} hình/giây, ping {p:0.0} ms");
        }
    }

    // ---- perf ----

    /// <summary>Đo CPU và RAM khi vừa gửi vừa nhận trong cùng tiến trình: "perf gpu [mức]" so với "perf cpu [mức]" (cách làm cũ).</summary>
    private static void Perf(string[] args)
    {
        bool gpu = args.ElementAtOrDefault(1) != "cpu";
        int quality = args.Length > 2 ? int.Parse(args[2]) : 2;
        H264Encoder.GpuInputDisabled = H264Decoder.GpuDisabled = !gpu;
        int port = gpu ? 47961 : 47962;
        using var host = new HostServer("do-hieu-nang", true, port);
        host.Start();
        WaitFor(() => host.Address != null);
        using var window = new Form { Text = "NDV Remote - đo hiệu năng", ClientSize = new Size(640, 360), StartPosition = FormStartPosition.Manual, Location = new Point(200, 200), TopMost = true };
        window.Show();
        Application.DoEvents();
        using var renderer = new VideoRenderer(window.Handle, window.ClientSize.Width, window.ClientSize.Height);
        using var viewer = new ViewerClient("127.0.0.1", "do-hieu-nang", quality, true, port) { GpuProvider = () => renderer.Gpu };
        int frames = 0;
        viewer.FrameDecoded += (in DecodedFrame f) => { frames++; renderer.Show(f); }; // cửa sổ tự hiện chính nó nên hình luôn chuyển động
        viewer.Start();
        WaitFor(() => frames > 60);
        var me = Process.GetCurrentProcess();
        var cpu = me.TotalProcessorTime;
        int before = frames;
        var run = Stopwatch.StartNew();
        while (run.ElapsedMilliseconds < 10_000) { Application.DoEvents(); Thread.Sleep(5); }
        me.Refresh();
        double percent = (me.TotalProcessorTime - cpu).TotalSeconds / run.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
        double fps = (frames - before) / run.Elapsed.TotalSeconds;
        Check(host.Session?.EncodesOnGpu == gpu && viewer.DecodesOnGpu == gpu && fps > 20,
            $"{(gpu ? "card đồ họa" : "qua RAM   ")} | {QualityPreset.Get(quality).Name}: CPU {percent:0.0}%, RAM riêng {me.PrivateMemorySize64 >> 20} MB, tổng {me.WorkingSet64 >> 20} MB, {fps:0} hình/giây");
    }

    /// <summary>In lượng RAM tăng thêm sau từng bước để biết phần nào tốn.</summary>
    private static void Ram()
    {
        void Print(string step)
        {
            using var me = Process.GetCurrentProcess();
            Console.WriteLine($"  {step,-34} riêng {me.PrivateMemorySize64 >> 20,4} MB, tổng {me.WorkingSet64 >> 20,4} MB, .NET {GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} MB");
        }
        Print("bắt đầu");
        using var form = new Form();
        _ = form.Handle;
        Print("có WinForms");
        using var cap = new ScreenCapturer();
        Print("mở chụp màn hình (Direct3D)");
        cap.SetOutputSize(1080);
        WaitCapture(cap);
        using var enc = new H264Encoder(cap.Width, cap.Height, 60, 12_000_000, gpu: cap.Gpu);
        Print("mở bộ nén");
        using var gpu = new GpuDevice(null);
        Print("thêm thiết bị Direct3D để vẽ");
        using var dec = new H264Decoder(cap.Width, cap.Height, (in DecodedFrame _) => { }, gpu);
        for (int i = 0; i < 30; i++) foreach (var p in enc.Encode(cap.RenderNv12(i % ScreenCapturer.GpuSlots))) dec.Decode(p);
        Print("nén + giải nén 30 khung");
        GC.Collect();
        Print("sau khi dọn rác .NET");
        enc.Dispose(); dec.Dispose(); gpu.Dispose(); cap.Dispose();
        Print("đóng hết");
    }

    /// <summary>Đóng phiên đúng lúc đang giải nén, lặp nhiều lần, để bắt lỗi tranh chấp khi hủy thiết bị đồ họa.</summary>
    private static void Close(string[] args)
    {
        int port = args.Length > 1 ? int.Parse(args[1]) : 47971;
        using var host = new HostServer("dong-mo-lien-tuc", true, port);
        var encoders = new Dictionary<string, int>();
        host.Log += m => { if (m.Contains("bộ nén")) lock (encoders) encoders[m[(m.IndexOf("bộ nén") + 7)..]] = encoders.GetValueOrDefault(m[(m.IndexOf("bộ nén") + 7)..]) + 1; };
        host.Start();
        WaitFor(() => host.Address != null);
        using var form = new Form { Text = "NDV Remote - thử đóng mở", ClientSize = new Size(480, 270), StartPosition = FormStartPosition.Manual, Location = new Point(200, 200), TopMost = true };
        form.Show();
        // Ép dọn bộ nhớ và dời đối tượng liên tục: bắt lỗi đưa địa chỉ chưa ghim cho driver.
        using var stopGc = new ManualResetEventSlim();
        var gc = new Thread(() =>
        {
            var keep = new Queue<byte[]>();
            while (!stopGc.IsSet)
            {
                for (int i = 0; i < 200; i++) { keep.Enqueue(new byte[Random.Shared.Next(16, 2000)]); if (keep.Count > 3000) keep.Dequeue(); }
                GC.Collect(Random.Shared.Next(3), GCCollectionMode.Forced, true, true);
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        if (args.Contains("gc")) gc.Start();
        int ok = 0;
        var worst = 0L;
        var firstFrames = new List<long>();
        for (int i = 0; i < 25; i++)
        {
            int frames = 0;
            var renderer = new VideoRenderer(form.Handle, form.ClientSize.Width, form.ClientSize.Height);
            var viewer = new ViewerClient("127.0.0.1", "dong-mo-lien-tuc", 2, true, port) { GpuProvider = () => renderer.Gpu };
            var w = Stopwatch.StartNew();
            long first = -1;
            viewer.FrameDecoded += (in DecodedFrame f) => { if (first < 0) first = w.ElapsedMilliseconds; renderer.Show(f); frames++; };
            viewer.Start();
            while (frames < 5 + i % 7 && w.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(1); }
            if (frames > 0) ok++;
            firstFrames.Add(first);
            w.Restart();
            viewer.Dispose();
            renderer.Dispose();
            worst = Math.Max(worst, w.ElapsedMilliseconds);
        }
        firstFrames.Sort();
        Console.WriteLine($"  có hình sau: giữa {firstFrames[12]} ms, lâu nhất {firstFrames[^1]} ms; bộ nén: {string.Join(", ", encoders.Select(e => $"{e.Key} x{e.Value}"))}");
        Check(ok == 25 && worst < 1000, $"đóng/mở {ok}/25 lần khi hình đang chạy, đóng lâu nhất {worst} ms");
    }

    // ---- ui ----

    private static void Ui(string[] args)
    {
        var output = args.Length > 1 ? args[1] : Path.GetTempPath();
        var dir = Path.Combine(Path.GetTempPath(), "ndv-ui-" + Guid.NewGuid().ToString("N"));
        var settings = Settings.Load(dir);
        var main = new MainForm(settings, new AppOptions(dir, true, 47941));
        void Pump(int ms, Func<bool>? until = null)
        {
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < ms && until?.Invoke() != true) { Application.DoEvents(); Thread.Sleep(5); }
        }
        void Shot(Control f, string name)
        {
            using var b = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
            b.Save(Path.Combine(output, name));
        }
        IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));
        main.Show();
        Pump(1500);
        Shot(main, "main.png");

        All(main).OfType<ComboBox>().First(c => c.DropDownStyle == ComboBoxStyle.DropDown).Text = "127.0.0.1";
        var passwordBox = All(main).OfType<TextBox>().First(t => t.UseSystemPasswordChar);
        Check(!passwordBox.Visible, "không hỏi mật khẩu");
        // Máy kia chạy bản cũ còn đặt mật khẩu: hỏi một lần, sau đó tự nhớ
        var device = All(main).OfType<ComboBox>().First(c => c.DropDownStyle == ComboBoxStyle.DropDown);
        var connect = All(main).OfType<Button>().First(b => b.Text == "Kết nối");
        var hostField = typeof(MainForm).GetField("_host", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var openHost = (HostServer)hostField.GetValue(main)!;
        typeof(MainForm).GetMethod("StopSharing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
        Pump(3000, () => openHost.Session == null);
        Pump(500);
        using (var old = new HostServer("mat-khau-cu", true, 47941))
        {
            old.Start();
            Pump(8000, () => old.Address != null);
            connect.PerformClick();
            Pump(8000, () => passwordBox.Visible);
            Check(passwordBox.Visible, "máy kia chạy bản cũ thì mới hiện ô mật khẩu");
            Shot(main, "main-old-host.png");
            passwordBox.Text = "mat-khau-cu";
            for (int round = 0; round < 2; round++)
            {
                connect.PerformClick();
                ViewerForm? v = null;
                Pump(8000, () => (v = Application.OpenForms.OfType<ViewerForm>().FirstOrDefault(x => x.Visible)) != null);
                Check(v != null, round == 0 ? "nhập mật khẩu bản cũ thì vào được" : "lần sau tự dùng mật khẩu đã nhớ");
                v?.Close();
                Pump(1000);
                device.Text = ""; // đổi máy thì ô mật khẩu ẩn đi
                device.Text = "127.0.0.1";
            }
            Check(!passwordBox.Visible, "chọn lại máy thì ẩn ô mật khẩu");
        }
        Pump(500);
        typeof(MainForm).GetMethod("StartSharing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
        Pump(8000, () => ((HostServer?)hostField.GetValue(main))?.Address != null);
        All(main).OfType<Button>().First(b => b.Text == "Kết nối").PerformClick();
        ViewerForm? viewer = null;
        Pump(8000, () => (viewer = Application.OpenForms.OfType<ViewerForm>().FirstOrDefault(v => v.Visible)) != null);
        Check(viewer != null, "bấm Kết nối thì mở cửa sổ điều khiển");
        if (viewer == null) { Shot(main, "main-error.png"); return; }
        viewer.TopMost = true;
        Pump(2500);
        Shot(main, "main-connected.png");
        Grab(viewer, Path.Combine(output, "viewer.png"));
        typeof(ViewerForm).GetMethod("ToggleFullScreen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(viewer, null);
        Pump(1000);
        Check(viewer.Bounds == Screen.PrimaryScreen!.Bounds, $"toàn màn hình phủ kín: {viewer.Bounds}");
        typeof(ViewerForm).GetMethod("ToggleFullScreen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(viewer, null);
        Pump(700);
        viewer.Size = new Size(900, 700);
        Pump(700);
        Grab(viewer, Path.Combine(output, "viewer-small.png"));
        viewer.Close();
        Pump(1000);
        Check(settings.Devices is [{ Password: null }], "nhớ máy đã kết nối, bỏ mật khẩu cũ khi máy đó đã lên bản mới");
        main.Close();
        Check(!main.Visible && !main.IsDisposed, "bấm X thì thu xuống khay vì đang bật cho điều khiển");
        typeof(MainForm).GetMethod("ExitApp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
        Check(main.IsDisposed, "thoát hẳn từ khay");
        Directory.Delete(dir, true);
    }

    private static void Grab(Form f, string path)
    {
        using var b = new Bitmap(f.Width, f.Height);
        using (var g = Graphics.FromImage(b)) g.CopyFromScreen(f.Location, Point.Empty, f.Size);
        b.Save(path);
    }
}
