using System.IO;
using System.Text.Json.Serialization;

namespace TurboCache.Core;

public sealed class CacheTaskConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "Game HDD Cache";

    /// <summary>
    /// Source drive or folder on the external HDD, e.g. "E:\" or "F:\Games".
    /// </summary>
    public string SourcePath { get; set; } = @"E:\";

    /// <summary>
    /// Virtual drive letter exposed by WinFsp, e.g. "Z:".
    /// </summary>
    public string MountDrive { get; set; } = "Z:";

    /// <summary>
    /// Volume label displayed in Windows Explorer.
    /// </summary>
    public string VolumeLabel { get; set; } = "TurboCache";

    /// <summary>
    /// Optional L1 RAM cache size in MB. Default 0 MB (recommended for 16 GB RAM gaming PCs).
    /// </summary>
    public int L1SizeMB { get; set; } = 0;

    /// <summary>
    /// Directory on the NVMe SSD where L2 cache files (nvme_cache.dat / nvme_cache.idx) are stored.
    /// </summary>
    public string L2CacheDirectory { get; set; } = @"C:\TurboCache\Default";

    /// <summary>
    /// Maximum L2 NVMe cache capacity in GB. Default 40 GB.
    /// </summary>
    public double L2SizeGB { get; set; } = 40.0;

    /// <summary>
    /// Chunk size in KB (256, 512, or 1024). Default 512 KB (optimal for UE5 .ucas & WoT .pkg).
    /// </summary>
    public int ChunkSizeKB { get; set; } = 512;

    /// <summary>
    /// Minimum file size in KB to store in L2 NVMe slots (avoids wasting 512 KB slots on tiny config files).
    /// </summary>
    public int MinCacheFileSizeKB { get; set; } = 64;

    /// <summary>
    /// Automatically mount this task when TurboCache opens.
    /// </summary>
    public bool AutoStart { get; set; } = false;

    [JsonIgnore]
    public int ChunkSizeBytes => Math.Clamp(ChunkSizeKB, 64, 4096) * 1024;

    [JsonIgnore]
    public long L1CapacityBytes => Math.Max(0L, (long)L1SizeMB) * 1024L * 1024L;

    [JsonIgnore]
    public long L2CapacityBytes => Math.Max(64L * 1024L * 1024L, (long)(L2SizeGB * 1024.0 * 1024.0 * 1024.0));

    [JsonIgnore]
    public long MinCacheFileSizeBytes => Math.Max(0L, (long)MinCacheFileSizeKB) * 1024L;

    public CacheTaskConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        SourcePath = SourcePath,
        MountDrive = MountDrive,
        VolumeLabel = VolumeLabel,
        L1SizeMB = L1SizeMB,
        L2CacheDirectory = L2CacheDirectory,
        L2SizeGB = L2SizeGB,
        ChunkSizeKB = ChunkSizeKB,
        MinCacheFileSizeKB = MinCacheFileSizeKB,
        AutoStart = AutoStart,
    };

    public string NormalizedMountDrive()
    {
        var trimmed = MountDrive.Trim().TrimEnd('\\');
        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        return "Z:";
    }

    public string NormalizedSourcePath()
    {
        var full = Path.GetFullPath(SourcePath.Trim());
        if (full.Length == 2 && full[1] == ':')
            return full + @"\";
        return full;
    }
}

public sealed class DetectedDriveInfo
{
    public string RootPath { get; init; } = "";
    public string Label { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public bool IsSystemDrive { get; init; }

    public string DisplayText
    {
        get
        {
            var tag = IsSystemDrive ? "NVMe / Hệ thống" : "Ổ dữ liệu / HDD";
            var lbl = string.IsNullOrWhiteSpace(Label) ? "Local Disk" : Label;
            return $"{RootPath}  [{lbl}] — Tổng {FormatHelper.Bytes(TotalBytes)} | Trống {FormatHelper.Bytes(FreeBytes)} ({tag})";
        }
    }
}

public static class FormatHelper
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        double v = bytes;
        if (v < 1024) return $"{v:0} B";
        v /= 1024;
        if (v < 1024) return $"{v:0.0} KB";
        v /= 1024;
        if (v < 1024) return $"{v:0.0} MB";
        v /= 1024;
        if (v < 1024) return $"{v:0.00} GB";
        v /= 1024;
        return $"{v:0.00} TB";
    }

    public static string Speed(double mbPerSec)
    {
        if (mbPerSec < 0.05) return "0.0 MB/s";
        if (mbPerSec >= 1000) return $"{mbPerSec / 1024.0:0.00} GB/s";
        return $"{mbPerSec:0.0} MB/s";
    }

    public static List<DetectedDriveInfo> GetAvailableDrives()
    {
        var list = new List<DetectedDriveInfo>();
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                list.Add(new DetectedDriveInfo
                {
                    RootPath = d.RootDirectory.FullName,
                    Label = d.VolumeLabel,
                    TotalBytes = d.TotalSize,
                    FreeBytes = d.AvailableFreeSpace,
                    IsSystemDrive = string.Equals(d.RootDirectory.FullName, sysRoot, StringComparison.OrdinalIgnoreCase)
                });
            }
            catch
            {
                // Ignore inaccessible drives
            }
        }
        return list;
    }

    public static List<string> GetFreeDriveLetters(IEnumerable<string>? exclude = null)
    {
        var used = new HashSet<char>(
            DriveInfo.GetDrives()
                .Where(d => d.Name.Length > 0)
                .Select(d => char.ToUpperInvariant(d.Name[0])));

        if (exclude != null)
        {
            foreach (var ex in exclude)
            {
                if (!string.IsNullOrWhiteSpace(ex) && char.IsLetter(ex[0]))
                    used.Add(char.ToUpperInvariant(ex[0]));
            }
        }

        // Prefer letters from Z down to G so virtual drives stand out clearly
        var result = new List<string>();
        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!used.Contains(c))
                result.Add($"{c}:");
        }
        return result;
    }
}
