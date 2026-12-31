using System.IO;
using System.Windows;
using TurboCache.Core;
using WinForms = System.Windows.Forms;

namespace TurboCache;

public partial class TaskEditorDialog : Window
{
    public CacheTaskConfig ResultConfig { get; private set; }
    private readonly List<DetectedDriveInfo> _drives;
    private readonly bool _isEdit;

    private sealed class ChunkChoice
    {
        public int SizeKB { get; init; }
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    public TaskEditorDialog(CacheTaskConfig? existing, IEnumerable<string> usedMountDrives)
    {
        InitializeComponent();

        _isEdit = existing != null;
        ResultConfig = existing?.Clone() ?? CreateSmartDefaultConfig(usedMountDrives);
        HeaderTitle.Text = _isEdit ? "Chỉnh sửa Cache Task" : "Tạo Cache Task Mới";

        _drives = FormatHelper.GetAvailableDrives();
        CmbSourceDrives.ItemsSource = _drives;
        CmbSourceDrives.DisplayMemberPath = nameof(DetectedDriveInfo.DisplayText);

        // Mount drive letters
        var free = FormatHelper.GetFreeDriveLetters(usedMountDrives);
        string currentMount = ResultConfig.NormalizedMountDrive();
        if (!free.Contains(currentMount, StringComparer.OrdinalIgnoreCase))
            free.Insert(0, currentMount);
        CmbMountDrive.ItemsSource = free;
        CmbMountDrive.SelectedItem = free.FirstOrDefault(x => x.Equals(currentMount, StringComparison.OrdinalIgnoreCase)) ?? free.FirstOrDefault();

        // Chunk choices
        var chunks = new List<ChunkChoice>
        {
            new() { SizeKB = 256, Label = "256 KB (Tốt cho nhiều file nhỏ)" },
            new() { SizeKB = 512, Label = "512 KB (Khuyên dùng — UE5 / WoT)" },
            new() { SizeKB = 1024, Label = "1024 KB (Đọc tuần tự file lớn)" }
        };
        CmbChunkSize.ItemsSource = chunks;
        CmbChunkSize.SelectedItem = chunks.FirstOrDefault(c => c.SizeKB == ResultConfig.ChunkSizeKB) ?? chunks[1];

        TxtName.Text = ResultConfig.Name;
        TxtSourcePath.Text = ResultConfig.SourcePath;
        TxtVolumeLabel.Text = ResultConfig.VolumeLabel;
        TxtL2Dir.Text = ResultConfig.L2CacheDirectory;

        SldL2GB.Value = Math.Clamp(ResultConfig.L2SizeGB, SldL2GB.Minimum, SldL2GB.Maximum);
        SldL1MB.Value = Math.Clamp(ResultConfig.L1SizeMB, SldL1MB.Minimum, SldL1MB.Maximum);
        ChkAutoStart.IsChecked = ResultConfig.AutoStart;

        UpdateL2Labels();
        UpdateL1Labels();
        UpdateNvmeFreeHint();
    }

