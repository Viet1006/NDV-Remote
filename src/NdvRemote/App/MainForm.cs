using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using NdvRemote.Input;
using NdvRemote.Net;
using NdvRemote.Service;

namespace NdvRemote.App;

/// <summary>Cửa sổ chính: bên trái cho phép điều khiển máy này, bên phải kết nối tới máy khác.</summary>
internal sealed class MainForm : Form
{
    private readonly Settings _settings;
    private readonly AppOptions _options;
    private readonly ClipboardSync _clipboard = new();
    private readonly NotifyIcon _tray;
    private readonly ToolTip _tips = new();
    private readonly List<ViewerForm> _viewers = [];
    private readonly Dictionary<ViewerForm, ImageChannel> _viewerImages = [];
    private readonly ImageChannel _hostImages;
    private HostServer? _host;
    private bool _exiting, _trayHintShown, _startHidden;

    // Chế độ hệ thống: service nhận kết nối thay cho cửa sổ này, ở đây chỉ hỏi trạng thái.
    private readonly System.Windows.Forms.Timer _serviceTimer = new() { Interval = 1500 };
    private bool _serviceMode, _outdated, _setupTried, _settingUp;
    private AgentStatus? _agent;
    private string? _announcedViewer;

    // Chat và file với máy đang điều khiển máy này, đi thẳng qua _host hoặc qua service.
    private readonly PeerChannel _peer;
    private readonly ChatForm _chat;
    private PeerRelayClient? _relay;
    private bool _picking;
    private volatile bool _hostPeerConnected;

    private readonly TextBox _address = ReadOnlyBox();
    private readonly Label _hostStatus = Theme.Label("");
    private readonly Button _shareButton = Theme.Button("Bật");
    private readonly Button _kickButton = Theme.Button("Ngắt máy kia");
    private readonly Button _chatButton = Theme.Button("Chat và file");
    private readonly LinkLabel _tailscaleLink = Link("Tải Tailscale");
    private readonly LinkLabel _adminLink = Link("Chạy lại với quyền admin");
    private readonly LinkLabel _updateLink = Link("Cập nhật chế độ hệ thống lên bản này");
    private readonly LinkLabel _serviceLink = Link("Điều khiển cả UAC và màn hình khóa");

