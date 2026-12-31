using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fsp;

namespace TurboCache.Core;

public enum TaskRunState
{
    Stopped,
    Running,
    Paused,
    Error
}

public sealed class CacheTaskRuntime : IDisposable
{
    public CacheTaskConfig Config { get; set; }
    public TaskRunState State { get; private set; } = TaskRunState.Stopped;
    public string StatusMessage { get; private set; } = "Đã dừng";

    public ChunkCacheEngine? Engine { get; private set; }
    private FileSystemHost? _host;
    private readonly object _lock = new();

    public CacheTaskRuntime(CacheTaskConfig config)
    {
        Config = config;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (State == TaskRunState.Running || State == TaskRunState.Paused)
                return;

            string src = Config.NormalizedSourcePath();
            if (!Directory.Exists(src))
            {
                State = TaskRunState.Error;
                StatusMessage = $"Không tìm thấy ổ/thư mục nguồn: {src}";
                throw new DirectoryNotFoundException(StatusMessage);
            }

            string mount = Config.NormalizedMountDrive();
            if (Directory.Exists(mount + "\\"))
            {
                State = TaskRunState.Error;
                StatusMessage = $"Chữ ổ đĩa {mount} đang được sử dụng!";
                throw new IOException(StatusMessage);
            }

            try
            {
                WinFspLoader.EnsureLoaded();

                Engine = new ChunkCacheEngine(Config);
                var fs = new CachedFileSystem(src, Config.VolumeLabel, Engine);
                _host = new FileSystemHost(fs);

                // Mount with Synchronized = false for maximum parallel multi-threaded read throughput!
                int status = _host.Mount(mount, null, false, 0);
                if (status < 0)
                {
                    _host.Dispose();
                    _host = null;
                    Engine.Dispose();
                    Engine = null;
                    State = TaskRunState.Error;
                    StatusMessage = $"Không thể mount ổ {mount} (WinFsp NTSTATUS: 0x{status:X8})";
                    throw new IOException(StatusMessage);
                }

                State = TaskRunState.Running;
                StatusMessage = $"Đang chạy tại {mount}\\ → {src}";
            }
            catch
            {
                if (State != TaskRunState.Error)
                {
                    State = TaskRunState.Error;
                    StatusMessage = "Lỗi khi khởi động cache task";
                }
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_host != null)
            {
                try { _host.Unmount(); } catch { }
                try { _host.Dispose(); } catch { }
                _host = null;
            }

            if (Engine != null)
            {
                try { Engine.Dispose(); } catch { }
                Engine = null;
            }

            State = TaskRunState.Stopped;
            StatusMessage = "Đã dừng (đã lưu chỉ mục L2 NVMe)";
        }
    }

    public void TogglePause()
    {
        lock (_lock)
        {
            if (Engine == null) return;
            if (State == TaskRunState.Running)
            {
                Engine.IsPaused = true;
                State = TaskRunState.Paused;
                StatusMessage = $"Tạm dừng cache (đọc trực tiếp từ HDD) tại {Config.NormalizedMountDrive()}\\";
            }
            else if (State == TaskRunState.Paused)
            {
                Engine.IsPaused = false;
                State = TaskRunState.Running;
                StatusMessage = $"Đang chạy tại {Config.NormalizedMountDrive()}\\ → {Config.NormalizedSourcePath()}";
            }
        }
    }

    public void ClearCache()
    {
        lock (_lock)
        {
            if (Engine != null)
            {
                Engine.ClearCache();
            }
            else
            {
                // Stopped: delete cache container files directly
                try
                {
                    string dat = Path.Combine(Config.L2CacheDirectory, "nvme_cache.dat");
                    string idx = Path.Combine(Config.L2CacheDirectory, "nvme_cache.idx");
                    if (File.Exists(dat)) File.Delete(dat);
                    if (File.Exists(idx)) File.Delete(idx);
                }
                catch { }
            }
        }
    }

    public long GetPersistedL2DiskBytes()
    {
        try
        {
            string dat = Path.Combine(Config.L2CacheDirectory, "nvme_cache.dat");
            if (File.Exists(dat))
                return new System.IO.FileInfo(dat).Length;
        }
        catch { }
        return 0;
    }

    public void Dispose()
    {
        Stop();
    }
}

public static class WinFspLoader
{
    private static bool _loaded;
    private static readonly object _lock = new();

