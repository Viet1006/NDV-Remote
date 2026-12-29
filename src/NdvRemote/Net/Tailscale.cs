using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace NdvRemote.Net;

internal sealed record TailscalePeer(string Name, IPAddress Address, bool Online)
{
    public override string ToString() => $"{Name}  ({Address}){(Online ? "" : "  - đang tắt")}";
}

internal static class Tailscale
{
    public const string DownloadUrl = "https://tailscale.com/download/windows";

    /// <summary>Dải địa chỉ 100.64.0.0/10 mà Tailscale cấp cho các máy.</summary>
    public static bool IsTailnetAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64;
    }

    /// <summary>
    /// IP Tailscale của máy này, hoặc null. Phải kiểm tra cả tên card mạng vì vài nhà mạng
    /// cũng dùng dải 100.64.0.0/10 cho thuê bao.
    /// </summary>
    public static IPAddress? GetLocalAddress()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (!nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) &&
                !nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
                if (IsTailnetAddress(ip.Address)) return ip.Address;
        }
        return null;
    }

    private static string? FindCli()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(path) ? path : null;
    }

    public static bool IsInstalled => FindCli() != null;

    /// <summary>Kết quả của "tailscale status --json", null nếu không hỏi được.</summary>
    private static async Task<string?> GetStatusAsync()
    {
        if (FindCli() is not { } cli) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(cli, "status --json")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            })!;
            using var timeout = new CancellationTokenSource(5000);
            try { return await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                process.Kill();
                return null;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }

    public static async Task<IReadOnlyList<TailscalePeer>> GetPeersAsync()
    {
        try { return await GetStatusAsync() is { } json ? ParsePeers(json) : []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Tài khoản đang đăng nhập và các máy khác của tài khoản đó, null nếu không hỏi được Tailscale.</summary>
    public static TailnetInfo? GetInfo()
    {
        try { return GetStatusAsync().GetAwaiter().GetResult() is { } json ? ParseInfo(json) : null; }
        catch (JsonException) { return null; }
    }

    internal static TailnetInfo? ParseInfo(string json)
    {
        // Máy gắn tag thuộc về tổ chức chứ không thuộc về ai, nên không coi là máy của mình.
        static long? Owner(JsonElement node) =>
            node.TryGetProperty("Tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0 ||
            node.TryGetProperty("ShareeNode", out var sharee) && sharee.ValueKind == JsonValueKind.True ? null
            : node.TryGetProperty("UserID", out var user) && user.ValueKind == JsonValueKind.Number && user.TryGetInt64(out long id) && id > 0 ? id : null;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!doc.RootElement.TryGetProperty("Self", out var self) || self.ValueKind != JsonValueKind.Object || Owner(self) is not { } owner) return null;
        var devices = new List<IPAddress>();
        if (doc.RootElement.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
            foreach (var peer in peers.EnumerateObject())
            {
                if (Owner(peer.Value) != owner || !peer.Value.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != JsonValueKind.Array) continue;
                foreach (var ip in ips.EnumerateArray())
                    if (IPAddress.TryParse(ip.GetString(), out var address) && IsTailnetAddress(address)) devices.Add(address);
            }
        return new TailnetInfo(owner, devices);
    }

    internal static IReadOnlyList<TailscalePeer> ParsePeers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<TailscalePeer>();
        if (!doc.RootElement.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object) return result;
        foreach (var peer in peers.EnumerateObject())
        {
            var p = peer.Value;
            if (!p.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != JsonValueKind.Array) continue;
            var address = ips.EnumerateArray().Select(i => IPAddress.TryParse(i.GetString(), out var a) ? a : null)
                .FirstOrDefault(a => a != null && IsTailnetAddress(a));
            if (address == null) continue;
            string name = p.TryGetProperty("HostName", out var h) ? h.GetString() ?? "" : "";
            bool online = p.TryGetProperty("Online", out var o) && o.ValueKind == JsonValueKind.True;
            result.Add(new TailscalePeer(name.Length > 0 ? name : address.ToString(), address, online));
        }
        return [.. result.OrderByDescending(p => p.Online).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)];
    }
}
