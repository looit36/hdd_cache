# TurboCache — NVMe Game & Disk Accelerator

TurboCache là ứng dụng Windows (WPF / .NET 10) tăng tốc độ đọc dữ liệu từ ổ HDD bằng cơ chế **chunk caching 2 tầng (L1 RAM + L2 NVMe SSD)** thông qua ổ đĩa ảo **WinFsp**.

## Tính năng chính

- **Ổ đĩa ảo WinFsp**: Mount thư mục hoặc toàn bộ ổ HDD (ví dụ `E:\` hoặc `F:\Games`) sang một ổ đĩa ảo mới (ví dụ `Z:`), giúp game và ứng dụng truy cập trực tiếp qua lớp cache.
- **L2 NVMe Cache bền vững**: Lưu các chunk dữ liệu nóng vào `nvme_cache.dat` / `nvme_cache.idx` trên ổ NVMe (mặc định 40 GB), giữ nguyên cache giữa các lần khởi động lại.
- **L1 RAM Cache tùy chọn**: Có thể bật thêm đệm RAM (mặc định `0 MB` để tối ưu cho máy chơi game 16 GB RAM).
- **Tối ưu kích thước Chunk**: Hỗ trợ cấu hình chunk `256 KB`, `512 KB` (mặc định, tối ưu cho file `.ucas`, `.pkg`) hoặc `1024 KB`, cùng ngưỡng kích thước file tối thiểu để tránh lãng phí slot cache.
- **Quản lý nhiều task**: Tạo, chỉnh sửa, bật/tắt nhiều tác vụ cache độc lập, hỗ trợ tự động mount khi mở app (`AutoStart`).
- **Tự kiểm tra (`--selftest`)**: Tích hợp chế độ chạy kiểm thử nhanh qua dòng lệnh.

## Yêu cầu hệ thống

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (hỗ trợ `net10.0-windows`)
- [WinFsp](https://winfsp.dev/) đã cài đặt tại đường dẫn mặc định (`C:\Program Files (x86)\WinFsp\bin\winfsp-msil.dll`)

## Build & Chạy ứng dụng

```powershell
# Build bản Release
dotnet build -c Release

# Chạy ứng dụng
dotnet run -c Release

# Chạy self-test
.\bin\Release\net10.0-windows\TurboCache.exe --selftest
```

> Lưu ý: Ứng dụng yêu cầu quyền Administrator (khai báo trong `app.manifest`) để mount ổ đĩa ảo WinFsp.

## Cấu trúc thư mục

- `Core/CacheConfig.cs` — Cấu hình task cache và nhận diện ổ đĩa
- `Core/ChunkCacheEngine.cs` — Engine quản lý cache theo chunk (L1 RAM & L2 NVMe)
- `Core/CachedFileSystem.cs` — Triển khai filesystem trên WinFsp (`FileSystemBase`)
- `Core/CacheTaskManager.cs` — Quản lý vòng đời các task mount/unmount
- `Core/CacheStats.cs` — Thống kê hiệu năng và tỷ lệ cache hit/miss
- `Core/SelfTestRunner.cs` — Bộ kiểm thử tự động (`--selftest`)
- `MainWindow.xaml` / `TaskEditorDialog.xaml` — Giao diện quản lý WPF
