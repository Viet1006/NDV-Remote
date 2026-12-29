using System.Runtime.InteropServices;

namespace NdvRemote.Net;

internal enum TransferState { Preparing, Offered, Queued, Active, Finishing, Done, Cancelled, Failed }

/// <param name="Size">-1 nếu là thư mục.</param>
internal sealed record TransferEntry(string Source, string Path, long Size, DateTime Modified);

/// <summary>Một file hoặc một thư mục đang gửi/nhận. Chỉ PeerChannel được sửa.</summary>
internal sealed class Transfer
{
    public required int Id { get; init; }
    public required bool Incoming { get; init; }
    public required string Name { get; init; }
    public bool IsFolder { get; set; }
    public long Total { get; set; }
    public long Done { get; set; }
    public TransferState State { get; set; }
    public string? Error { get; set; }
    public string? SavedPath { get; set; }
    public double BytesPerSecond { get; set; }
    public bool IsFinished => State is TransferState.Done or TransferState.Cancelled or TransferState.Failed;

    // Phía gửi
    public List<TransferEntry> Entries { get; } = [];
    // Phía nhận
    public string? PartPath { get; set; }
    public FileStream? Current { get; set; }
    public long CurrentLeft { get; set; }
    public DateTime CurrentModified { get; set; }
    public long Credits { get; set; }
    // Đo tốc độ và giãn nhịp báo giao diện
    public long RateAt { get; set; }
    public long RateBytes { get; set; }
    public long NotifiedAt { get; set; }
}

internal static partial class FileNames
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    /// <summary>Tên do máy kia gửi sang: chỉ giữ lại một tên file hợp lệ, không để nó trỏ ra ngoài thư mục nhận.</summary>
    public static string Safe(string name)
    {
        var clean = new string([.. name.Take(200).Select(c => Invalid.Contains(c) ? '_' : c)]).Trim().TrimEnd('.', ' ');
        if (clean.Length == 0) return "_";
        var stem = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        bool reserved = stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && (char.IsAsciiDigit(stem[3]) || "¹²³".Contains(stem[3])));
        return reserved ? "_" + clean : clean;
    }

    public static string SafeRelative(string path) => Path.Combine([.. path.Split('/', '\\').Select(Safe)]);

    /// <summary>Đường dẫn chưa ai dùng: "a.txt", "a (1).txt", "a (2).txt"...</summary>
    public static string Unique(string directory, string name, bool isFolder = false)
    {
        var path = Path.Combine(directory, name);
        var extension = isFolder ? "" : Path.GetExtension(name);
        var stem = name[..^extension.Length];
        for (int i = 1; Path.Exists(path); i++) path = Path.Combine(directory, $"{stem} ({i}){extension}");
        return path;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.0} MB",
        _ => $"{bytes / 1073741824.0:0.00} GB",
    };

    /// <summary>Thư mục Downloads của người dùng, kể cả khi họ đã chuyển nó sang ổ khác.</summary>
    public static string Downloads
    {
        get
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var p) == 0)
            {
                var path = Marshal.PtrToStringUni(p)!;
                Marshal.FreeCoTaskMem(p);
                return path;
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
}
