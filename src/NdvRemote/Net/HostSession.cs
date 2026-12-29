using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NdvRemote.Input;
using NdvRemote.Service;
using NdvRemote.Video;

namespace NdvRemote.Net;

/// <summary>Một phiên đang bị điều khiển: gửi hình, con trỏ; nhận chuột, phím, clipboard.</summary>
internal sealed class HostSession : IDisposable
{
    private readonly Connection _connection;
    private readonly InputInjector _input = new();
    private readonly CursorTracker _cursor = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _ackLock = new();
    private readonly Dictionary<int, long> _sentAt = [];
    private readonly Thread _video;
    private volatile bool _stopped;
    private volatile int _quality;
    private int _lastSent, _lastAcked;
    private double _minRtt = 0.05;
    private long _minRttAt;

    public HostSession(Connection connection, string viewerName, byte quality)
    {
        (_connection, ViewerName, _quality) = (connection, viewerName, quality);
        _video = new Thread(VideoLoop) { IsBackground = true, Name = "NDV hình ảnh", Priority = ThreadPriority.AboveNormal };
    }

    public string ViewerName { get; }
    public string EncoderName { get; private set; } = "";
    public bool EncodesOnGpu { get; private set; }
    public event Action<string>? ClipboardReceived;
    public event Action<string>? Log;
    /// <summary>Tin nhắn hoặc gói chuyển file từ máy điều khiển.</summary>
    public event Action<Msg, byte[]>? PeerReceived;

    /// <summary>Chạy vòng nhận tới khi mất kết nối.</summary>
    public void Run()
    {
        _connection.StartWriter();
        _input.WakeDisplay();
        _video.Start();
        try { while (true) Handle(_connection.Read(out var data), data); }
        finally { Stop(); }
    }

    private void Handle(Msg type, ReadOnlySpan<byte> data)
    {
        var r = new PacketReader(data);
        switch (type)
        {
            case Msg.FrameAck: OnAck(r.I32()); break;
            case Msg.MouseMove: _input.Move(r.U16(), r.U16()); break;
            case Msg.MouseButton: _input.Button((MouseBtn)r.U8(), r.U8() != 0, r.U16(), r.U16()); break;
            case Msg.MouseWheel: _input.Wheel(r.I16(), r.U8() != 0); break;
            case Msg.Key: _input.Key(r.U16(), r.U16(), (KeyFlags)r.U8()); break;
            case Msg.ReleaseAll: _input.ReleaseAll(); break;
            case Msg.Quality: _quality = r.U8(); _wake.Set(); break;
            case Msg.Ping: _connection.Send(Msg.Pong, data.ToArray()); break;
            case Msg.Clipboard:
                var text = r.Text();
                if (text.Length <= Protocol.MaxClipboardChars) ClipboardReceived?.Invoke(text);
                break;
            default:
                if (Protocol.IsPeer(type)) PeerReceived?.Invoke(type, data.ToArray());
                break;
        }
    }

    public void SendPeer(Msg type, byte[] data) => _connection.Send(type, data);

    public void SendClipboard(string text) => _connection.Send(Msg.Clipboard, new PacketWriter(text.Length + 4).Text(text).ToArray());

    private void OnAck(int seq)
    {
        lock (_ackLock)
        {
            if (seq > _lastAcked && seq <= _lastSent) _lastAcked = seq;
            if (_sentAt.Remove(seq, out long at))
            {
                double rtt = Stopwatch.GetElapsedTime(at).TotalSeconds;
                // Lấy độ trễ nhỏ nhất gần đây làm chuẩn, để hàng đợi dài không bị hiểu nhầm là mạng xa.
                if (rtt < _minRtt || Stopwatch.GetElapsedTime(_minRttAt).TotalSeconds > 10) (_minRtt, _minRttAt) = (rtt, Stopwatch.GetTimestamp());
            }
        }
        _wake.Set();
    }

    private bool CanSend(int fps)
    {
        // Dư ra khoảng 50 ms để độ trễ dao động nhẹ (Wi-Fi, đang chuyển file) không làm hụt số hình/giây.
        lock (_ackLock) return _lastSent - _lastAcked < Math.Clamp((int)Math.Ceiling(_minRtt * fps) + Math.Max(2, fps / 20), 3, fps);
    }

