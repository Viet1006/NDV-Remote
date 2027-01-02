using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Windows.Forms;
using NdvRemote.App;
using NdvRemote.Input;
using NdvRemote.Net;
using NdvRemote.Service;

internal static unsafe partial class Tests
{
    /// <summary>Hình nhiễu để PNG không nén nhỏ lại được.</summary>
    private static byte[] NoisePng(int width, int height)
    {
        using var b = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        var bits = b.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, b.PixelFormat);
        RandomNumberGenerator.Fill(new Span<byte>((void*)bits.Scan0, bits.Stride * height));
        b.UnlockBits(bits);
        using var s = new MemoryStream();
        b.Save(s, ImageFormat.Png);
        return s.ToArray();
    }

    private static void ImageTest()
    {
        var big = NoisePng(1200, 900);
        var small = NoisePng(40, 30);
        var huge = (byte[])small.Clone();
        huge[16] = 0x7F; // khai rộng hơn 2 tỉ điểm ảnh
        Check(ImageChannel.IsPng(big) && !ImageChannel.IsPng(huge) && !ImageChannel.IsPng(new byte[100]) && !ImageChannel.IsPng([]), "chỉ nhận PNG, từ chối hình khai kích thước khổng lồ");

        // Hai đầu nối thẳng với nhau, xem từng gói
        var wire = new Queue<(Msg Type, byte[] Data)>();
        var back = new Queue<(Msg Type, byte[] Data)>();
        var a = new ImageChannel((t, d) => wire.Enqueue((t, d)));
        var b = new ImageChannel((t, d) => back.Enqueue((t, d)));
        var got = new List<byte[]>();
        b.Received += got.Add;
        a.Send(big);
        int inFlight = wire.Count(p => p.Type == Msg.ImageData) * ImageChannel.Chunk;
        Check(inFlight == ImageChannel.Window, $"chỉ gửi trước {inFlight / 1024} KB rồi chờ máy kia");
        void Exchange(int max = int.MaxValue)
        {
            while (max-- > 0 && (wire.Count > 0 || back.Count > 0))
            {
                if (wire.TryDequeue(out var p)) b.Handle(p.Type, p.Data);
                if (back.TryDequeue(out p)) a.Handle(p.Type, p.Data);
            }
        }
        Exchange();
        Check(got.Count == 1 && got[0].AsSpan().SequenceEqual(big), "hình lớn tới nơi nguyên vẹn");
        a.Send(big);
        Exchange(10);
        a.Send(small);
        Exchange();
        Check(got.Count == 2 && got[1].AsSpan().SequenceEqual(small), "copy hình khác giữa chừng thì chỉ gửi hình mới");
        a.Send(big);
        Exchange(10);
        a.Cancel();
        Exchange();
        Check(got.Count == 2, "copy chữ giữa chừng thì bỏ hình đang gửi");
        b.Handle(Msg.ImageStart, new PacketWriter().I32(9).I32(100).ToArray());
        b.Handle(Msg.ImageData, new PacketWriter().I32(9).Bytes(new byte[200]).ToArray());
        b.Handle(Msg.ImageStart, new PacketWriter().I32(10).I32(int.MaxValue).ToArray());
        b.Handle(Msg.ImageData, new PacketWriter().I32(10).Bytes(new byte[200]).ToArray());
        b.Handle(Msg.ImageStart, new PacketWriter().I32(11).I32(100).ToArray());
        b.Handle(Msg.ImageData, new PacketWriter().I32(11).Bytes(new byte[100]).ToArray());
        Check(got.Count == 2, "bỏ qua dữ liệu dài quá, khai quá lớn hoặc không phải hình");

        // Qua kết nối thật, cả khi đi qua tiến trình hệ thống
        foreach (bool relayed in new[] { false, true })
        {
            string mode = relayed ? "chế độ hệ thống" : "thường", pipe = "NdvRemote.TestImage." + Environment.ProcessId;
            int port = relayed ? 47972 : 47971;
            using var host = new HostServer(Protocol.OpenPassword, true, port);
            using var relay = relayed ? new PeerRelayServer(host, pipe) : null;
            using var app = relayed ? new PeerRelayClient(pipe) : null;
            byte[]? atHost = null, atViewer = null;
            var hostSide = new ImageChannel((t, d) => { if (app != null) app.Send(t, d); else host.SendPeer(t, d); });
            hostSide.Received += p => atHost = p;
            bool ready = false;
            if (app != null) { app.Received += hostSide.Handle; app.ViewerConnected += _ => ready = true; app.Start(); }
            else { host.PeerReceived += hostSide.Handle; host.PeerConnected += _ => ready = true; }
            relay?.Start();
            host.Start();
            WaitFor(() => host.Address != null);
            using var viewer = new ViewerClient("127.0.0.1", Protocol.OpenPassword, 0, true, port);
            var viewerSide = new ImageChannel(viewer.SendPeer);
            viewerSide.Received += p => atViewer = p;
            viewer.PeerReceived += viewerSide.Handle;
            viewer.Start();
            WaitFor(() => ready);
            var w = Stopwatch.StartNew();
            viewerSide.Send(big);
            bool up = WaitFor(() => atHost != null);
            double seconds = w.Elapsed.TotalSeconds;
            hostSide.Send(big);
            bool down = WaitFor(() => atViewer != null);
            Check(up && down && atHost!.AsSpan().SequenceEqual(big) && atViewer!.AsSpan().SequenceEqual(big), $"[{mode}] gửi hình {big.Length / 1e6:0.0} MB hai chiều, {seconds * 1000:0} ms");
        }
    }

    /// <summary>Gọi trong ClipboardTest, nơi đã tách riêng clipboard.</summary>
    private static void ClipboardImageTest(Action pump)
    {
        using var sync = new ClipboardSync();
        var texts = new List<string>();
        var images = new List<byte[]>();
        sync.TextCopied += texts.Add;
        sync.ImageCopied += images.Add;
        void Wait(Func<bool> until) { for (int i = 0; i < 20 && !until(); i++) pump(); }

        using var shot = new Bitmap(300, 200);
        using (var g = Graphics.FromImage(shot)) { g.Clear(Color.Orange); g.FillRectangle(Brushes.Blue, 50, 50, 100, 60); }
        Clipboard.SetImage(shot);
        Wait(() => images.Count > 0);
        pump();
        using (var back = images.Count == 1 ? new Bitmap(new MemoryStream(images[0])) : null)
            Check(back != null && back.Size == shot.Size && back.GetPixel(60, 60).ToArgb() == Color.Blue.ToArgb() && back.GetPixel(5, 5).ToArgb() == Color.Orange.ToArgb(), "phát hiện hình vừa copy, đúng màu, báo một lần");

        // Hình nền trong suốt từ máy kia: app hiểu PNG giữ trong suốt, app cũ thấy nền trắng
        using var clear = new Bitmap(64, 48, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(clear)) g.FillRectangle(Brushes.Red, 20, 20, 10, 10);
        using var png = new MemoryStream();
        clear.Save(png, ImageFormat.Png);
        var set = sync.SetImage(png.ToArray());
        Wait(() => set.IsCompleted);
        pump(); pump();
        var data = Clipboard.GetDataObject();
        using (var pasted = Clipboard.GetImage() is { } p ? new Bitmap(p) : null)
            Check(pasted != null && pasted.Size == clear.Size && pasted.GetPixel(2, 2).ToArgb() == Color.White.ToArgb() && pasted.GetPixel(25, 25).ToArgb() == Color.Red.ToArgb()
                && data?.GetData("PNG") is MemoryStream kept && ImageChannel.IsPng(kept.ToArray()), "dán được hình từ máy kia, giữ bản trong suốt");
        Check(data?.GetDataPresent(DataFormats.Dib) == true, "app dùng định dạng hình cũ (DIB) cũng dán được");
        Check(images.Count == 1 && texts.Count == 0, "hình từ máy kia không bị gửi ngược lại");

        Clipboard.SetText("copy chữ sau hình");
        pump();
        Clipboard.SetImage(shot);
        Wait(() => images.Count > 1);
        Check(images.Count == 2, "copy lại hình cũ sau khi copy thứ khác thì vẫn gửi");
        Clipboard.SetText("copy chữ sau hình");
        pump();
        Check(texts.SequenceEqual(["copy chữ sau hình", "copy chữ sau hình"]), "copy lại chữ cũ sau khi copy hình thì vẫn gửi");
        var broken = sync.SetImage(NoisePng(20, 20)[..60]);
        Wait(() => broken.IsCompleted);
        pump();
        Check(broken.IsCompletedSuccessfully && ClipboardSync.Read() == "copy chữ sau hình", "hình hỏng thì bỏ qua, không mất thứ đang copy");
    }

    /// <summary>Cửa sổ app thật ở cả hai vai, máy kia là kết nối trần. Chỉ app dùng clipboard nên không lẫn hai đầu.</summary>
    private static void ClipboardAppTest(Action pump)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        bool Wait(Func<bool> until) { for (int i = 0; i < 25 && !until(); i++) pump(); return until(); }
        byte[] first = NoisePng(300, 200), second = NoisePng(320, 200);
        Size? Pasted() { using var i = Clipboard.ContainsImage() ? Clipboard.GetImage() : null; return i?.Size; }
        void Copy(byte[] png) { using var b = new Bitmap(new MemoryStream(png)); Clipboard.SetImage(b); }
        foreach (bool viewing in new[] { false, true })
        {
            string role = viewing ? "máy điều khiển" : "máy bị điều khiển", dir = TempFolder();
            int port = viewing ? 47974 : 47973;
            var settings = Settings.Load(dir);
            settings.Sharing = !viewing;
            Clipboard.SetText("có sẵn");
            using var host = viewing ? new HostServer(Protocol.OpenPassword, true, port) : null;
            var main = new MainForm(settings, new AppOptions(dir, true, port));
            ViewerClient? client = null;
            try
            {
                main.Show();
                byte[]? arrived = null;
                ImageChannel other;
                bool ready = false;
                if (host != null)
                {
                    other = new ImageChannel(host.SendPeer);
                    host.PeerReceived += other.Handle;
                    host.PeerConnected += _ => ready = true;
                    host.Start();
                    WaitFor(() => host.Address != null);
                    typeof(MainForm).GetMethod("Connect", flags, [typeof(string), typeof(string), typeof(string)])!.Invoke(main, ["127.0.0.1", Protocol.OpenPassword, null]);
                    Wait(() => ready);
                }
                else
                {
                    client = new ViewerClient("127.0.0.1", Protocol.OpenPassword, 0, true, port);
                    other = new ImageChannel(client.SendPeer);
                    client.PeerReceived += other.Handle;
                    client.StateChanged += (s, _) => ready |= s == ViewerState.Connected;
                    client.Start();
                    Wait(() => ready);
                }
                other.Received += p => arrived = p;
                pump();
                Copy(first);
                Check(Wait(() => arrived != null) && new Bitmap(new MemoryStream(arrived!)).Size == new Size(300, 200), $"[app thật, {role}] copy hình ở đây thì sang máy kia");
                arrived = null;
                other.Send(second);
                Check(Wait(() => Pasted() == new Size(320, 200)), $"[app thật, {role}] hình từ máy kia dán được ở đây");
                pump(); pump();
                Check(arrived == null, $"[app thật, {role}] không gửi vòng lại");
            }
            finally
            {
                client?.Dispose();
                foreach (var v in Application.OpenForms.OfType<ViewerForm>().ToArray()) v.CloseWithoutAsking();
                typeof(MainForm).GetMethod("ExitApp", flags)!.Invoke(main, null);
                Directory.Delete(dir, true);
            }
        }
    }
}
