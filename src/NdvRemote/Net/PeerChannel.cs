using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace NdvRemote.Net;

/// <summary>
/// Tin nhắn và chuyển file giữa hai máy, giống nhau ở cả hai phía. Lớp này không biết dữ liệu đi đường nào:
/// thẳng qua kết nối, hay qua kênh nội bộ khi máy bị điều khiển chạy chế độ hệ thống. Sự kiện phát từ luồng nền.
/// </summary>
internal sealed class PeerChannel : IDisposable
{
    public const int MaxChatChars = 4000;
    private const int ChunkSize = 16 * 1024;
    private const int EntryCost = 256; // file rỗng cũng tính, để thư mục nhiều file nhỏ không dồn hàng đợi
    private const long MinWindow = 2 * ChunkSize, StartWindow = 4 * ChunkSize, MaxWindow = 8 * 1024 * 1024;
    private const double TargetDelay = 0.010;

    private readonly object _lock = new();
    private readonly Action<Msg, byte[]> _send;
    private readonly string _downloads;
    private readonly bool _autoAccept;
    private readonly Thread _writer;
    private readonly List<Transfer> _transfers = [];
    private readonly HashSet<int> _requests = [];
    private readonly BlockingCollection<Action> _work = [];
    private bool _connected, _disposed;
    private int _nextId = RandomNumberGenerator.GetInt32(1, 1_000_000_000);

    // Điều tiết của lượt đang gửi
    private readonly Queue<(long Credits, long Bytes, long At)> _sent = new();
    private Transfer? _sending;
    private long _sentCredits, _ackedCredits, _sentBytes, _bucketAt, _roundAt;
    private double _window, _roundWindow, _roundRtt, _minRtt, _previousMinRtt;
    private bool _fastStart, _limited, _settling;
    private int _stuckRounds;

    /// <param name="autoAccept">Nhận file không cần hỏi. Bật ở máy bị điều khiển, vì máy kia vốn đã có toàn quyền với nó.</param>
    public PeerChannel(Action<Msg, byte[]> send, string downloads, bool autoAccept)
    {
        (_send, _downloads, _autoAccept) = (send, downloads, autoAccept);
        new Thread(SendLoop) { IsBackground = true, Name = "NDV gửi file" }.Start();
        _writer = new Thread(ReceiveLoop) { IsBackground = true, Name = "NDV nhận file" };
        _writer.Start();
    }

    /// <summary>null: máy kia chưa báo gì (bản cũ); false: máy kia chưa có ai mở app; true: dùng được.</summary>
    public bool? PeerReady { get; private set; }
    public bool Connected { get { lock (_lock) return _connected; } }
    public bool HasActiveTransfers { get { lock (_lock) return _transfers.Exists(t => !t.IsFinished); } }

    public event Action? ReadyChanged;
    public event Action<string>? ChatReceived;
    public event Action<Transfer>? TransferChanged;
    /// <summary>Máy kia muốn lấy file: mở hộp chọn file trên máy này (mã yêu cầu, chọn thư mục hay file).</summary>
    public event Action<int, bool>? PickRequested;

    // ---- Kết nối ----

    public void Connect()
    {
        Disconnect();
        lock (_lock) _connected = true;
        _send(Msg.PeerReady, [1]);
        ReadyChanged?.Invoke();
    }

    public void Disconnect()
    {
        Transfer[] broken;
        lock (_lock)
        {
            if (!_connected) return;
            _connected = false;
            PeerReady = null;
            _requests.Clear();
            broken = [.. _transfers.Where(t => !t.IsFinished)];
        }
        foreach (var t in broken) Finish(t, TransferState.Failed, "Mất kết nối giữa chừng.");
        ReadyChanged?.Invoke();
    }

