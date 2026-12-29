using System.Net;

namespace NdvRemote.Net;

/// <summary>Tài khoản Tailscale của máy này và địa chỉ các máy khác đăng nhập cùng tài khoản đó.</summary>
internal sealed record TailnetInfo(long Owner, IReadOnlyList<IPAddress> Devices);

/// <summary>
/// Thay cho mật khẩu: chỉ nhận máy đăng nhập cùng tài khoản Tailscale với máy này. Địa chỉ do Tailscale xác thực
/// bằng khóa của từng máy nên không giả được. Máy được người khác chia sẻ hoặc gắn tag thì không tính.
/// </summary>
/// <param name="pinned">
/// Tài khoản ghi lại lúc cài chế độ hệ thống, null nếu chạy thường. Phải cố định, nếu không chương trình quyền thường
/// có thể đổi Tailscale sang tài khoản khác để điều khiển được UAC.
/// </param>
/// <param name="query">Hỏi Tailscale; trả về null nếu không hỏi được.</param>
internal sealed class OwnDevices(TailnetInfo? pinned, Func<TailnetInfo?> query)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(3);
    private readonly object _lock = new();
    private readonly TailnetInfo? _pinned = pinned;
    private TailnetInfo? _known = pinned;
    private DateTime _askedAt;
    private bool _answered;

    public event Action<string>? Log;
    /// <summary>Danh sách máy vừa đổi, để lưu lại dùng khi không hỏi được Tailscale.</summary>
    public event Action<TailnetInfo>? Updated;

    public bool Contains(IPAddress address)
    {
        lock (_lock)
        {
            // Nhiều kết nối dồn dập thì không mở tailscale.exe liên tục.
            if (DateTime.UtcNow - _askedAt > Fresh)
            {
                var info = query();
                _askedAt = DateTime.UtcNow;
                _answered = info != null;
                if (info == null) Log?.Invoke(_pinned != null ? "Không hỏi được Tailscale, dùng danh sách máy đã lưu." : "Không hỏi được Tailscale nên chưa nhận kết nối.");
                else if (_pinned != null && info.Owner != _pinned.Owner)
                {
                    Log?.Invoke("Tailscale đã đổi sang tài khoản khác với lúc cài nên không nhận kết nối.");
                    _known = null;
                }
                else
                {
                    bool changed = _known == null || !_known.Devices.ToHashSet().SetEquals(info.Devices);
                    _known = info;
                    if (changed) Updated?.Invoke(info);
                }
            }
            return (_answered || _pinned != null) && _known?.Devices.Contains(address) == true;
        }
    }
}
