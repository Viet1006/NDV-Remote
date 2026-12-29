using System.Diagnostics;
using NdvRemote.Net;

namespace NdvRemote.App;

/// <summary>Cửa sổ nhỏ để nhắn tin và chuyển file, dùng chung cho cả máy điều khiển và máy bị điều khiển.</summary>
internal sealed class ChatForm : Form
{
    private readonly PeerChannel _channel;
    private readonly Label _status = Theme.Label("", Theme.Muted);
    private readonly FlowLayoutPanel _list = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Page, Padding = new Padding(10, 8, 10, 8),
    };
    private readonly TextBox _input = new()
    {
        Dock = DockStyle.Fill, Multiline = true, MaxLength = PeerChannel.MaxChatChars, PlaceholderText = "Nhập tin nhắn, Enter để gửi", Margin = new Padding(0, 0, 8, 0),
    };
    private readonly Button _sendButton = Theme.Button("Gửi", primary: true);
    private readonly Button _sendFile = Theme.Button("Gửi file");
    private readonly Button _getFile = Theme.Button("Lấy file từ máy kia");
    private readonly Dictionary<Transfer, TransferRow> _rows = [];
    private readonly bool _isViewer;
    private bool _activateOnShow = true;

    public ChatForm(PeerChannel channel, bool isViewer)
    {
        (_channel, _isViewer) = (channel, isViewer);
        Text = "Chat và file";
        Icon = AppIcon.Load();
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.White;
        ForeColor = Theme.Ink;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(360, 500);
        MinimumSize = new Size(320, 320);
        ShowInTaskbar = !isViewer;
        MaximizeBox = false;
        MinimizeBox = !isViewer;
        AllowDrop = true;

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(10), BackColor = Color.White };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        var files = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8) };
        files.Controls.Add(_sendFile);
        if (isViewer) files.Controls.Add(_getFile);
        bottom.Controls.Add(files, 0, 0);
        bottom.SetColumnSpan(files, 2);
        bottom.Controls.Add(_input, 0, 1);
        _sendButton.Margin = Padding.Empty;
        _sendButton.Dock = DockStyle.Fill;
        bottom.Controls.Add(_sendButton, 1, 1);
        _status.Dock = DockStyle.Top;
        _status.Padding = new Padding(10, 8, 10, 8);
        Controls.Add(_list);
        Controls.Add(bottom);
        Controls.Add(_status);

        _sendButton.Click += (_, _) => SendChat();
        _input.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Shift) return;
            e.SuppressKeyPress = true;
            SendChat();
        };
        _sendFile.Click += (_, _) => ShowMenu(_sendFile, folder => { var paths = Pick(this, folder); if (paths.Length > 0) _channel.SendFiles(paths); });
        _getFile.Click += (_, _) => ShowMenu(_getFile, folder =>
        {
            _channel.RequestFiles(folder);
            AddNote("Hộp chọn đã mở trên màn hình máy kia. Chọn xong, file sẽ tự gửi về Downloads của máy này.");
        });
        EnableDrop(this);
        _list.Layout += (_, _) => FitWidths();

        _ = Handle;
        channel.ReadyChanged += () => OnUi(UpdateStatus);
        channel.ChatReceived += text => OnUi(() => { AddMessage(text, mine: false); Received?.Invoke(text); });
        channel.TransferChanged += t => OnUi(() => ShowTransfer(t));
        UpdateStatus();
    }

    /// <summary>Có tin nhắn mới (chạy trên luồng giao diện).</summary>
    public event Action<string>? Received;
    public event Action<Transfer>? TransferAdded;
    public event Action<Transfer>? TransferFinished;

    protected override bool ShowWithoutActivation => !_activateOnShow;

    /// <param name="activate">false khi tự bật lên do có tin mới, để không cướp bàn phím của người đang gõ.</param>
    public void Open(Form? owner, bool activate)
    {
        if (!Visible)
        {
            var area = owner?.Bounds ?? Screen.PrimaryScreen!.WorkingArea;
            var screen = Screen.FromRectangle(area).WorkingArea;
            Location = new Point(Math.Clamp(area.Right - Width - 24, screen.Left, Math.Max(screen.Left, screen.Right - Width)),
                Math.Clamp(area.Bottom - Height - 24, screen.Top, Math.Max(screen.Top, screen.Bottom - Height)));
            _activateOnShow = activate;
            if (owner != null) Show(owner); else Show();
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (activate) { Activate(); _input.Focus(); }
        else if (owner == null) { TopMost = true; TopMost = false; } // đưa lên trên mà không lấy focus
    }

    /// <summary>Cho phép kéo thả file từ Explorer vào một vùng để gửi.</summary>
    public void EnableDrop(Control target)
    {
        target.AllowDrop = true;
        target.DragEnter += (_, e) => e.Effect = _channel.PeerReady == true && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        target.DragDrop += (_, e) =>
        {
            // Trả lời Explorer ngay rồi mới xử lý, nếu không nó đứng chờ.
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths) BeginInvoke(() => _channel.SendFiles(paths));
        };
    }

    public static string[] Pick(IWin32Window owner, bool folder)
    {
        if (folder)
        {
            using var folders = new FolderBrowserDialog { Description = "Chọn thư mục để gửi", UseDescriptionForTitle = true, Multiselect = true };
            return folders.ShowDialog(owner) == DialogResult.OK ? folders.SelectedPaths : [];
        }
        using var files = new OpenFileDialog { Title = "Chọn file để gửi", Multiselect = true, DereferenceLinks = false };
        return files.ShowDialog(owner) == DialogResult.OK ? files.FileNames : [];
    }

    private static void ShowMenu(Button button, Action<bool> action)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Chọn file...", null, (_, _) => action(false));
        menu.Items.Add("Chọn thư mục...", null, (_, _) => action(true));
        menu.Closed += (_, _) => button.BeginInvoke(menu.Dispose);
        menu.Show(button, new Point(0, button.Height));
    }

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (!IsDisposed) action(); }); }
        catch (InvalidOperationException) { }
    }

    private void UpdateStatus()
    {
        bool ready = _channel.PeerReady == true;
        _status.Text = (_channel.Connected, _channel.PeerReady) switch
        {
            (false, _) => "Chưa có máy nào kết nối.",
            (_, true) => "Kéo thả file vào đây để gửi. File nhận được nằm trong Downloads.",
            (_, false) => "NDV Remote trên máy kia chưa mở, hoặc chưa ai đăng nhập Windows ở đó.",
            _ => "Máy kia đang dùng bản cũ. Cập nhật lên 0.4.0 để chat và gửi file.",
        };
        _status.ForeColor = ready ? Theme.Muted : Theme.Danger;
        _status.MaximumSize = new Size(ClientSize.Width, 0);
        _sendButton.Enabled = _sendFile.Enabled = _getFile.Enabled = ready;
    }

    private void SendChat()
    {
        var text = _input.Text.Trim();
        if (text.Length == 0 || !_channel.SendChat(text)) return;
        AddMessage(text, mine: true);
        _input.Clear();
    }

    private void AddMessage(string text, bool mine)
    {
        var bubble = new Label
        {
            Text = text, AutoSize = true, UseMnemonic = false, Padding = new Padding(8, 6, 8, 6), Tag = mine,
            BackColor = mine ? Theme.Accent : Color.White, ForeColor = mine ? Color.White : Theme.Ink,
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Copy", null, (_, _) => { try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { } });
        bubble.ContextMenuStrip = menu;
        bubble.Disposed += (_, _) => menu.Dispose();
        Add(bubble);
    }

    private void AddNote(string text) => Add(new Label { Text = text, AutoSize = true, UseMnemonic = false, ForeColor = Theme.Muted });

    private void ShowTransfer(Transfer t)
    {
        if (!_rows.TryGetValue(t, out var row))
        {
            _rows[t] = row = new TransferRow(t, _channel);
            Add(row);
            TransferAdded?.Invoke(t);
        }
        bool finished = row.IsFinished;
        int height = row.Height;
        row.Update(t);
        if (row.Height > height && _list.Controls[^1] == row) _list.ScrollControlIntoView(row);
        if (!finished && row.IsFinished) TransferFinished?.Invoke(t);
    }

    private void Add(Control control)
    {
        if (_list.Controls.Count >= 500)
        {
            // Bỏ mục cũ nhất, trừ lượt chuyển còn đang chạy.
            var old = _list.Controls.Cast<Control>().First(c => c is not TransferRow { IsFinished: false });
            if (old is TransferRow r) _rows.Remove(r.Transfer);
            old.Dispose();
        }
        _list.Controls.Add(control);
        FitWidths();
        _list.ScrollControlIntoView(control);
    }

    private void FitWidths()
    {
        int width = _list.ClientSize.Width - _list.Padding.Horizontal - (_list.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth);
        if (width < 100) return;
        foreach (Control c in _list.Controls)
        {
            if (c is TransferRow) { if (c.Width != width) c.Width = width; continue; }
            var max = new Size(c.Tag is bool ? width * 85 / 100 : width, 0);
            if (c.MaximumSize != max) c.MaximumSize = max;
            // Tin của mình nằm bên phải.
            var margin = new Padding(c.Tag is true ? Math.Max(0, width - c.PreferredSize.Width) : 0, 0, 0, 8);
            if (c.Margin != margin) c.Margin = margin;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            Owner?.Activate();
            return;
        }
        base.OnFormClosing(e);
    }

    /// <summary>Một dòng chuyển file: tên, tiến độ và các nút.</summary>
    private sealed class TransferRow : Panel
    {
        private readonly Label _name = new() { AutoEllipsis = true, UseMnemonic = false, Font = new Font("Segoe UI Semibold", 9.75f) };
        private readonly Label _detail = new() { AutoSize = true, UseMnemonic = false, ForeColor = Theme.Muted };
        private readonly LinkLabel _first = MakeLink(), _second = MakeLink();
        private readonly PeerChannel _channel;
        private double _progress;

        public TransferRow(Transfer t, PeerChannel channel)
        {
            (Transfer, _channel) = (t, channel);
            BackColor = Color.White;
            Margin = new Padding(0, 0, 0, 8);
            DoubleBuffered = true;
            Controls.AddRange([_name, _detail, _first, _second]);
            _first.LinkClicked += (_, _) =>
            {
                if (Transfer.State == TransferState.Offered && Transfer.Incoming) _channel.Accept(Transfer);
                else if (Transfer.SavedPath is { } path) Reveal(path);
                else _channel.Cancel(Transfer);
            };
            _second.LinkClicked += (_, _) => _channel.Cancel(Transfer);
        }

        public Transfer Transfer { get; }
        public bool IsFinished { get; private set; }

        private static LinkLabel MakeLink() => new() { AutoSize = true, LinkColor = Theme.Accent, ActiveLinkColor = Theme.Ink, LinkBehavior = LinkBehavior.HoverUnderline };

        private static void Reveal(string path)
        {
            // Chỉ mở thư mục và chọn sẵn file, không tự chạy file nhận được.
            if (Path.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
            else if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = false });
        }

        public void Update(Transfer t)
        {
            var state = t.State;
            IsFinished = t.IsFinished;
            _progress = state == TransferState.Done ? 1 : t.Total > 0 ? Math.Clamp((double)t.Done / t.Total, 0, 1) : 0;
            _name.Text = (t.Incoming ? "Nhận: " : "Gửi: ") + t.Name;
            var size = FileNames.FormatSize(t.Total);
            _detail.Text = state switch
            {
                TransferState.Preparing => "Đang chuẩn bị...",
                TransferState.Offered => t.Incoming ? $"Máy kia muốn gửi {(t.IsFolder ? "thư mục" : "file")} này, {size}" : $"{size}, chờ máy kia đồng ý",
                TransferState.Queued => $"{size}, đang chờ tới lượt",
                TransferState.Active => $"{_progress:0%} của {size}" + (t.BytesPerSecond > 0 ? $", {FileNames.FormatSize((long)t.BytesPerSecond)}/s" + Remaining(t) : ""),
                TransferState.Finishing => "Đang lưu trên máy kia...",
                TransferState.Done => t.Incoming ? $"Đã lưu vào Downloads, {size}" : $"Đã gửi, {size}",
                TransferState.Cancelled => t.Error ?? "Đã hủy.",
                _ => t.Error ?? "Lỗi.",
            };
            _detail.ForeColor = state == TransferState.Failed ? Theme.Danger : Theme.Muted;
            bool ask = state == TransferState.Offered && t.Incoming;
            _first.Text = ask ? "Nhận" : t.SavedPath != null ? "Mở thư mục" : "Hủy";
            _first.Visible = !IsFinished || t.SavedPath != null;
            _second.Text = "Từ chối";
            _second.Visible = ask;
            PerformLayout();
            Invalidate();
        }

        private static string Remaining(Transfer t)
        {
            var seconds = (t.Total - t.Done) / t.BytesPerSecond;
            return seconds < 1 ? "" : seconds < 60 ? $", còn {seconds:0} giây" : seconds < 3600 ? $", còn {seconds / 60:0} phút" : $", còn {seconds / 3600:0.0} giờ";
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int pad = LogicalToDeviceUnits(8), line = _name.PreferredHeight;
            _name.SetBounds(pad, pad, Math.Max(10, Width - 2 * pad), line);
            _detail.MaximumSize = new Size(Math.Max(10, Width - 2 * pad), 0);
            _detail.Location = new Point(pad, _name.Bottom + pad / 4);
            int bottom = _detail.Bottom + pad;
            if (_first.Visible)
            {
                _first.Location = new Point(pad, bottom);
                _second.Location = new Point(_first.Right + pad, bottom);
                bottom = _first.Bottom + pad;
            }
            if (Height != bottom) Height = bottom;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (IsFinished) return;
            int pad = LogicalToDeviceUnits(8), thickness = LogicalToDeviceUnits(3), y = _detail.Bottom + thickness / 2;
            using var track = new SolidBrush(Theme.Line);
            using var fill = new SolidBrush(Theme.Accent);
            int width = Width - 2 * pad;
            e.Graphics.FillRectangle(track, pad, y, width, thickness);
            e.Graphics.FillRectangle(fill, pad, y, (int)(width * _progress), thickness);
        }
    }
}