    /// <summary>Xử lý một gói từ máy kia. Không chặn lâu: việc ghi đĩa chuyển sang luồng riêng.</summary>
    public void Handle(Msg type, byte[] data)
    {
        var r = new PacketReader(data);
        switch (type)
        {
            case Msg.PeerReady:
                PeerReady = r.U8() != 0;
                if (PeerReady == false) FailAll("NDV Remote trên máy kia vừa đóng.");
                ReadyChanged?.Invoke();
                break;
            case Msg.Chat:
                var text = r.Text();
                if (text.Length is > 0 and <= MaxChatChars) ChatReceived?.Invoke(text);
                break;
            case Msg.PickFiles: PickRequested?.Invoke(r.I32(), r.U8() != 0); break;

            case Msg.FileAccept:
                if (Find(r.I32(), incoming: false) is { } accepted)
                    lock (_lock)
                        if (accepted.State == TransferState.Offered) { accepted.State = TransferState.Queued; Monitor.PulseAll(_lock); }
                break;
            case Msg.FileAck:
                int ackId = r.I32();
                OnAck(ackId, r.I64());
                break;
            case Msg.FileSaved: if (Find(r.I32(), false) is { } saved) { saved.Done = saved.Total; Finish(saved, TransferState.Done); } break;
            case Msg.FileStop: if (Find(r.I32(), false) is { } stopped) FinishByPeer(stopped, r.Text()); break;

            case Msg.FileOffer:
                int id = r.I32(), request = r.I32();
                bool folder = r.U8() != 0;
                long total = r.I64();
                OnOffer(new Transfer { Id = id, Incoming = true, IsFolder = folder, Total = Math.Max(0, total), Name = FileNames.Safe(r.Text()), State = TransferState.Offered }, request);
                break;
            case Msg.FileEntry:
                int entryId = r.I32();
                long size = r.I64(), modified = r.I64();
                var path = r.Text();
                Work(entryId, t => OnEntry(t, size, modified, path));
                break;
            case Msg.FileData: Work(r.I32(), t => OnData(t, data.AsSpan(4))); break;
            case Msg.FileDone: Work(r.I32(), OnDone); break;
            case Msg.FileAbort: if (Find(r.I32(), true) is { } aborted) FinishByPeer(aborted, r.Text()); break;
        }
    }

    // ---- Tin nhắn ----