    private readonly ComboBox _device = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _devicePassword = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Margin = new Padding(0, 0, 0, 10) };
    private readonly TableLayoutPanel _passwordRow = new() { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Visible = false };
    private readonly ComboBox _quality = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _connectButton = Theme.Button("Kết nối", primary: true);
    private readonly Label _connectStatus = Theme.Label("", Theme.Muted);

    public MainForm(Settings settings, AppOptions options)
    {
        (_settings, _options) = (settings, options);
        _startHidden = options.StartHidden;
        Text = "NDV Remote";
        Icon = AppIcon.Load();
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Theme.Page;
        ForeColor = Theme.Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(820, 460);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(16), BackColor = Theme.Page };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        columns.Controls.Add(BuildHostCard(), 0, 0);
        columns.Controls.Add(BuildConnectCard(), 1, 0);
        Controls.Add(columns);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Mở NDV Remote", null, (_, _) => ShowWindow());
        menu.Items.Add("Chat và file", null, (_, _) => _chat!.Open(null, activate: true));
        menu.Items.Add("Ngắt máy đang điều khiển", null, (_, _) => Kick());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Thoát", null, (_, _) => ExitApp());
        _tray = new NotifyIcon { Icon = Icon, Text = "NDV Remote", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowWindow();

        _clipboard.TextCopied += text =>
        {
            _host?.Session?.SendClipboard(text);
            foreach (var v in _viewers) v.Client.SendClipboard(text);
            _hostImages!.Cancel(); // chữ mới hơn hình đang gửi dở
            foreach (var images in _viewerImages.Values) images.Cancel();
        };
        _clipboard.ImageCopied += png =>
        {
            if (_hostPeerConnected) _hostImages!.Send(png);
            foreach (var images in _viewerImages.Values) images.Send(png);
        };

        _ = Handle; // cần có handle trước khi luồng nền gọi BeginInvoke
        void SendToViewer(Msg type, byte[] data) { if (_relay is { } relay) relay.Send(type, data); else _host?.SendPeer(type, data); }
        _hostImages = new ImageChannel(SendToViewer);
        _hostImages.Received += png => OnUi(() => _ = _clipboard.SetImage(png));
        _peer = new PeerChannel(SendToViewer,
            settings.GetReceiveFolder(), autoAccept: true);
        _peer.PickRequested += (request, folder) => OnUi(() => PickFilesForPeer(request, folder));
        _chat = new ChatForm(_peer, isViewer: false);
        _chat.Received += _ => _chat.Open(null, activate: false);
        _chat.TransferFinished += t =>
        {
            if (t is { Incoming: true, State: TransferState.Done } && !_chat.Visible)
                _tray.ShowBalloonTip(4000, "NDV Remote", $"Đã nhận {t.Name}, lưu trong {Path.GetDirectoryName(t.SavedPath)}.", ToolTipIcon.Info);
        };
        _serviceMode = !_options.Loopback && ServiceInfo.IsInstalled;
        if (_serviceMode) StartRelay();
        else if (_settings.Sharing) StartSharing();
        if (!_options.Loopback)
        {
            _serviceTimer.Tick += async (_, _) => await PollService();
            _serviceTimer.Start();
        }
        UpdateHostUi();
        Shown += async (_, _) => await RefreshDevices();
    }

    private static TextBox ReadOnlyBox() => new()
    {
        ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Color.White, ForeColor = Theme.Ink,
        Font = new Font("Segoe UI Semibold", 17f), Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12), TabStop = false,
    };

    private static LinkLabel Link(string text) => new()
    {
        Text = text, AutoSize = true, LinkColor = Theme.Accent, ActiveLinkColor = Theme.Ink, Margin = new Padding(0, 6, 12, 0), LinkBehavior = LinkBehavior.HoverUnderline,
    };

    private static TableLayoutPanel Card(string title, string subtitle, Padding margin)
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.White, Padding = new Padding(20, 16, 20, 16), Margin = margin };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Controls.Add(Theme.Label(title, font: new Font("Segoe UI Semibold", 12.5f)));
        var sub = Theme.Label(subtitle, Theme.Muted);
        sub.Margin = new Padding(0, 0, 0, 14);
        card.Controls.Add(sub);
        return card;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private Control BuildHostCard()
    {
        var card = Card("Máy này", "Mở NDV Remote ở máy kia rồi chọn máy này để điều khiển.", new Padding(0, 0, 8, 0));
        card.Controls.Add(Theme.Label("Địa chỉ", Theme.Muted));
        card.Controls.Add(_address);
        var note = Theme.Label("Không cần mật khẩu. Chỉ máy đăng nhập cùng tài khoản Tailscale mới vào được.", Theme.Muted);
        note.MaximumSize = new Size(340, 0);
        note.Margin = new Padding(0, 0, 0, 14);
        card.Controls.Add(note);
        _hostStatus.MaximumSize = new Size(340, 0);
        _hostStatus.Margin = new Padding(0, 0, 0, 10);
        card.Controls.Add(_hostStatus);
        foreach (var b in new[] { _shareButton, _chatButton, _kickButton }) b.Margin = new Padding(0, 0, 8, 6);
        card.Controls.Add(Row(_shareButton, _chatButton, _kickButton));
        card.Controls.Add(Row(_tailscaleLink, _updateLink, _serviceLink, _adminLink));

        _shareButton.Click += (_, _) =>
        {
            if (_serviceMode) { _ = RunSetup("--uninstall-service"); return; }
            if (_host == null) StartSharing(); else StopSharing();
            _settings.Sharing = _host != null;
            _settings.Save();
            UpdateHostUi();
        };
        _kickButton.Click += (_, _) => Kick();
        _chatButton.Click += (_, _) => _chat.Open(null, activate: true);
        _updateLink.LinkClicked += (_, _) => _ = RunSetup("--install-service");
        _serviceLink.LinkClicked += (_, _) => _ = RunSetup("--install-service");
        _tips.SetToolTip(_serviceLink, "Cài một Windows service trên máy này. Cần quyền admin một lần.");
        _tailscaleLink.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(Tailscale.DownloadUrl) { UseShellExecute = true });
        _adminLink.LinkClicked += (_, _) => RestartAsAdmin();
        _tips.SetToolTip(_adminLink, "Cần khi muốn điều khiển các cửa sổ đang chạy bằng quyền admin, ví dụ Task Manager.");
        return card;
    }

    private Control BuildConnectCard()
    {
        var card = Card("Điều khiển máy khác", "Máy kia cũng phải bật Tailscale và NDV Remote.", new Padding(8, 0, 0, 0));
        card.Controls.Add(Theme.Label("Tên máy hoặc địa chỉ Tailscale", Theme.Muted));
        _device.Margin = new Padding(0, 0, 0, 10);
        card.Controls.Add(_device);
        _passwordRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _passwordRow.Controls.Add(Theme.Label("Mật khẩu của máy kia (máy đó đang chạy bản cũ)", Theme.Muted), 0, 0);
        _passwordRow.Controls.Add(_devicePassword, 0, 1);
        card.Controls.Add(_passwordRow);
        card.Controls.Add(Theme.Label("Chất lượng hình", Theme.Muted));
        _quality.Items.AddRange([.. QualityPreset.All.Select(q => q.Name)]);
        _quality.SelectedIndex = Math.Clamp(_settings.Quality, 0, QualityPreset.All.Length - 1);
        _quality.Margin = new Padding(0, 0, 0, 14);
        card.Controls.Add(_quality);
        var refresh = Theme.Button("Tải lại danh sách");
        refresh.Click += async (_, _) => await RefreshDevices();
        card.Controls.Add(Row(_connectButton, refresh));
        _connectStatus.MaximumSize = new Size(340, 0);
        _connectStatus.Margin = new Padding(0, 10, 0, 0);
        card.Controls.Add(_connectStatus);

        _device.Text = _settings.LastAddress;
        _device.TextChanged += (_, _) => AskPassword(false);
        _connectButton.Click += (_, _) => ConnectToDevice();
        AcceptButton = _connectButton;
        return card;
    }

    private string SelectedAddress() =>
        _device.SelectedItem is TailscalePeer peer && _device.Text == peer.ToString() ? peer.Address.ToString() : _device.Text.Trim();

    private async Task RefreshDevices()
    {
        var peers = await Tailscale.GetPeersAsync();
        if (IsDisposed) return;
        var current = SelectedAddress();
        bool asking = _devicePassword.Visible;
        var password = _devicePassword.Text;
        _device.BeginUpdate();
        _device.Items.Clear();
        _device.Items.AddRange([.. peers]);
        _device.EndUpdate();
        if (peers.FirstOrDefault(p => p.Address.ToString() == current) is { } match) _device.SelectedItem = match;
        else if (current.Length == 0 && peers.FirstOrDefault(p => p.Online) is { } first) _device.SelectedItem = first;
        else _device.Text = current;
        if (asking && SelectedAddress() == current) { AskPassword(true); _devicePassword.Text = password; }
    }

    private void AskPassword(bool ask)
    {
        _passwordRow.Visible = ask;
        if (!ask) _devicePassword.Text = "";
    }

    // ---- Cho phép điều khiển máy này ----

    private void StartSharing()
    {
        _host = new HostServer(Protocol.OpenPassword, _options.Loopback, _options.Port) { Allowed = new OwnDevices(null, Tailscale.GetInfo) };
        _host.Changed += () => OnUi(UpdateHostUi);
        _host.ViewerConnected += name => OnUi(() => Announce(name));
        _host.ClipboardReceived += text => { _hostImages.Cancel(); OnUi(() => _clipboard.Set(text)); };
        _host.PeerConnected += OnPeerConnected;
        _host.PeerDisconnected += OnPeerDisconnected;
        _host.PeerReceived += OnPeerMessage;
        _host.Start();
    }

    private void StartRelay()
    {
        var relay = new PeerRelayClient(ServiceInfo.PeerPipeName);
        relay.ViewerConnected += OnPeerConnected;
        relay.ViewerDisconnected += OnPeerDisconnected;
        relay.Received += OnPeerMessage;
        _relay = relay;
        relay.Start();
    }

    private void OnPeerConnected(string name)
    {
        _hostImages.Cancel();
        _hostPeerConnected = true;
        _peer.Connect();
        OnUi(() => _chat.Text = $"Chat và file - {name}");
    }

    private void OnPeerDisconnected()
    {
        _hostPeerConnected = false;
        _hostImages.Cancel();
        _peer.Disconnect();
    }

    private void OnPeerMessage(Msg type, byte[] data)
    {
        if (type is Msg.ImageStart or Msg.ImageData or Msg.ImageAck) _hostImages.Handle(type, data);
        else _peer.Handle(type, data);
    }

    /// <summary>Máy điều khiển bấm "Lấy file": hộp chọn hiện ở đây, họ nhìn thấy và tự chọn qua màn hình từ xa.</summary>
    private void PickFilesForPeer(int request, bool folder)
    {
        if (_picking) return;
        _picking = true;
        try
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            // Cửa sổ chủ trong suốt luôn nằm trên cùng, để hộp chọn không bị cửa sổ khác che.
            using var owner = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, TopMost = true, Opacity = 0, Size = new Size(1, 1), Location = new Point(area.X + area.Width / 4, area.Y + area.Height / 4) };
            owner.Show();
            owner.Activate();
            var paths = ChatForm.Pick(owner, folder);
            if (paths.Length > 0) _peer.SendFiles(paths, request);
        }
        finally { _picking = false; }
    }

    private void StopSharing()
    {
        var host = _host;
        _host = null;
        if (host == null) return;
        // Máy chủ cũ đóng ở luồng nền: đừng để nó báo ngắt nhầm sang phiên mới đi qua service.
        host.PeerDisconnected -= OnPeerDisconnected;
        host.PeerReceived -= OnPeerMessage;
        OnPeerDisconnected();
        Task.Run(host.Dispose);
    }

    private async Task PollService()
    {
        _serviceTimer.Stop();
        try
        {
            bool installed = ServiceInfo.IsInstalled;
            if (installed != _serviceMode)
            {
                _serviceMode = installed;
                if (installed)
                {
                    StopSharing(); // nhường cổng cho service
                    StartRelay();
                }
                else
                {
                    _relay?.Dispose();
                    _relay = null;
                    _settings.AutoSystemMode = false;
                    _settings.Save();
                    if (_settings.Sharing) StartSharing();
                }
            }
            _outdated = installed && ServiceInfo.IsOutdated;
            _agent = installed ? await AgentPipeClient.GetStatusAsync() : null;
            if (IsDisposed) return;
            if (_agent?.Viewer is { } viewer && viewer != _announcedViewer) Announce(viewer);
            _announcedViewer = _agent?.Viewer;
            UpdateHostUi();
            AutoSetup();
        }
        finally { if (!IsDisposed && !_exiting) _serviceTimer.Start(); }
    }

    private void Announce(string viewer) => _tray.ShowBalloonTip(4000, "NDV Remote", $"{viewer} đang điều khiển máy này.", ToolTipIcon.Info);

    private void Kick()
    {
        if (_serviceMode) _ = AgentPipeClient.KickAsync();
        else _host?.Kick();
    }

    /// <summary>Mở app là tự xin cài (hoặc cập nhật) chế độ hệ thống, người dùng chỉ cần bấm Yes. Mỗi lần mở app hỏi một lần.</summary>
    private void AutoSetup()
    {
        if (_setupTried || _settingUp || _serviceMode && !_outdated) return;
        if (!_settings.Sharing || !_settings.AutoSystemMode || Installer.IsManagedDevice() || Tailscale.GetLocalAddress() == null) return;
        _setupTried = true;
        _ = RunSetup("--install-service");
    }

    /// <summary>Mở lại chính app này bằng quyền admin để cài đặt; người dùng xác nhận ở hộp thoại UAC.</summary>
    private async Task RunSetup(string command)
    {
        if (_settingUp) return;
        _settingUp = true;
        UpdateHostUi();
        try
        {
            // Chờ ở luồng khác: Windows giữ lời gọi này tới khi người dùng bấm Yes hoặc No.
            await Task.Run(async () =>
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, command) { UseShellExecute = true, Verb = "runas" });
                if (process != null) await process.WaitForExitAsync();
            });
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { } // người dùng bấm "No"
        _settingUp = false;
        if (IsDisposed) return;
        if (command == "--install-service" && ServiceInfo.IsInstalled) { _settings.AutoSystemMode = true; _settings.Save(); }
        UpdateHostUi();
    }

    private void UpdateServiceUi()
    {
        var viewer = _agent?.Viewer;
        _address.Text = _agent?.Address ?? "Chưa có";
        _address.ForeColor = _agent?.Address != null ? Theme.Ink : Theme.Muted;
        (_hostStatus.Text, _hostStatus.ForeColor) = _agent switch
        {
            _ when _settingUp => ("Đang cài đặt. Bấm Yes nếu Windows hỏi quyền.", Theme.Muted),
            null => ("Chế độ hệ thống đang khởi động hoặc gặp lỗi. Xem " + ServiceInfo.LogPath, Theme.Danger),
            _ when viewer != null => ($"{viewer} đang điều khiển máy này.", Theme.Danger),
            { Error: { } error } => (error, Theme.Danger),
            { Address: null } => ("Tailscale chưa kết nối. Mở Tailscale và đăng nhập, địa chỉ sẽ tự hiện ra.", Theme.Danger),
            _ when _outdated => ($"Chế độ hệ thống đang chạy bản {ServiceInfo.InstalledVersion}. Bấm cập nhật ở dưới.", Theme.Danger),
            _ => ("Chế độ hệ thống đang bật: điều khiển được cả UAC và màn hình khóa.", Theme.Accent),
        };
        _shareButton.Text = "Gỡ chế độ hệ thống";
        _serviceLink.Visible = _adminLink.Visible = false;
        _kickButton.Visible = _chatButton.Visible = viewer != null;
        _updateLink.Visible = _outdated && !_settingUp;
        _tailscaleLink.Visible = !Tailscale.IsInstalled;
        _tray.Text = viewer != null ? "NDV Remote - đang bị điều khiển" : "NDV Remote";
    }

    private void UpdateHostUi()
    {
        if (_serviceMode) { UpdateServiceUi(); return; }
        _serviceLink.Visible = !_options.Loopback && !_settingUp;
        var address = _host?.Address;
        var viewer = _host?.Session?.ViewerName;
        _address.Text = address?.ToString() ?? "Chưa có";
        _address.ForeColor = address != null ? Theme.Ink : Theme.Muted;
        (_hostStatus.Text, _hostStatus.ForeColor) = _host switch
        {
            null => ("Đang tắt. Máy khác không điều khiển được máy này.", Theme.Muted),
            _ when _settingUp => ("Đang bật điều khiển UAC và màn hình khóa. Bấm Yes nếu Windows hỏi quyền.", Theme.Muted),
            _ when viewer != null => ($"{viewer} đang điều khiển máy này.", Theme.Danger),
            { Error: { } error } => (error, Theme.Danger),
            _ when address != null => ("Đang bật, sẵn sàng nhận kết nối.", Theme.Accent),
            _ when !Tailscale.IsInstalled => ("Máy này chưa cài Tailscale. Cài và đăng nhập xong thì địa chỉ sẽ tự hiện ra.", Theme.Danger),
            _ => ("Tailscale chưa kết nối. Mở Tailscale và đăng nhập, địa chỉ sẽ tự hiện ra.", Theme.Danger),
        };
        _shareButton.Text = _host == null ? "Bật cho điều khiển" : "Tắt cho điều khiển";
        _kickButton.Visible = _chatButton.Visible = viewer != null;
        _updateLink.Visible = false;
        _tailscaleLink.Visible = !_options.Loopback && !Tailscale.IsInstalled;
        _adminLink.Visible = !IsAdmin();
        _tray.Text = viewer != null ? "NDV Remote - đang bị điều khiển" : "NDV Remote";
    }

    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void RestartAsAdmin()
    {
        SingleInstance.Release();
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            ExitApp();
        }
        catch (Win32Exception) { SingleInstance.TryAcquire(ShowWindowFromOtherInstance); } // người dùng bấm "No"
    }

    // ---- Điều khiển máy khác ----

    private void ConnectToDevice()
    {
        var address = SelectedAddress();
        if (address.Length == 0) { ShowConnectStatus("Chọn hoặc nhập địa chỉ máy kia.", Theme.Danger); return; }
        if (!_options.Loopback && IPAddress.TryParse(address, out var ip) && ip.Equals(Tailscale.GetLocalAddress()))
        {
            ShowConnectStatus("Đây là địa chỉ của chính máy này. Hãy nhập địa chỉ hiện trên máy kia.", Theme.Danger);
            return;
        }
        _settings.Quality = _quality.SelectedIndex;
        _connectButton.Enabled = false;
        ShowConnectStatus("Đang kết nối...", Theme.Muted);
        // Bản mới không có mật khẩu. Chỉ khi máy kia chạy bản cũ mới dùng tới mật khẩu đã nhớ, chưa nhớ thì hỏi.
        if (_devicePassword is { Visible: true, TextLength: > 0 }) Connect(address, _devicePassword.Text, null);
        else Connect(address, Protocol.OpenPassword, _settings.GetDevicePassword(address));
    }

    private void Connect(string address, string password, string? fallback)
    {
        var client = new ViewerClient(address, password, _quality.SelectedIndex, _options.Loopback, _options.Port);
        var viewer = new ViewerForm(client, _settings);
        var images = new ImageChannel(client.SendPeer);
        client.PeerReceived += images.Handle;
        client.StateChanged += (state, _) => { if (state != ViewerState.Connected) images.Cancel(); };
        images.Received += png => OnUi(() => _ = _clipboard.SetImage(png));
        bool opened = false;
        client.StateChanged += (state, message) => OnUi(() =>
        {
            if (opened) return;
            if (state == ViewerState.Connected)
            {
                opened = true;
                _connectButton.Enabled = true;
                ShowConnectStatus($"Đang điều khiển {client.HostName}.", Theme.Accent);
                _settings.RememberDevice(address, client.HostName, password == Protocol.OpenPassword ? null : password);
                _viewers.Add(viewer);
                _viewerImages[viewer] = images;
                viewer.Show();
                if (ClipboardSync.Read() is { } text) client.SendClipboard(text);
                else _ = SendCurrentImage(images);
            }
            else if (state == ViewerState.Failed)
            {
                opened = true;
                viewer.Dispose();
                if (client.WrongPassword && fallback != null) { Connect(address, fallback, null); return; }
                _connectButton.Enabled = true;
                if (client.WrongPassword && !_devicePassword.Visible)
                {
                    AskPassword(true);
                    _devicePassword.Focus();
                    message = "Máy kia đang chạy bản cũ. Nhập mật khẩu của máy đó, hoặc cập nhật để khỏi cần mật khẩu.";
                }
                ShowConnectStatus(message, Theme.Danger);
            }
        });
        client.ClipboardReceived += text => { images.Cancel(); OnUi(() => _clipboard.Set(text)); };
        viewer.FormClosed += (_, _) =>
        {
            _viewers.Remove(viewer);
            _viewerImages.Remove(viewer);
            if (_viewers.Count == 0) ShowConnectStatus("", Theme.Muted);
        };
        client.Start();
    }

    private static async Task SendCurrentImage(ImageChannel images)
    {
        if (await ClipboardSync.ReadImage() is { } png) images.Send(png);
    }

    private void ShowConnectStatus(string text, Color color) => (_connectStatus.Text, _connectStatus.ForeColor) = (text, color);

    // ---- Cửa sổ và khay hệ thống ----

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    public void ShowWindowFromOtherInstance() => OnUi(ShowWindow);

    protected override void SetVisibleCore(bool value)
    {
        if (_startHidden)
        {
            _startHidden = false;
            value = false;
        }
        base.SetVisibleCore(value);
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && (_host != null || _serviceMode || _viewers.Count > 0))
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(4000, "NDV Remote vẫn đang chạy", "Bấm chuột phải vào biểu tượng ở khay hệ thống để thoát hẳn.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        foreach (var v in _viewers.ToArray()) v.CloseWithoutAsking();
        _serviceTimer.Dispose();
        _relay?.Dispose();
        _host?.Dispose();
        _peer.Dispose();
        _chat.Dispose();
        _settings.Save();
        _tray.Visible = false;
        _tray.Dispose();
        _clipboard.Dispose();
        base.OnFormClosed(e);
    }
}

