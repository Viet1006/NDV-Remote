using System.Runtime.InteropServices;
using NdvRemote.Input;
using NdvRemote.Net;
using NdvRemote.Video;

namespace NdvRemote.App;

/// <summary>Cửa sổ hiện màn hình máy kia và gửi chuột, phím sang đó.</summary>
internal sealed class ViewerForm : Form
{
    private readonly Settings _settings;
    private readonly VideoPanel _screen = new() { Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel _bar;
    private readonly Label _message = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 34, TextAlign = ContentAlignment.MiddleCenter,
        BackColor = Color.FromArgb(250, 235, 200), ForeColor = Theme.Ink, Visible = false,
    };
    private readonly Label _stats = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 200, 204), Margin = new Padding(8, 8, 0, 0) };
    private readonly Button _fullScreenButton = BarButton("Toàn màn hình");
    private readonly KeyboardHook _keyboard = new();
    private readonly Button _chatButton = BarButton("Chat và file");
    private readonly PeerChannel _channel;
    private readonly ChatForm _chat;
    private bool _closeWithoutAsking;
    private VideoRenderer? _renderer;
    private Size _videoSize;
    private IntPtr _cursorHandle;
    private bool _fullScreen;
    private FormWindowState _previousState;
    private string _connectionMessage = "", _hostMessage = "";

    public ViewerForm(ViewerClient client, Settings settings)
    {
        (Client, _settings) = (client, settings);
        Text = "NDV Remote";
        Icon = AppIcon.Load();
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.Black;
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.PrimaryScreen!.WorkingArea;
        ClientSize = new Size(area.Width * 8 / 10, area.Height * 8 / 10);
        MinimumSize = new Size(480, 320);

        var quality = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 270, Margin = new Padding(0, 5, 8, 0) };
        quality.Items.AddRange([.. QualityPreset.All.Select(q => q.Name)]);
        quality.SelectedIndex = Math.Clamp(settings.Quality, 0, QualityPreset.All.Length - 1);
        quality.SelectedIndexChanged += (_, _) =>
        {
            settings.Quality = quality.SelectedIndex;
            client.SetQuality(quality.SelectedIndex);
            _screen.Focus();
        };
        var systemKeys = new CheckBox
        {
            Text = "Gửi phím Windows, Alt+Tab", AutoSize = true, ForeColor = Color.White, Checked = settings.CaptureSystemKeys, Margin = new Padding(4, 8, 4, 0),
        };
        systemKeys.CheckedChanged += (_, _) =>
        {
            _keyboard.CaptureSystemKeys = settings.CaptureSystemKeys = systemKeys.Checked;
            _screen.Focus();
        };
        _keyboard.CaptureSystemKeys = settings.CaptureSystemKeys;
        _fullScreenButton.Click += (_, _) => { ToggleFullScreen(); _screen.Focus(); };
        var disconnect = BarButton("Ngắt kết nối");
        disconnect.Click += (_, _) => Close();

        _bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Theme.Bar, Padding = new Padding(8, 2, 8, 6), WrapContents = false };
        _bar.Controls.AddRange([_fullScreenButton, _chatButton, quality, systemKeys, disconnect, _stats]);
        Controls.Add(_screen);
        Controls.Add(_message);
        Controls.Add(_bar);

        _keyboard.KeyPressed += client.SendKey;
        _keyboard.ToggleFullScreen += () => BeginInvoke(ToggleFullScreen);
        _screen.MouseMove += (_, e) => OnScreenMouseMove(e);
        _screen.MouseDown += (_, e) => SendButton(e, true);
        _screen.MouseUp += (_, e) => SendButton(e, false);
        _screen.Wheel += client.SendWheel;
        _screen.Repaint = () => { if (_renderer == null || _videoSize.IsEmpty) return false; UseRenderer(r => r.Redraw()); return true; };
        _screen.Resize += (_, _) => UseRenderer(r => r.Resize(_screen.ClientSize.Width, _screen.ClientSize.Height));

        _channel = new PeerChannel(client.SendPeer, settings.GetReceiveFolder(), autoAccept: false);
        client.PeerReceived += _channel.Handle;
        client.StateChanged += (state, _) => { if (state == ViewerState.Connected) _channel.Connect(); else _channel.Disconnect(); };
        _chat = new ChatForm(_channel, isViewer: true);
        _chat.EnableDrop(_screen);
        _chat.Received += _ => OpenChat(activate: false);
        _chat.TransferAdded += _ => OpenChat(activate: false);
        _chatButton.Click += (_, _) => { if (_chat.Visible) _chat.Close(); else OpenChat(activate: true); };

        client.StateChanged += (state, text) => OnUi(() => OnState(state, text));
        client.HostStatusChanged += s => OnUi(() =>
        {
            _hostMessage = s == HostStatus.ScreenUnavailable
                ? "Máy kia đang ở màn hình khóa hoặc hộp thoại UAC. Muốn điều khiển được, hãy cài chế độ hệ thống trên máy đó." : "";
            UpdateMessage();
        });
        client.VideoSizeChanged += size => { _videoSize = size; };
        client.CursorChanged += data => OnUi(() => SetCursor(data));
        client.StatsUpdated += s => OnUi(() => _stats.Text = $"{s.PingMs:0} ms   {s.Fps:0} hình/giây   {s.Mbps:0.0} Mbps");
        _ = Handle;
        CreateRenderer();
        client.GpuProvider = () => _renderer?.Gpu;
        client.FrameDecoded += OnFrame;
    }

    public ViewerClient Client { get; }
    internal ChatForm Chat => _chat;
    internal PeerChannel Channel => _channel;
    internal bool HasRenderer => _renderer != null;

    private void OpenChat(bool activate)
    {
        if (Visible) _chat.Open(this, activate);
    }

    private static Button BarButton(string text)
    {
        var b = Theme.Button(text);
        b.BackColor = Color.FromArgb(54, 64, 69);
        b.ForeColor = Color.White;
        b.FlatAppearance.BorderColor = Color.FromArgb(80, 92, 98);
        b.Padding = new Padding(6, 1, 6, 1);
        b.Margin = new Padding(0, 4, 8, 0);
        b.TabStop = false;
        return b;
    }

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (!IsDisposed) action(); }); }
        catch (InvalidOperationException) { }
    }

    private void OnState(ViewerState state, string text)
    {
        if (state == ViewerState.Connected)
        {
            Text = $"{Client.HostName} - NDV Remote";
            _chat.Text = $"Chat và file - {Client.HostName}";
            _connectionMessage = "";
        }
        else
        {
            _connectionMessage = text;
            _hostMessage = "";
            _stats.Text = "";
        }
        UpdateMessage();
    }

    private void UpdateMessage()
    {
        _message.Text = _connectionMessage.Length > 0 ? _connectionMessage : _hostMessage;
        _message.Visible = _message.Text.Length > 0;
    }

    // ---- Hiển thị ----

    private void CreateRenderer()
    {
        _renderer?.Dispose();
        _renderer = null;
        try { _renderer = new VideoRenderer(_screen.Handle, _screen.ClientSize.Width, _screen.ClientSize.Height); }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            _connectionMessage = "Card đồ họa máy này không hiển thị được hình: " + e.Message;
            UpdateMessage();
        }
    }

    private void OnFrame(in DecodedFrame frame)
    {
        var renderer = _renderer;
        if (renderer == null) return;
        try { renderer.Show(frame); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { RecreateRenderer(renderer); }
    }

    /// <summary>Card đồ họa có thể bị khởi động lại (cập nhật driver, ngủ dậy) nên phải tạo lại phần vẽ khi lỗi.</summary>
    private void UseRenderer(Action<VideoRenderer> action)
    {
        var renderer = _renderer;
        if (renderer == null) return;
        try { action(renderer); }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            RecreateRenderer(renderer);
        }
    }

    private void RecreateRenderer(VideoRenderer broken) => OnUi(() =>
    {
        if (!ReferenceEquals(_renderer, broken)) return;
        CreateRenderer();
        Client.Reconnect(); // bộ giải nén đang gắn với thiết bị cũ nên phải tạo lại theo
    });

    private void SetCursor(byte[] data)
    {
        try
        {
            var cursor = CursorTracker.Parse(data, out var handle);
            _screen.HideCursor = cursor == null;
            _screen.Cursor = cursor ?? Cursors.Default;
            if (_cursorHandle != IntPtr.Zero) Native.DestroyIcon(_cursorHandle);
            _cursorHandle = handle;
        }
        catch (InvalidDataException) { }
    }

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        SuspendLayout();
        if (_fullScreen)
        {
            _previousState = WindowState;
            WindowState = FormWindowState.Normal; // đang phóng to mà bỏ viền thì không che được thanh taskbar
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            _bar.Dock = DockStyle.None;
            _bar.Visible = false;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = _previousState;
            _bar.Dock = DockStyle.Top;
            _bar.Visible = true;
            _bar.SendToBack();
        }
        _fullScreenButton.Text = _fullScreen ? "Thoát toàn màn hình" : "Toàn màn hình";
        ResumeLayout();
    }

    // ---- Chuột và phím ----

    private bool TryMap(Point p, bool clamp, out ushort x, out ushort y)
    {
        x = y = 0;
        var area = VideoRenderer.Fit(_videoSize.Width, _videoSize.Height, _screen.ClientSize.Width, _screen.ClientSize.Height);
        if (area.IsEmpty || (!clamp && !area.Contains(p))) return false;
        x = Normalize(p.X - area.X, area.Width);
        y = Normalize(p.Y - area.Y, area.Height);
        return true;
    }

    internal static ushort Normalize(int position, int length) => (ushort)Math.Clamp((position + 0.5) * 65536 / length, 0, 65535);

    private void OnScreenMouseMove(MouseEventArgs e)
    {
        if (_fullScreen)
        {
            // Đưa chuột lên sát mép trên để hiện thanh công cụ.
            if (!_bar.Visible && e.Y <= 1 && e.Button == MouseButtons.None)
            {
                _bar.Location = new Point((ClientSize.Width - _bar.PreferredSize.Width) / 2, 0);
                _bar.Visible = true;
                _bar.BringToFront();
            }
            else if (_bar.Visible && e.Y > _bar.Height + 20) _bar.Visible = false;
        }
        if (TryMap(e.Location, clamp: e.Button != MouseButtons.None, out var x, out var y)) Client.SendMouseMove(x, y);
    }

    private void SendButton(MouseEventArgs e, bool down)
    {
        _screen.Focus();
        MouseBtn? button = e.Button switch
        {
            MouseButtons.Left => MouseBtn.Left,
            MouseButtons.Right => MouseBtn.Right,
            MouseButtons.Middle => MouseBtn.Middle,
            MouseButtons.XButton1 => MouseBtn.X1,
            MouseButtons.XButton2 => MouseBtn.X2,
            _ => null,
        };
        if (button != null && TryMap(e.Location, clamp: !down, out var x, out var y)) Client.SendMouseButton(button.Value, down, x, y);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _screen.Focus();
        _keyboard.Enable();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _keyboard.Disable();
        Client.SendReleaseAll();
    }

    public void CloseWithoutAsking()
    {
        _closeWithoutAsking = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_closeWithoutAsking || e.CloseReason != CloseReason.UserClosing || !_channel.HasActiveTransfers) return;
        e.Cancel = MessageBox.Show(this, "Đang chuyển file. Ngắt kết nối bây giờ thì file đang chuyển sẽ bị hủy. Vẫn ngắt?", "NDV Remote",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _settings.Save();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _keyboard.Dispose();
            Client.Dispose();
            _channel.Dispose();
            _chat.Dispose();
            _renderer?.Dispose();
            _renderer = null;
            if (_cursorHandle != IntPtr.Zero) Native.DestroyIcon(_cursorHandle);
            _cursorHandle = IntPtr.Zero;
        }
        base.Dispose(disposing);
    }

    /// <summary>Vùng vẽ hình: tự vẽ bằng Direct3D nên chặn việc Windows tô nền gây nháy.</summary>
    private sealed class VideoPanel : Control
    {
        private const int WmSetCursor = 0x20, WmMouseWheel = 0x20A, WmMouseHWheel = 0x20E;

        public VideoPanel() => SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.Selectable, true);

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool HideCursor { get; set; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Func<bool>? Repaint { get; set; }
        public event Action<short, bool>? Wheel;

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Repaint?.Invoke() != true) e.Graphics.Clear(Color.Black);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg is WmMouseWheel or WmMouseHWheel)
            {
                Wheel?.Invoke((short)((long)m.WParam >> 16), m.Msg == WmMouseHWheel);
                m.Result = m.Msg == WmMouseHWheel ? 1 : 0;
                return;
            }
            if (m.Msg == WmSetCursor && HideCursor && ((long)m.LParam & 0xFFFF) == 1 /* HTCLIENT */)
            {
                SetCursorNative(IntPtr.Zero);
                m.Result = 1;
                return;
            }
            base.WndProc(ref m);
        }

        [DllImport("user32.dll", EntryPoint = "SetCursor")]
        private static extern IntPtr SetCursorNative(IntPtr cursor);
    }
}