    private void VideoLoop()
    {
        Native.timeBeginPeriod(1);
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_DISPLAY_REQUIRED | Native.ES_SYSTEM_REQUIRED);
        try
        {
            var status = HostStatus.Normal;
            while (!_stopped)
            {
                try
                {
                    // UAC và màn hình khóa nằm ở desktop khác: chuyển sang đó rồi mới mở chụp.
                    if (InputDesktop.Sync()) Log?.Invoke($"Chuyển sang desktop {InputDesktop.CurrentName}.");
                    using var capturer = new ScreenCapturer();
                    if (status != HostStatus.Normal) SendStatus(status = HostStatus.Normal);
                    CaptureLoop(capturer);
                }
                catch (Exception e) when (e is COMException or InvalidOperationException)
                {
                    // Không chụp được: đang chuyển desktop, hoặc app chạy quyền thường mà gặp UAC/màn hình khóa. Thử lại tới khi được.
                    if (status != HostStatus.ScreenUnavailable)
                    {
                        Log?.Invoke($"Chưa chụp được màn hình ({InputDesktop.CurrentName ?? "?"}): {e.Message}");
                        SendStatus(status = HostStatus.ScreenUnavailable);
                    }
                    Thread.Sleep(200);
                }
            }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            Native.timeEndPeriod(1);
        }
    }

    private void SendStatus(HostStatus status) => _connection.Send(Msg.Status, [(byte)status]);

    private void CaptureLoop(ScreenCapturer capturer)
    {
        while (!_stopped)
        {
            int quality = _quality;
            var preset = QualityPreset.Get(quality);
            capturer.SetOutputSize(preset.MaxHeight);
            using var encoder = new H264Encoder(capturer.Width, capturer.Height, preset.Fps, preset.Bitrate, gpu: capturer.Gpu);
            EncoderName = encoder.Name;
            EncodesOnGpu = encoder.UsesGpuInput;
            Log?.Invoke($"Gửi hình {capturer.Width}x{capturer.Height}, {preset.Fps} hình/giây, bộ nén {encoder.Name}{(encoder.UsesGpuInput ? "" : " (qua RAM)")}.");
            _connection.Send(Msg.VideoConfig, new PacketWriter(64).I32(capturer.Width).I32(capturer.Height)
                .I32(capturer.ScreenWidth).I32(capturer.ScreenHeight).Text(encoder.Name).ToArray());
            try
            {
                if (!StreamFrames(capturer, encoder, preset, quality)) return;
            }
            catch (EncoderException) when (encoder.IsHardware)
            {
                if (capturer.Gpu.IsLost) return; // card vừa khởi động lại, mở lại từ đầu là được
                if (encoder.UsesGpuInput) H264Encoder.GpuInputDisabled = true;
                else H264Encoder.HardwareDisabled = true;
            }
        }
    }

    /// <summary>Gửi hình với một cấu hình cố định. Trả về false khi phải mở lại việc chụp màn hình.</summary>
    private bool StreamFrames(ScreenCapturer capturer, H264Encoder encoder, QualityPreset preset, int quality)
    {
        // Nén chạy ở luồng riêng để chụp khung kế tiếp trong lúc đang nén khung này.
        // Tối đa một khung đang nén và một khung chờ, nên xoay vòng 3 vùng nhớ là không bao giờ ghi đè khung đang dùng.
        // Khung trên card đồ họa cần nhiều hơn vì bộ nén phần cứng có thể còn giữ khung cũ.
        bool gpu = encoder.UsesGpuInput;
        var buffers = new byte[gpu ? 0 : 3][];
        for (int i = 0; i < buffers.Length; i++) buffers[i] = new byte[capturer.Width * capturer.Height * 3 / 2];
        int slots = gpu ? ScreenCapturer.GpuSlots : buffers.Length;
        using var worker = new EncodeWorker(encoder, slot => EncodeSlot(encoder, capturer, buffers, slot), SendFrame);
        int current = 0;
        var interval = TimeSpan.FromSeconds(1.0 / preset.Fps);
        // Màn hình đứng yên vẫn gửi thêm vài khung: ảnh nét dần lên và khung cuối không bị kẹt trong bộ nén.
        int settleFrames = preset.Fps / 2;
        int repeats = 0;
        bool dirty = false, hasFrame = false;
        long lastFrame = 0;
        int bitrate = preset.Bitrate;
        long congestedSince = 0, lastRateChange = Stopwatch.GetTimestamp();

        while (!_stopped && _quality == quality)
        {
            if (InputDesktop.SyncIfStale(300))
            {
                Log?.Invoke($"Chuyển sang desktop {InputDesktop.CurrentName}.");
                return false;
            }
            if (_cursor.Poll() is { } cursor) _connection.Send(Msg.Cursor, cursor);

            if (!CanSend(preset.Fps))
            {
                if (congestedSince == 0) congestedSince = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(congestedSince).TotalMilliseconds > 300 && Stopwatch.GetElapsedTime(lastRateChange).TotalSeconds > 1)
                {
                    bitrate = Math.Max(500_000, bitrate * 7 / 10);
                    worker.Bitrate = bitrate;
                    lastRateChange = Stopwatch.GetTimestamp();
                }
                _wake.WaitOne(10);
                continue;
            }
            congestedSince = 0;
            if (bitrate < preset.Bitrate && Stopwatch.GetElapsedTime(lastRateChange).TotalSeconds > 5)
            {
                bitrate = Math.Min(preset.Bitrate, bitrate * 12 / 10);
                worker.Bitrate = bitrate;
                lastRateChange = Stopwatch.GetTimestamp();
            }

            var due = interval - Stopwatch.GetElapsedTime(lastFrame);
            if (lastFrame != 0 && due > TimeSpan.FromMilliseconds(1)) Thread.Sleep(due);
            // Tính nhịp từ đầu chu kỳ, nếu tính sau khi đọc ảnh thì thời gian đọc bị cộng dồn và hụt số hình/giây.
            long cycleStart = Stopwatch.GetTimestamp();

            bool settling = hasFrame && repeats < settleFrames;
            switch (capturer.Capture(dirty || settling ? 0 : 30))
            {
                case CaptureResult.Lost: return false;
                case CaptureResult.NewFrame: dirty = hasFrame = true; break;
            }
            if (dirty)
            {
                current = (current + 1) % slots;
                if (gpu) RenderSlot(capturer, current);
                else capturer.ReadNv12(buffers[current]);
                dirty = false;
                repeats = 0;
            }
            else if (settling) repeats++;
            else continue;

            lastFrame = cycleStart;
            worker.Submit(current);
        }
        return true;
    }

    private static unsafe void RenderSlot(ScreenCapturer capturer, int slot) => capturer.RenderNv12(slot);

    private static unsafe IReadOnlyList<byte[]> EncodeSlot(H264Encoder encoder, ScreenCapturer capturer, byte[][] buffers, int slot) =>
        encoder.UsesGpuInput ? encoder.Encode(capturer.GetSlot(slot)) : encoder.Encode(buffers[slot]);

    private void SendFrame(byte[] packet)
    {
        int seq;
        lock (_ackLock)
        {
            seq = ++_lastSent;
            _sentAt[seq] = Stopwatch.GetTimestamp();
        }
        _connection.Send(Msg.VideoFrame, [.. BitConverter.GetBytes(seq), .. packet]);
    }

    public void End(ByeReason reason)
    {
        _connection.Send(Msg.Bye, [(byte)reason]);
        _stopped = true;
        _connection.CloseAfterFlush();
    }

    private void Stop()
    {
        _stopped = true;
        _wake.Set();
        _input.ReleaseAll();
    }

    public void Dispose()
    {
        Stop();
        if (_video.IsAlive) _video.Join(3000);
    }

    private sealed class EncoderException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Luồng nén: nhận số thứ tự khung NV12, nén rồi gửi. Lỗi được ném lại ở lần Submit kế tiếp.</summary>
    private sealed class EncodeWorker : IDisposable
    {
        private readonly BlockingCollection<int> _queue = new(boundedCapacity: 1);
        private readonly H264Encoder _encoder;
        private readonly Func<int, IReadOnlyList<byte[]>> _encode;
        private readonly Action<byte[]> _send;
        private readonly Thread _thread;
        private volatile Exception? _error;

        public EncodeWorker(H264Encoder encoder, Func<int, IReadOnlyList<byte[]>> encode, Action<byte[]> send)
        {
            (_encoder, _encode, _send) = (encoder, encode, send);
            _thread = new Thread(Run) { IsBackground = true, Name = "NDV nén", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>Đặt giá trị mới để đổi bitrate từ khung kế tiếp.</summary>
        public volatile int Bitrate;

        private void Run()
        {
            int applied = 0;
            try
            {
                foreach (int slot in _queue.GetConsumingEnumerable())
                {
                    int bitrate = Bitrate;
                    if (bitrate != applied) _encoder.SetBitrate(applied = bitrate);
                    foreach (var packet in _encode(slot)) _send(packet);
                }
            }
            catch (Exception e) when (e is COMException or InvalidOperationException) { _error = e; }
        }

        public void Submit(int slot)
        {
            while (true)
            {
                if (_error is { } error) throw new EncoderException(error);
                if (_queue.TryAdd(slot, 100)) return;
            }
        }

        // Phải đợi luồng nén xong hẳn trước khi bên ngoài hủy bộ nén.
        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join();
            _queue.Dispose();
        }
    }
}
