using System.ComponentModel;
using NdvRemote.App;

namespace NdvRemote.Service;

/// <summary>Hỏi lại trước khi cài chế độ hệ thống trên máy do công ty hoặc trường học quản lý. Máy cá nhân thì cài thẳng, không qua đây.</summary>
internal sealed class SetupForm : Form
{
    private readonly CheckBox _allowed = new() { AutoSize = true, Text = "IT của tổ chức đã cho phép cài", Margin = new Padding(0, 0, 0, 10) };
    private readonly Label _status = Theme.Label("", Theme.Muted);
    private readonly Button _ok = Theme.Button("Cài đặt", primary: true);

    public SetupForm()
    {
        Text = "Cài chế độ hệ thống";
        Icon = AppIcon.Load();
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(20, 16, 20, 16), ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 440));

        void Text2(string text, Color? color = null)
        {
            var label = Theme.Label(text, color);
            label.MaximumSize = new Size(440, 0);
            label.Margin = new Padding(0, 0, 0, 12);
            layout.Controls.Add(label);
        }
        Text2("Sau khi cài, các máy cùng tài khoản Tailscale của bạn thấy và bấm được cả hộp thoại xin quyền admin (UAC) và màn hình khóa. NDV Remote cũng tự chạy cùng Windows, kể cả khi chưa đăng nhập.");
        Text2("Máy này đang do công ty hoặc trường học quản lý.", Theme.Danger);
        layout.Controls.Add(_allowed);

        _ok.Click += async (_, _) => await Apply();
        var cancel = Theme.Button("Đóng");
        cancel.Click += (_, _) => Close();
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        row.Controls.AddRange([_ok, cancel]);
        layout.Controls.Add(row);
        _status.MaximumSize = new Size(440, 0);
        layout.Controls.Add(_status);
        Controls.Add(layout);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _allowed.CheckedChanged += (_, _) => _ok.Enabled = _allowed.Checked;
        _ok.Enabled = false;
        CancelButton = cancel;
    }

    private async Task Apply()
    {
        _ok.Enabled = false;
        (_status.Text, _status.ForeColor) = ("Đang cài...", Theme.Muted);
        try
        {
            await Task.Run(Installer.Install);
            Close();
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or System.ServiceProcess.TimeoutException or System.Security.SecurityException)
        {
            (_status.Text, _status.ForeColor) = ("Không cài được: " + e.Message, Theme.Danger);
            _ok.Enabled = _allowed.Checked;
        }
    }
}
