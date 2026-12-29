namespace NdvRemote.App;

/// <summary>Màu và kiểu nút dùng chung cho các cửa sổ.</summary>
internal static class Theme
{
    public static readonly Color Page = Color.FromArgb(243, 245, 246);
    public static readonly Color Ink = Color.FromArgb(24, 33, 38);
    public static readonly Color Muted = Color.FromArgb(92, 105, 112);
    public static readonly Color Accent = Color.FromArgb(15, 118, 110);
    public static readonly Color Danger = Color.FromArgb(185, 48, 40);
    public static readonly Color Line = Color.FromArgb(208, 214, 217);
    public static readonly Color Bar = Color.FromArgb(32, 39, 43);

    public static Button Button(string text, bool primary = false)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat,
            Padding = new Padding(10, 4, 10, 4), Margin = new Padding(0, 0, 8, 0), UseVisualStyleBackColor = false,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink, Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderColor = primary ? Accent : Line;
        if (primary)
            b.EnabledChanged += (_, _) => b.FlatAppearance.BorderColor = b.BackColor = b.Enabled ? Accent : Color.FromArgb(205, 212, 214);
        return b;
    }

    public static Label Label(string text, Color? color = null, Font? font = null) => new()
    {
        Text = text, AutoSize = true, ForeColor = color ?? Ink, Font = font, Margin = new Padding(0, 0, 0, 4),
    };
}
