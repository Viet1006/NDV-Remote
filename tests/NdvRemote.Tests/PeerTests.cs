using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using NdvRemote.App;
using NdvRemote.Net;
using NdvRemote.Service;
using NdvRemote.Video;

/// <summary>Trò chuyện và chuyển file.</summary>
internal static unsafe partial class Tests
{
    private sealed class Side(Action<Msg, byte[]> send, string folder, bool autoAccept) : IDisposable
    {
        public readonly PeerChannel Channel = new(send, folder, autoAccept);
        public readonly string Folder = folder;
        public readonly ConcurrentQueue<string> Chats = new();
        public readonly ConcurrentDictionary<Transfer, byte> Transfers = new();
        public Side Watch()
        {
            Channel.ChatReceived += Chats.Enqueue;
            Channel.TransferChanged += t => Transfers.TryAdd(t, 0);
            return this;
        }
        public Transfer? Get(string name, bool incoming) => Transfers.Keys.LastOrDefault(t => t.Name == name && t.Incoming == incoming);
        public void Dispose() => Channel.Dispose();
    }

    private static string TempFolder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ndv-peer-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string MakeFile(string folder, string name, int size)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 3, 5, 6, 7, 8, DateTimeKind.Utc));
        return path;
    }

    private static bool SameFile(string a, string b) => File.Exists(a) && File.Exists(b)
        && SHA256.HashData(File.ReadAllBytes(a)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(b)));

    private static void Peer(string[] args)
    {
        Check(FileNames.Safe("..\\..\\a.exe") == ".._.._a.exe" && FileNames.Safe("..") == "_" && FileNames.Safe("CON.txt") == "_CON.txt" && FileNames.Safe("a:b") == "a_b"
              && FileNames.Safe("báo cáo.docx") == "báo cáo.docx" && FileNames.Safe("x. ") == "x", "làm sạch tên file");
        Check(FileNames.SafeRelative("../../a/./b.txt") == Path.Combine("_", "_", "a", "_", "b.txt") && FileNames.SafeRelative("C:/x") == Path.Combine("C_", "x"), "đường dẫn từ máy kia không ra khỏi thư mục nhận");

        int port = args.Length > 1 ? int.Parse(args[1]) : 47991;
        string root = TempFolder(), source = Path.Combine(root, "nguon");
        try
        {
            foreach (bool relayed in new[] { false, true })
            {
                string mode = relayed ? "chế độ hệ thống" : "thường";
                string pipe = $"NdvRemote.TestPeer.{Environment.ProcessId}";
                using var host = new HostServer(HostCredential.FromPassword("chuyen-file"), true, port);
                using var relay = relayed ? new PeerRelayServer(host, pipe) : null;
                PeerRelayClient? app = null;
                using var hostSide = new Side((t, d) => { if (app != null) app.Send(t, d); else host.SendPeer(t, d); }, Path.Combine(root, "host" + relayed), true).Watch();
                void StartApp()
                {
                    app = new PeerRelayClient(pipe);
                    app.ViewerConnected += _ => hostSide.Channel.Connect();
                    app.ViewerDisconnected += hostSide.Channel.Disconnect;
                    app.Received += hostSide.Channel.Handle;
                    app.Start();
                }
                if (!relayed)
                {
                    host.PeerConnected += _ => hostSide.Channel.Connect();
                    host.PeerDisconnected += hostSide.Channel.Disconnect;
                    host.PeerReceived += hostSide.Channel.Handle;
                }
                relay?.Start();
                host.Start();
                WaitFor(() => host.Address != null);

                using var viewer = new ViewerClient("127.0.0.1", "chuyen-file", 0, true, port);
                using var viewerSide = new Side(viewer.SendPeer, Path.Combine(root, "viewer" + relayed), false).Watch();
                viewer.PeerReceived += viewerSide.Channel.Handle;
                viewer.StateChanged += (s, _) => { if (s == ViewerState.Connected) viewerSide.Channel.Connect(); else viewerSide.Channel.Disconnect(); };
                viewer.Start();
                if (relayed)
                {
                    Check(WaitFor(() => viewerSide.Channel.PeerReady == false) && !viewerSide.Channel.SendChat("x"), "chưa ai mở app ở máy kia thì báo rõ, không gửi mất");
                    StartApp();
                }
                Check(WaitFor(() => viewerSide.Channel.PeerReady == true && hostSide.Channel.PeerReady == true), $"[{mode}] hai bên sẵn sàng");

                bool sent = viewerSide.Channel.SendChat("Chào bạn 👋\nđược chưa?") & hostSide.Channel.SendChat("ok & xong");
                Check(sent && WaitFor(() => hostSide.Chats.Contains("Chào bạn 👋\nđược chưa?") && viewerSide.Chats.Contains("ok & xong")), $"[{mode}] nhắn tin hai chiều");

                // File
                var big = MakeFile(source, "phim & nhạc.bin", 60_000_000);
                var w = Stopwatch.StartNew();
                viewerSide.Channel.SendFiles([big]);
                bool done = WaitFor(() => viewerSide.Get("phim & nhạc.bin", false)?.State == TransferState.Done, 30_000);
                double seconds = w.Elapsed.TotalSeconds;
                var saved = Path.Combine(hostSide.Folder, "phim & nhạc.bin");
                Check(done && SameFile(big, saved) && File.GetLastWriteTimeUtc(saved) == File.GetLastWriteTimeUtc(big), $"[{mode}] gửi file 60 MB nguyên vẹn, {60 / seconds:0} MB/s");
                viewerSide.Channel.SendFiles([big]);
                Check(WaitFor(() => SameFile(big, Path.Combine(hostSide.Folder, "phim & nhạc (1).bin")), 30_000), $"[{mode}] trùng tên thì không ghi đè");

                // Thư mục
                var folder = Path.Combine(source, "Dự án");
                for (int i = 0; i < 300; i++) MakeFile(folder, $"nhỏ/{i % 7}/f{i}.dat", i * 37);
                MakeFile(folder, "rỗng.txt", 0);
                Directory.CreateDirectory(Path.Combine(folder, "thư mục trống"));
                viewerSide.Channel.SendFiles([folder]);
                Check(WaitFor(() => viewerSide.Get("Dự án", false)?.State == TransferState.Done, 20_000)
                      && Directory.Exists(Path.Combine(hostSide.Folder, "Dự án", "thư mục trống"))
                      && Directory.GetFiles(folder, "*", SearchOption.AllDirectories).All(f => SameFile(f, Path.Combine(hostSide.Folder, "Dự án", Path.GetRelativePath(folder, f))))
                      && Directory.GetFiles(Path.Combine(hostSide.Folder, "Dự án"), "*", SearchOption.AllDirectories).Length == 301, $"[{mode}] gửi thư mục 301 file, đủ cả thư mục trống");

                // Máy kia tự gửi thì phải hỏi
                var small = MakeFile(source, "nho.bin", 500_000);
                hostSide.Channel.SendFiles([small]);
                WaitFor(() => viewerSide.Get("nho.bin", true) != null);
                Thread.Sleep(200);
                var offered = viewerSide.Get("nho.bin", true);
                Check(offered?.State == TransferState.Offered && !File.Exists(Path.Combine(viewerSide.Folder, "nho.bin")), $"[{mode}] máy kia tự gửi file thì chờ đồng ý");
                viewerSide.Channel.Accept(offered!);
                Check(WaitFor(() => offered!.State == TransferState.Done) && SameFile(small, offered!.SavedPath!), $"[{mode}] bấm nhận thì nhận được");

                // Lấy file từ máy kia
                void Answer(int request, bool isFolder) => hostSide.Channel.SendFiles([small], request);
                hostSide.Channel.PickRequested += Answer;
                viewerSide.Channel.RequestFiles(false);
                Check(WaitFor(() => SameFile(small, Path.Combine(viewerSide.Folder, "nho (1).bin"))), $"[{mode}] tự lấy file thì không hỏi lại");
                hostSide.Channel.PickRequested -= Answer;

                // Hủy
                var huge = Path.Combine(source, "to.bin");
                using (var f = File.Create(huge)) f.SetLength(3_000_000_000);
                foreach (bool bySender in new[] { true, false })
                {
                    foreach (var old in viewerSide.Transfers.Keys.Concat(hostSide.Transfers.Keys).Where(t => t.Name == "to.bin").ToArray()) { viewerSide.Transfers.TryRemove(old, out _); hostSide.Transfers.TryRemove(old, out _); }
                    viewerSide.Channel.SendFiles([huge]);
                    WaitFor(() => hostSide.Get("to.bin", true)?.Done > 1_000_000);
                    if (bySender) viewerSide.Channel.Cancel(viewerSide.Get("to.bin", false)!); else hostSide.Channel.Cancel(hostSide.Get("to.bin", true)!);
                    Check(WaitFor(() => hostSide.Get("to.bin", true)?.State == TransferState.Cancelled && viewerSide.Get("to.bin", false)?.State == TransferState.Cancelled
                                        && Directory.GetFiles(hostSide.Folder, "*.ndvpart*").Length == 0), $"[{mode}] {(bySender ? "bên gửi" : "bên nhận")} hủy thì dừng và xóa phần dở");
                }
                viewerSide.Channel.SendFiles([small]);
                Check(WaitFor(() => SameFile(small, Path.Combine(hostSide.Folder, "nho.bin"))), $"[{mode}] hủy xong vẫn gửi tiếp được file khác");

                if (relayed)
                {
                    viewerSide.Transfers.Clear();
                    viewerSide.Channel.SendFiles([huge]);
                    WaitFor(() => viewerSide.Get("to.bin", false)?.Done > 1_000_000);
                    var closing = Stopwatch.StartNew();
                    app!.Dispose();
                    Check(WaitFor(() => viewerSide.Channel.PeerReady == false && viewerSide.Get("to.bin", false)?.State == TransferState.Failed, 3000), "tắt app ở máy kia giữa chừng thì báo ngay");
                    StartApp();
                    Check(WaitFor(() => viewerSide.Channel.PeerReady == true) && viewerSide.Channel.SendChat("lại nè") && WaitFor(() => hostSide.Chats.Contains("lại nè")), "mở lại app thì chat được tiếp");
                }
                else
                {
                    // Dữ liệu cố tình sai
                    int id = 77;
                    byte[] Offer(string name, long total, bool isFolder) => new PacketWriter(64).I32(id).I32(0).U8(isFolder ? (byte)1 : (byte)0).I64(total).Text(name).ToArray();
                    viewer.SendPeer(Msg.FileOffer, Offer("..\\..\\thoat", 3, true));
                    WaitFor(() => hostSide.Transfers.Keys.Any(t => t.Id == id && t.State == TransferState.Active));
                    viewer.SendPeer(Msg.FileEntry, new PacketWriter(64).I32(id).I64(3).I64(0).Text("../../../thoat.txt").ToArray());
                    viewer.SendPeer(Msg.FileData, new PacketWriter(8).I32(id).Bytes([1, 2, 3]).ToArray());
                    viewer.SendPeer(Msg.FileDone, new PacketWriter(4).I32(id).ToArray());
                    var bad = hostSide.Transfers.Keys.FirstOrDefault(t => t.Id == id);
                    Check(WaitFor(() => bad?.State == TransferState.Done) && Path.GetFullPath(bad!.SavedPath!).StartsWith(hostSide.Folder + "\\")
                          && Directory.GetFiles(root, "thoat.txt", SearchOption.AllDirectories) is [var only] && only.StartsWith(bad.SavedPath! + "\\"), "tên có ../ vẫn nằm gọn trong thư mục nhận");
                    id = 78;
                    viewer.SendPeer(Msg.FileOffer, Offer("qua-co.bin", 2, false));
                    viewer.SendPeer(Msg.FileEntry, new PacketWriter(64).I32(id).I64(2).I64(0).Text("").ToArray());
                    viewer.SendPeer(Msg.FileData, new PacketWriter(8).I32(id).Bytes([1, 2, 3]).ToArray());
                    Check(WaitFor(() => hostSide.Transfers.Keys.Any(t => t.Id == id && t.State == TransferState.Failed)) && viewerSide.Channel.SendChat("còn sống") && WaitFor(() => hostSide.Chats.Contains("còn sống")), "dữ liệu dài hơn đã báo thì từ chối, kết nối vẫn sống");
                    id = 79;
                    viewer.SendPeer(Msg.FileOffer, Offer("khong-lo.bin", long.MaxValue / 2, false));
                    Check(WaitFor(() => hostSide.Transfers.Keys.Any(t => t.Id == id && t.State == TransferState.Failed && t.Error!.Contains("chỗ trống"))), "hết chỗ trống thì báo trước khi nhận");
                    viewerSide.Channel.SendFiles([Path.Combine(source, "khong-co.txt")]);
                    Check(WaitFor(() => viewerSide.Get("khong-co.txt", false)?.State == TransferState.Failed), "file không đọc được thì báo lỗi");
                }

                viewerSide.Transfers.Clear();
                hostSide.Transfers.Clear();
                viewerSide.Channel.SendFiles([huge]);
                WaitFor(() => hostSide.Get("to.bin", true)?.Done > 1_000_000);
                viewer.Reconnect(); // đứt kết nối, viewer tự nối lại sau 2 giây
                Check(WaitFor(() => hostSide.Get("to.bin", true)?.State == TransferState.Failed && viewerSide.Get("to.bin", false)?.State == TransferState.Failed
                                    && Directory.GetFiles(hostSide.Folder, "*.ndvpart*").Length == 0), $"[{mode}] rớt kết nối thì báo lỗi hai bên, xóa phần dở");
                Check(WaitFor(() => viewerSide.Channel.PeerReady == true && hostSide.Channel.PeerReady == true) && viewerSide.Channel.SendChat("nối lại rồi") && WaitFor(() => hostSide.Chats.Contains("nối lại rồi")), $"[{mode}] tự nối lại thì chat được tiếp");
                viewer.Dispose();
                app?.Dispose();
                File.Delete(huge);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Đường truyền giả lập: giới hạn tốc độ và thêm độ trễ, để xem chuyển file có làm hình giật không.</summary>
    private sealed class SlowLink : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly List<Socket> _sockets = [];
        /// <summary>Đường truyền giả lập gửi muộn hơn dự kiến bao nhiêu; lớn thì máy đang quá bận và kết quả không đáng tin.</summary>
        public static double WorstLate;

        public SlowLink(int from, int to, double mbps, int delayMs)
        {
            _listener = new TcpListener(IPAddress.Loopback, from);
            _listener.Start();
            new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var a = _listener.AcceptSocket();
                        var b = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        b.Connect(IPAddress.Loopback, to);
                        lock (_sockets) _sockets.AddRange([a, b]);
                        a.NoDelay = b.NoDelay = true;
                        a.ReceiveBufferSize = b.ReceiveBufferSize = 64 * 1024;
                        Pump(a, b, mbps, delayMs);
                        Pump(b, a, mbps, delayMs);
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
        }

        private static void Pump(Socket from, Socket to, double mbps, int delayMs)
        {
            var queue = new BlockingCollection<(byte[] Data, double Due)>();
            var clock = Stopwatch.StartNew();
            new Thread(() =>
            {
                double free = 0;
                var buffer = new byte[4096];
                try
                {
                    int n;
                    while ((n = from.Receive(buffer)) > 0)
                    {
                        double now = clock.Elapsed.TotalMilliseconds;
                        free = Math.Max(free, now) + n * 8 / (mbps * 1000);
                        queue.Add((buffer[..n], free + delayMs));
                        if (free - now > 100) Thread.Sleep((int)(free - now - 100)); // bộ đệm của router: tối đa khoảng 100 ms
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                queue.CompleteAdding();
            }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                try
                {
                    foreach (var (data, due) in queue.GetConsumingEnumerable())
                    {
                        double wait = due - clock.Elapsed.TotalMilliseconds;
                        if (wait > 1) Thread.Sleep((int)wait);
                        WorstLate = Math.Max(WorstLate, clock.Elapsed.TotalMilliseconds - due);
                        to.Send(data);
                    }
                    to.Shutdown(SocketShutdown.Both);
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_sockets) foreach (var s in _sockets) s.Dispose();
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static void PeerNet()
    {
        const int port = 47993;
        const double mbps = 25;
        var root = TempFolder();
        try
        {
            using var host = new HostServer("duong-truyen-cham", true, port);
            using var hostSide = new Side(host.SendPeer, Path.Combine(root, "host"), true).Watch();
            host.PeerConnected += _ => hostSide.Channel.Connect();
            host.PeerReceived += hostSide.Channel.Handle;
            host.Start();
            WaitFor(() => host.Address != null);
            using var link = new SlowLink(port + 1, port, mbps, 20);
            using var viewer = new ViewerClient("127.0.0.1", "duong-truyen-cham", 4, true, port + 1);
            using var viewerSide = new Side(viewer.SendPeer, Path.Combine(root, "viewer"), true).Watch();
            viewer.PeerReceived += viewerSide.Channel.Handle;
            viewer.StateChanged += (s, _) => { if (s == ViewerState.Connected) viewerSide.Channel.Connect(); };
            var stats = new ConcurrentQueue<ViewerStats>();
            viewer.StatsUpdated += stats.Enqueue;
            viewer.Start();

            using var form = new Form { Text = "NDV Remote - thử đường truyền", ClientSize = new Size(500, 300), StartPosition = FormStartPosition.Manual, Location = new Point(200, 200), TopMost = true };
            int tick = 0;
            form.Paint += (_, e) => { for (int i = 0; i < 20; i++) using (var b = new SolidBrush(Color.FromArgb((i * 40 + tick * 5) % 256, (i * 90 + tick * 3) % 256, (tick * 7) % 256))) e.Graphics.FillRectangle(b, (i * 25 + tick * 4) % 500, 0, 25, 300); };
            form.Show();
            (double Ping, double WorstPing, double Fps, double Mbps, double Late, double Cpu) Measure(int seconds)
            {
                Run(2);
                stats.Clear();
                SlowLink.WorstLate = 0;
                GetSystemTimes(out long i0, out long k0, out long u0);
                Run(seconds);
                GetSystemTimes(out long i1, out long k1, out long u1);
                var s = stats.ToArray();
                return (s.Average(x => x.PingMs), s.Max(x => x.PingMs), s.Average(x => x.Fps), s.Average(x => x.Mbps), SlowLink.WorstLate, 100.0 - 100.0 * (i1 - i0) / (k1 - k0 + u1 - u0));
            }
            void Run(int seconds)
            {
                var w = Stopwatch.StartNew();
                while (w.Elapsed.TotalSeconds < seconds) { tick++; form.Refresh(); Application.DoEvents(); Thread.Sleep(8); }
            }
            WaitFor(() => hostSide.Channel.PeerReady == true && viewerSide.Channel.PeerReady == true);
            var idle = Measure(6);
            Console.WriteLine($"  đường truyền {mbps} Mbps, trễ 40 ms. Không gửi file: phản hồi {idle.Ping:0} ms (tệ nhất {idle.WorstPing:0}), {idle.Fps:0} hình/giây | nhận {idle.Mbps:0.0} Mbps, giả lập trễ thêm {idle.Late:0} ms, CPU {idle.Cpu:0}%");
            var file = Path.Combine(root, "to.bin");
            using (var f = File.Create(file)) f.SetLength(500_000_000);
            foreach (var (name, from, to) in new[] { ("gửi sang máy kia", viewerSide, hostSide), ("lấy từ máy kia về", hostSide, viewerSide) })
            {
                from.Channel.SendFiles([file]);
                WaitFor(() => from.Get("to.bin", false)?.State == TransferState.Active);
                var t = from.Get("to.bin", false)!;
                var before = (t.Done, At: Stopwatch.GetTimestamp());
                var busy = Measure(8);
                double rate = (t.Done - before.Done) * 8 / Stopwatch.GetElapsedTime(before.At).TotalSeconds / 1e6;
                from.Channel.Cancel(t);
                Check(busy.Fps > idle.Fps * 0.85 && busy.Ping < idle.Ping + 50 && rate > mbps * 0.4,
                    $"đang {name} {rate:0.0} Mbps: phản hồi {busy.Ping:0} ms (tệ nhất {busy.WorstPing:0}), {busy.Fps:0} hình/giây | nhận {busy.Mbps:0.0} Mbps, giả lập trễ thêm {busy.Late:0} ms, CPU {busy.Cpu:0}%");
                Run(1);
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static void PeerUi(string[] args)
    {
        var output = args.Length > 1 ? args[1] : Path.GetTempPath();
        var root = TempFolder();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        T Field<T>(object o, string name) => (T)o.GetType().GetField(name, flags)!.GetValue(o)!;
        bool Pump(Func<bool> until, int ms = 8000)
        {
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < ms) { Application.DoEvents(); if (until()) return true; Thread.Sleep(5); }
            return until();
        }
        void Shot(Control f, string file)
        {
            Pump(() => false, 300);
            using var b = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
            b.Save(Path.Combine(output, file));
        }
        var hostSettings = Settings.Load(Path.Combine(root, "h"));
        hostSettings.ReceiveFolder = Path.Combine(root, "host-nhan");
        var viewerSettings = Settings.Load(Path.Combine(root, "v"));
        viewerSettings.ReceiveFolder = Path.Combine(root, "viewer-nhan");
        var main = new MainForm(hostSettings, new AppOptions(Path.Combine(root, "h"), true, 47995));
        main.Show();
        Pump(() => Field<HostServer>(main, "_host").Address != null);
        var client = new ViewerClient("127.0.0.1", Protocol.OpenPassword, 0, true, 47995);
        var viewer = new ViewerForm(client, viewerSettings);
        viewer.Show();
        client.Start();
        var hostChat = Field<ChatForm>(main, "_chat");
        try
        {
            Check(Pump(() => viewer.Channel.PeerReady == true), "hai cửa sổ nối được với nhau");
            Check(!viewer.Chat.Visible && !hostChat.Visible, "chưa có gì thì không tự bật cửa sổ chat");
            Field<Button>(viewer, "_chatButton").PerformClick();
            Check(viewer.Chat.Visible, "bấm nút thì mở cửa sổ chat");
            void Type(ChatForm f, string text) { Field<TextBox>(f, "_input").Text = text; Field<Button>(f, "_sendButton").PerformClick(); }
            Type(viewer.Chat, "Alo, máy bên đó còn chạy không?");
            Check(Pump(() => hostChat.Visible), "máy kia có tin nhắn thì tự hiện cửa sổ");
            Type(hostChat, "Còn nhé. Bạn gửi giúp mình file báo cáo & bảng lương tháng này luôn nha, mình đang cần gấp.");
            Pump(() => false, 300);
            var report = MakeFile(root, "Báo cáo tháng 12 & bảng lương bản cuối cùng thật sự.xlsx", 2_300_000);
            viewer.Channel.SendFiles([report]);
            Check(Pump(() => File.Exists(Path.Combine(hostSettings.ReceiveFolder, Path.GetFileName(report)))), "gửi file từ giao diện");
            var huge = Path.Combine(root, "Video gốc.mp4");
            using (var f = File.Create(huge)) f.SetLength(20_000_000_000 is var size && new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace > 3 * size ? size : 2_000_000_000);
            hostChat.Activate();
            var hostChannel = Field<PeerChannel>(main, "_peer");
            hostChannel.SendFiles([MakeFile(root, "ảnh.png", 800_000)]);
            Pump(() => false, 500);
            viewer.Channel.SendFiles([huge]);
            Pump(() => false, 2500);
            Shot(viewer.Chat, "chat-viewer.png");
            Shot(hostChat, "chat-host.png");
            Shot(viewer, "viewer-bar.png");
            var links = new[] { Field<Control>(main, "_serviceLink"), Field<Control>(main, "_adminLink"), Field<Control>(main, "_kickButton") };
            foreach (var c in links) c.Visible = true;
            Shot(main, "main-chat.png");
            Check(links.All(c => main.ClientRectangle.Contains(main.RectangleToClient(c.RectangleToScreen(c.ClientRectangle)))
                && c.Parent!.Parent!.ClientRectangle.Contains(c.Parent.Parent.RectangleToClient(c.RectangleToScreen(c.ClientRectangle)))), "cửa sổ chính đủ chỗ cho mọi nút");
            var row = viewer.Chat.Controls.OfType<FlowLayoutPanel>().First().Controls.Cast<Control>().Last();
            Check(row.Right <= row.Parent!.ClientSize.Width, "dòng chuyển file không tràn ngang");

            // Đóng cửa sổ chat chỉ là ẩn đi
            viewer.Chat.Close();
            Check(!viewer.Chat.Visible && !viewer.Chat.IsDisposed && viewer.Channel.HasActiveTransfers, "đóng cửa sổ chat không làm hủy file đang gửi");
            var closing = Stopwatch.StartNew();
            viewer.CloseWithoutAsking();
            Check(closing.ElapsedMilliseconds < 1500 && Pump(() => !hostChannel.Connected && Directory.GetFiles(hostSettings.ReceiveFolder, "*.ndvpart*").Length == 0), $"ngắt kết nối giữa lúc gửi file: đóng trong {closing.ElapsedMilliseconds} ms, dọn phần dở");
        }
        finally
        {
            if (!viewer.IsDisposed) viewer.CloseWithoutAsking();
            typeof(MainForm).GetMethod("ExitApp", flags)!.Invoke(main, null);
            Directory.Delete(root, true);
        }
    }
}