    private static CacheTaskConfig CreateSmartDefaultConfig(IEnumerable<string> usedMounts)
    {
        var drives = FormatHelper.GetAvailableDrives();
        var hdd = drives.FirstOrDefault(d => !d.IsSystemDrive) ?? drives.FirstOrDefault();
        var nvme = drives.FirstOrDefault(d => d.IsSystemDrive) ?? drives.FirstOrDefault();
        var free = FormatHelper.GetFreeDriveLetters(usedMounts);
        string src = hdd?.RootPath ?? @"E:\";
        string letter = src.Length > 0 ? src[..1].ToUpperInvariant() : "E";
        string id = Guid.NewGuid().ToString("N")[..6];

        return new CacheTaskConfig
        {
            Name = $"HDD Game Cache ({letter}:)",
            SourcePath = src,
            MountDrive = free.FirstOrDefault() ?? "Z:",
            VolumeLabel = $"GameCache ({letter})",
            L1SizeMB = 0,
            L2CacheDirectory = Path.Combine(nvme?.RootPath ?? @"C:\", "TurboCache", $"Cache_{letter}_{id}"),
            L2SizeGB = 40,
            ChunkSizeKB = 512,
            MinCacheFileSizeKB = 64,
            AutoStart = false
        };
    }

    private void CmbSourceDrives_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbSourceDrives.SelectedItem is DetectedDriveInfo info)
        {
            TxtSourcePath.Text = info.RootPath;
            string letter = info.RootPath[..1].ToUpperInvariant();
            if (!_isEdit)
            {
                TxtName.Text = $"HDD Game Cache ({letter}:)";
                TxtVolumeLabel.Text = $"GameCache ({letter})";
            }
        }
    }

    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Chọn ổ đĩa hoặc thư mục chứa game trên HDD",
            SelectedPath = Directory.Exists(TxtSourcePath.Text) ? TxtSourcePath.Text : ""
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            TxtSourcePath.Text = dlg.SelectedPath;
        }
    }

    private void BtnBrowseL2_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Chọn thư mục lưu file bộ đệm L2 trên ổ NVMe",
            SelectedPath = Directory.Exists(TxtL2Dir.Text) ? TxtL2Dir.Text : @"C:\"
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            TxtL2Dir.Text = dlg.SelectedPath;
        }
    }

    private void SldL2GB_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateL2Labels();
    private void SldL1MB_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateL1Labels();
    private void TxtL2Dir_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateNvmeFreeHint();

    private void UpdateL2Labels()
    {
        if (LblL2SizeValue != null)
            LblL2SizeValue.Text = $"{(int)SldL2GB.Value} GB";
    }

    private void UpdateL1Labels()
    {
        if (LblL1SizeValue == null) return;
        int mb = (int)SldL1MB.Value;
        LblL1SizeValue.Text = mb == 0 ? "0 MB (Tắt — khuyên dùng)" : $"{mb} MB ({mb / 1024.0:0.##} GB)";
    }

    private void UpdateNvmeFreeHint()
    {
        if (LblNvmeFreeHint == null) return;
        try
        {
            string? root = Path.GetPathRoot(TxtL2Dir.Text.Trim());
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                {
                    double freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    LblNvmeFreeHint.Text = $"Ổ đích {root} hiện còn trống {freeGb:0.1} GB.";
                    SldL2GB.Maximum = Math.Clamp(Math.Floor(freeGb * 0.85), 10, 200);
                    return;
                }
            }
        }
        catch { }
        LblNvmeFreeHint.Text = "Nhập đường dẫn hợp lệ trên ổ NVMe (ví dụ: C:\\TurboCache\\GameE).";
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtName.Text.Trim();
        string src = TxtSourcePath.Text.Trim();
        string l2 = TxtL2Dir.Text.Trim();
        string? mount = CmbMountDrive.SelectedItem as string;

        if (string.IsNullOrWhiteSpace(name))
        {
            System.Windows.MessageBox.Show("Vui lòng nhập tên tác vụ.", "Thiếu thông tin", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(src) || !Directory.Exists(src))
        {
            System.Windows.MessageBox.Show($"Không tìm thấy ổ/thư mục nguồn:\n{src}", "Đường dẫn không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(mount))
        {
            System.Windows.MessageBox.Show("Vui lòng chọn chữ ổ đĩa ảo.", "Thiếu thông tin", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(l2))
        {
            System.Windows.MessageBox.Show("Vui lòng chọn thư mục lưu L2 NVMe Cache.", "Thiếu thông tin", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Prevent pointing L2 cache directory inside the mounted drive or inside the source HDD!
        string fullSrc = Path.GetFullPath(src).TrimEnd('\\') + "\\";
        string fullL2 = Path.GetFullPath(l2).TrimEnd('\\') + "\\";
        if (fullL2.StartsWith(fullSrc, StringComparison.OrdinalIgnoreCase))
        {
            System.Windows.MessageBox.Show(
                "Thư mục L2 NVMe Cache không được nằm bên trong ổ HDD nguồn!",
                "Cấu hình không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultConfig.Name = name;
        ResultConfig.SourcePath = src;
        ResultConfig.MountDrive = mount;
        ResultConfig.VolumeLabel = string.IsNullOrWhiteSpace(TxtVolumeLabel.Text) ? "TurboCache" : TxtVolumeLabel.Text.Trim();
        ResultConfig.L2CacheDirectory = l2;
        ResultConfig.L2SizeGB = (int)SldL2GB.Value;
        ResultConfig.L1SizeMB = (int)SldL1MB.Value;
        ResultConfig.ChunkSizeKB = (CmbChunkSize.SelectedItem as ChunkChoice)?.SizeKB ?? 512;
        ResultConfig.AutoStart = ChkAutoStart.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