    public static bool IsWinFspInstalled()
    {
        return File.Exists(@"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll") ||
               File.Exists(@"C:\Program Files\WinFsp\bin\winfsp-x64.dll");
    }

    public static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_lock)
        {
            if (_loaded) return;

            string[] candidates =
            [
                @"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll",
                @"C:\Program Files\WinFsp\bin\winfsp-x64.dll",
                "winfsp-x64.dll"
            ];

            foreach (var path in candidates)
            {
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out _))
                {
                    _loaded = true;
                    return;
                }
            }

            if (NativeLibrary.TryLoad("winfsp-x64.dll", out _))
            {
                _loaded = true;
                return;
            }

            throw new DllNotFoundException(
                "Không tìm thấy WinFsp (winfsp-x64.dll). Vui lòng cài đặt WinFsp từ https://winfsp.dev");
        }
    }
}

public sealed class CacheTaskManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _configPath;
    public List<CacheTaskRuntime> Tasks { get; } = new();

    public CacheTaskManager()
    {
        string appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TurboCache");
        Directory.CreateDirectory(appData);
        _configPath = Path.Combine(appData, "tasks.json");
        Load();
    }

    public void Load()
    {
        Tasks.Clear();
        if (!File.Exists(_configPath))
        {
            CreateDefaultSuggestedTaskIfNeeded();
            return;
        }

        try
        {
            string json = File.ReadAllText(_configPath);
            var configs = JsonSerializer.Deserialize<List<CacheTaskConfig>>(json, JsonOptions);
            if (configs != null)
            {
                foreach (var c in configs)
                    Tasks.Add(new CacheTaskRuntime(c));
            }
        }
        catch
        {
            // Ignore malformed file
        }
    }

    private void CreateDefaultSuggestedTaskIfNeeded()
    {
        // Auto-suggest a ready-to-run task for the first detected non-system (HDD) drive if present
        var drives = FormatHelper.GetAvailableDrives();
        var hdd = drives.FirstOrDefault(d => !d.IsSystemDrive && d.TotalBytes >= 50L * 1024 * 1024 * 1024);
        var nvme = drives.FirstOrDefault(d => d.IsSystemDrive) ?? drives.FirstOrDefault();
        var freeLetters = FormatHelper.GetFreeDriveLetters();

        if (hdd != null && nvme != null && freeLetters.Count > 0)
        {
            string driveLetter = hdd.RootPath[..1].ToUpperInvariant();
            double suggestedGb = Math.Clamp(Math.Floor(nvme.FreeBytes / (1024.0 * 1024 * 1024) * 0.25), 10, 40);
            var cfg = new CacheTaskConfig
            {
                Name = $"HDD Game Cache ({driveLetter}:)",
                SourcePath = hdd.RootPath,
                MountDrive = freeLetters[0],
                VolumeLabel = $"GameCache ({driveLetter})",
                L1SizeMB = 0, // Optimal for 16 GB RAM
                L2CacheDirectory = Path.Combine(nvme.RootPath, "TurboCache", $"Disk_{driveLetter}"),
                L2SizeGB = suggestedGb,
                ChunkSizeKB = 512,
                MinCacheFileSizeKB = 64,
                AutoStart = false
            };
            Tasks.Add(new CacheTaskRuntime(cfg));
            Save();
        }
    }

    public void Save()
    {
        try
        {
            var configs = Tasks.Select(t => t.Config).ToList();
            string json = JsonSerializer.Serialize(configs, JsonOptions);
            File.WriteAllText(_configPath, json);
        }
        catch { }
    }

    public CacheTaskRuntime AddTask(CacheTaskConfig config)
    {
        var rt = new CacheTaskRuntime(config);
        Tasks.Add(rt);
        Save();
        return rt;
    }

    public void RemoveTask(CacheTaskRuntime runtime, bool deleteCacheFiles)
    {
        runtime.Stop();
        if (deleteCacheFiles)
            runtime.ClearCache();
        Tasks.Remove(runtime);
        Save();
    }

    public void StartAutoStartTasks()
    {
        foreach (var t in Tasks)
        {
            if (t.Config.AutoStart && t.State == TaskRunState.Stopped)
            {
                try { t.Start(); } catch { }
            }
        }
    }

    public void StopAll()
    {
        foreach (var t in Tasks)
        {
            try { t.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        StopAll();
    }
}