    public bool SendChat(string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaxChatChars || PeerReady != true) return false;
        _send(Msg.Chat, new PacketWriter(text.Length + 4).Text(text).ToArray());
        return true;
    }

    // ---- Gửi file ----

    /// <summary>Mở hộp chọn file trên máy kia; file được chọn sẽ tự gửi về đây.</summary>
    public void RequestFiles(bool folder)
    {
        int request = NextId();
        lock (_lock) _requests.Add(request);
        _send(Msg.PickFiles, new PacketWriter(5).I32(request).U8(folder ? (byte)1 : (byte)0).ToArray());
    }

    public void SendFiles(IEnumerable<string> paths, int request = 0)
    {
        if (PeerReady != true) return;
        var added = new List<(Transfer, string)>();
        foreach (var path in paths)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var name = Path.GetFileName(full);
            var t = new Transfer { Id = NextId(), Incoming = false, Name = name.Length > 0 ? name : "O dia " + full[0], State = TransferState.Preparing };
            lock (_lock) _transfers.Add(t);
            added.Add((t, full));
            Notify(t);
        }
        // Thư mục lớn đếm file mất lâu nên không làm trên luồng giao diện.
        Task.Run(() => { foreach (var (t, path) in added) Offer(t, path, request); });
    }

    private void Offer(Transfer t, string path, int request)
    {
        try
        {
            t.IsFolder = Directory.Exists(path);
            if (t.IsFolder) Collect(t, new DirectoryInfo(path), "");
            else
            {
                var file = new FileInfo(path);
                t.Entries.Add(new TransferEntry(path, "", file.Length, file.LastWriteTimeUtc));
            }
        }
        catch (Exception e) when (IsFileError(e)) { Finish(t, TransferState.Failed, "Không đọc được: " + e.Message); return; }
        lock (_lock)
        {
            if (t.State != TransferState.Preparing) return;
            t.Total = t.Entries.Sum(e => Math.Max(0, e.Size));
            t.State = TransferState.Offered;
        }
        _send(Msg.FileOffer, new PacketWriter(64).I32(t.Id).I32(request).U8(t.IsFolder ? (byte)1 : (byte)0).I64(t.Total).Text(t.Name).ToArray());
        Notify(t);
    }

    private static void Collect(Transfer t, DirectoryInfo directory, string prefix)
    {
        if (t.IsFinished) return;
        foreach (var file in directory.EnumerateFiles())
            t.Entries.Add(new TransferEntry(file.FullName, prefix + file.Name, file.Length, file.LastWriteTimeUtc));
        foreach (var child in directory.EnumerateDirectories())
        {
            if (child.LinkTarget != null) continue; // liên kết thư mục có thể vòng lại chính nó
            t.Entries.Add(new TransferEntry(child.FullName, prefix + child.Name, -1, default));
            Collect(t, child, prefix + child.Name + "/");
        }
    }

    private void SendLoop()
    {
        while (true)
        {
            Transfer? t;
            lock (_lock)
            {
                while (!_disposed && _transfers.Find(x => !x.Incoming && x.State == TransferState.Queued) is null) Monitor.Wait(_lock);
                if (_disposed) return;
                t = _transfers.Find(x => !x.Incoming && x.State == TransferState.Queued)!;
                t.State = TransferState.Active;
                _sending = t;
                _sent.Clear();
                _sentCredits = _ackedCredits = _sentBytes = 0;
                (_window, _roundWindow, _fastStart, _settling, _stuckRounds) = (StartWindow, StartWindow, true, false, 0);
                (_roundRtt, _roundAt) = (double.MaxValue, Stopwatch.GetTimestamp());
                (_minRtt, _previousMinRtt, _bucketAt) = (double.MaxValue, double.MaxValue, Stopwatch.GetTimestamp());
            }
            Notify(t);
            try
            {
                if (!SendContent(t)) continue;
                lock (_lock) if (t.State == TransferState.Active) t.State = TransferState.Finishing;
                _send(Msg.FileDone, new PacketWriter(4).I32(t.Id).ToArray());
            }
            catch (Exception e) when (IsFileError(e))
            {
                if (Finish(t, TransferState.Failed, "Không đọc được file: " + e.Message))
                    _send(Msg.FileAbort, new PacketWriter(64).I32(t.Id).Text("không đọc được file gốc").ToArray());
            }
        }
    }

    private bool SendContent(Transfer t)
    {
        foreach (var entry in t.Entries)
        {
            // Mở file trước khi báo, để lỗi thì máy kia chưa tạo gì.
            using var file = entry.Size < 0 ? null
                : new FileStream(entry.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            if (!Reserve(t, EntryCost, 0)) return false;
            _send(Msg.FileEntry, new PacketWriter(64).I32(t.Id).I64(entry.Size).I64(entry.Modified.Ticks).Text(entry.Path).ToArray());
            for (long left = entry.Size; left > 0;)
            {
                int count = (int)Math.Min(left, ChunkSize);
                var packet = new byte[4 + count];
                BitConverter.TryWriteBytes(packet, t.Id);
                file!.ReadExactly(packet, 4, count);
                if (!Reserve(t, count, count)) return false;
                _send(Msg.FileData, packet);
                left -= count;
            }
        }
        return true;
    }

    /// <summary>Đợi tới lượt được gửi thêm. Trả về false nếu lượt chuyển này đã bị hủy.</summary>
    private bool Reserve(Transfer t, int credits, int bytes)
    {
        lock (_lock)
        {
            while (t.State == TransferState.Active && _sentCredits - _ackedCredits + credits > _window && !_disposed)
            {
                _limited = true;
                Monitor.Wait(_lock);
            }
            if (t.State != TransferState.Active || _disposed) return false;
            _sentCredits += credits;
            _sentBytes += bytes;
            _sent.Enqueue((_sentCredits, _sentBytes, Stopwatch.GetTimestamp()));
            return true;
        }
    }

    /// <summary>
    /// Gửi nhanh hết mức mà không làm hình bị trễ: khi thời gian phản hồi dài hơn mức tốt nhất khoảng 10 ms
    /// tức là đường truyền bắt đầu ứ, thì giảm lượng dữ liệu đang trên đường.
    /// </summary>
    private void OnAck(int id, long credits)
    {
        Transfer t;
        lock (_lock)
        {
            if (_sending is not { } sending || sending.Id != id) return;
            t = sending;
            long at = 0;
            while (_sent.TryPeek(out var s) && s.Credits <= credits)
            {
                (at, t.Done) = (s.At, s.Bytes);
                _sent.Dequeue();
            }
            if (at == 0) return;
            long acked = credits - _ackedCredits;
            _ackedCredits = credits;
            double rtt = Stopwatch.GetElapsedTime(at).TotalSeconds;
            if (Stopwatch.GetElapsedTime(_bucketAt).TotalSeconds > 15)
                (_previousMinRtt, _minRtt, _bucketAt) = (_minRtt, double.MaxValue, Stopwatch.GetTimestamp());
            _minRtt = Math.Min(_minRtt, rtt);
            _roundRtt = Math.Min(_roundRtt, rtt);
            // Lúc đầu tăng gấp đôi mỗi nhịp để nhanh chóng tìm ra tốc độ đường truyền.
            if (_fastStart && _limited) _window = Math.Min(Math.Min(MaxWindow, _roundWindow * 2), _window + acked);
            double best = Math.Min(_minRtt, _previousMinRtt);
            if (Stopwatch.GetElapsedTime(_roundAt).TotalSeconds >= Math.Max(0.02, best)) EndRound(_roundRtt - best > TargetDelay);
            Monitor.PulseAll(_lock);
        }
        NotifyProgress(t);
    }

    /// <summary>
    /// Mỗi nhịp dài khoảng một vòng đi về. Xét phản hồi nhanh nhất trong nhịp: đường truyền ứ thì mọi gói đều chậm,
    /// còn máy bận hay Wi-Fi chập chờn chỉ làm chậm vài gói, không được vì thế mà giảm tốc.
    /// </summary>
    private void EndRound(bool congested)
    {
        if (_settling) _settling = false; // vừa giảm xong, các phản hồi này vẫn còn là của lúc trước
        else if (congested && _window <= MinWindow)
        {
            // Đã gửi ít nhất có thể mà vẫn chậm thì không phải do mình: máy đang bận hoặc đường truyền vừa đổi.
            // Lấy mức hiện tại làm chuẩn mới, nếu không sẽ kẹt mãi ở tốc độ thấp nhất.
            if (++_stuckRounds >= 3) (_minRtt, _previousMinRtt, _bucketAt, _stuckRounds) = (_roundRtt, double.MaxValue, Stopwatch.GetTimestamp(), 0);
        }
        else if (congested)
        {
            _stuckRounds = 0;
            _window = Math.Max(MinWindow, _window * 0.75);
            _fastStart = false;
            _settling = true;
        }
        else if (!_fastStart && _limited) _window = Math.Min(MaxWindow, _window + 4 * ChunkSize);
        (_roundWindow, _roundRtt, _roundAt, _limited) = (_window, double.MaxValue, Stopwatch.GetTimestamp(), false);
    }

    // ---- Nhận file ----

    private void OnOffer(Transfer t, int request)
    {
        bool accept;
        lock (_lock)
        {
            if (!_connected || _transfers.Exists(x => x.Incoming && x.Id == t.Id)) return;
            _transfers.Add(t);
            accept = _autoAccept || _requests.Contains(request);
        }
        if (accept) Accept(t); else Notify(t);
    }

    public void Accept(Transfer t) => Work(t.Id, _ =>
    {
        lock (_lock) if (t.State != TransferState.Offered) return;
        Directory.CreateDirectory(_downloads);
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_downloads))!) is { IsReady: true } drive && drive.AvailableFreeSpace < t.Total + 50_000_000)
            throw new IOException($"ổ đĩa không đủ chỗ trống, cần {FileNames.FormatSize(t.Total)}");
        // Ghi vào tên tạm, xong hẳn mới đổi sang tên thật để không ai mở nhầm file dở.
        t.PartPath = FileNames.Unique(_downloads, t.Name + ".ndvpart", t.IsFolder);
        if (t.IsFolder) Directory.CreateDirectory(t.PartPath);
        lock (_lock) if (t.State == TransferState.Offered) t.State = TransferState.Active;
        _send(Msg.FileAccept, new PacketWriter(4).I32(t.Id).ToArray());
        Notify(t);
    });

    private void OnEntry(Transfer t, long size, long modified, string path)
    {
        if (t.State != TransferState.Active) return;
        if (t.Current != null || size > t.Total - t.Done || (!t.IsFolder && size < 0)) throw new InvalidDataException("dữ liệu không khớp");
        var target = t.IsFolder ? Path.Combine(t.PartPath!, FileNames.SafeRelative(path)) : t.PartPath!;
        if (size < 0) Directory.CreateDirectory(target);
        else
        {
            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            t.Current = new FileStream(t.IsFolder ? FileNames.Unique(parent, Path.GetFileName(target)) : target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024);
            t.CurrentLeft = size;
            t.CurrentModified = modified > DateTime.UnixEpoch.Ticks && modified < DateTime.MaxValue.Ticks ? new DateTime(modified, DateTimeKind.Utc) : default;
            if (size == 0) CloseCurrent(t);
        }
        Acknowledge(t, EntryCost);
    }

    private void OnData(Transfer t, ReadOnlySpan<byte> data)
    {
        if (t.State != TransferState.Active) return;
        if (t.Current == null || data.Length > t.CurrentLeft) throw new InvalidDataException("dữ liệu không khớp");
        t.Current.Write(data);
        t.CurrentLeft -= data.Length;
        t.Done += data.Length;
        if (t.CurrentLeft == 0) CloseCurrent(t);
        Acknowledge(t, data.Length);
        NotifyProgress(t);
    }

    private void Acknowledge(Transfer t, int credits)
    {
        t.Credits += credits;
        _send(Msg.FileAck, new PacketWriter(12).I32(t.Id).I64(t.Credits).ToArray());
    }

    private static void CloseCurrent(Transfer t)
    {
        var path = t.Current!.Name;
        t.Current.Dispose();
        t.Current = null;
        if (t.CurrentModified != default) File.SetLastWriteTimeUtc(path, t.CurrentModified);
    }

    private void OnDone(Transfer t)
    {
        if (t.State != TransferState.Active) return;
        if (t.Current != null || t.Done != t.Total || !Path.Exists(t.PartPath)) throw new InvalidDataException("dữ liệu bị thiếu");
        var final = FileNames.Unique(_downloads, t.Name, t.IsFolder);
        if (t.IsFolder) Directory.Move(t.PartPath!, final); else File.Move(t.PartPath!, final);
        t.PartPath = null;
        t.SavedPath = final;
        _send(Msg.FileSaved, new PacketWriter(4).I32(t.Id).ToArray());
        Finish(t, TransferState.Done);
    }

    private void Work(int id, Action<Transfer> action)
    {
        if (Find(id, incoming: true) is not { } t) return;
        Enqueue(() =>
        {
            try { action(t); }
            catch (Exception e) when (IsFileError(e))
            {
                if (Finish(t, TransferState.Failed, "Không lưu được: " + e.Message))
                    _send(Msg.FileStop, new PacketWriter(64).I32(t.Id).Text(e is InvalidDataException ? e.Message : "không lưu được file: " + e.Message).ToArray());
            }
        });
    }

    private void Enqueue(Action action)
    {
        try { _work.Add(action); }
        catch (InvalidOperationException) { }
    }

    private void ReceiveLoop()
    {
        foreach (var action in _work.GetConsumingEnumerable()) action();
    }

    /// <summary>Xóa phần đang nhận dở. Chạy trên luồng ghi nên không giẫm lên lượt ghi cuối.</summary>
    private static void CleanUp(Transfer t)
    {
        try
        {
            t.Current?.Dispose();
            t.Current = null;
            if (t.PartPath == null) return;
            if (t.IsFolder) { if (Directory.Exists(t.PartPath)) Directory.Delete(t.PartPath, recursive: true); }
            else File.Delete(t.PartPath);
            t.PartPath = null;
        }
        catch (Exception e) when (IsFileError(e)) { }
    }

    // ---- Chung ----

    public void Cancel(Transfer t)
    {
        if (!Finish(t, TransferState.Cancelled)) return;
        _send(t.Incoming ? Msg.FileStop : Msg.FileAbort, new PacketWriter(8).I32(t.Id).Text("").ToArray());
    }

    private void FinishByPeer(Transfer t, string reason)
    {
        if (reason.Length == 0) Finish(t, TransferState.Cancelled, "Máy kia đã hủy.");
        else Finish(t, TransferState.Failed, "Máy kia báo: " + reason[..Math.Min(reason.Length, 300)]);
    }

    private void FailAll(string error)
    {
        Transfer[] active;
        lock (_lock) active = [.. _transfers.Where(t => !t.IsFinished)];
        foreach (var t in active) Finish(t, TransferState.Failed, error);
    }

    private bool Finish(Transfer t, TransferState state, string? error = null)
    {
        lock (_lock)
        {
            if (t.IsFinished) return false;
            (t.State, t.Error) = (state, error);
            _transfers.Remove(t);
            Monitor.PulseAll(_lock);
        }
        if (t.Incoming && state != TransferState.Done) Enqueue(() => CleanUp(t));
        Notify(t);
        return true;
    }

    private void NotifyProgress(Transfer t)
    {
        var since = Stopwatch.GetElapsedTime(t.RateAt).TotalSeconds;
        if (t.RateAt == 0) (t.RateAt, t.RateBytes) = (Stopwatch.GetTimestamp(), t.Done);
        else if (since >= 0.8)
        {
            t.BytesPerSecond = (t.Done - t.RateBytes) / since;
            (t.RateAt, t.RateBytes) = (Stopwatch.GetTimestamp(), t.Done);
        }
        if (t.NotifiedAt != 0 && Stopwatch.GetElapsedTime(t.NotifiedAt).TotalMilliseconds < 100) return;
        Notify(t);
    }

    private void Notify(Transfer t)
    {
        t.NotifiedAt = Stopwatch.GetTimestamp();
        TransferChanged?.Invoke(t);
    }

    private Transfer? Find(int id, bool incoming)
    {
        lock (_lock) return _transfers.Find(t => t.Id == id && t.Incoming == incoming);
    }

    private int NextId() => Interlocked.Increment(ref _nextId);

    private static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    public void Dispose()
    {
        Disconnect();
        lock (_lock)
        {
            _disposed = true;
            Monitor.PulseAll(_lock);
        }
        _work.CompleteAdding();
        _writer.Join(1000); // để kịp xóa phần đang nhận dở
    }
}
