using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TurboCache.Core;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using WinForms = System.Windows.Forms;

namespace TurboCache;

public sealed class TaskItemViewModel : INotifyPropertyChanged
{
    public CacheTaskRuntime Runtime { get; }

    public TaskItemViewModel(CacheTaskRuntime runtime) => Runtime = runtime;

    public string Name => Runtime.Config.Name;
    public string RouteText => $"{Runtime.Config.NormalizedSourcePath()}  →  {Runtime.Config.NormalizedMountDrive()}\\";

    public string StatusBadgeText => Runtime.State switch
    {
        TaskRunState.Running => "● ĐANG CHẠY",
        TaskRunState.Paused => "⏸ TẠM DỪNG",
        TaskRunState.Error => "✖ LỖI",
        _ => "○ ĐÃ DỪNG"
    };

    public Brush StatusBadgeBg => Runtime.State switch
    {
        TaskRunState.Running => new SolidColorBrush(Color.FromRgb(6, 78, 59)),
        TaskRunState.Paused => new SolidColorBrush(Color.FromRgb(120, 53, 15)),
        TaskRunState.Error => new SolidColorBrush(Color.FromRgb(127, 29, 29)),
        _ => new SolidColorBrush(Color.FromRgb(30, 41, 59))
    };

    public Brush StatusBadgeFg => Runtime.State switch
    {
        TaskRunState.Running => new SolidColorBrush(Color.FromRgb(52, 211, 153)),
        TaskRunState.Paused => new SolidColorBrush(Color.FromRgb(251, 191, 36)),
        TaskRunState.Error => new SolidColorBrush(Color.FromRgb(248, 113, 113)),
        _ => new SolidColorBrush(Color.FromRgb(148, 163, 184))
    };

    public double L2UsagePercent
    {
        get
        {
            long used = Runtime.Engine?.L2UsedBytes ?? Runtime.GetPersistedL2DiskBytes();
            long cap = Runtime.Engine?.L2CapacityBytes ?? Runtime.Config.L2CapacityBytes;
            if (cap <= 0) return 0;
            return Math.Clamp(used * 100.0 / cap, 0, 100);
        }
    }

    public string L2UsageSummary
    {
        get
        {
            long used = Runtime.Engine?.L2UsedBytes ?? Runtime.GetPersistedL2DiskBytes();
            long cap = Runtime.Engine?.L2CapacityBytes ?? Runtime.Config.L2CapacityBytes;
            return $"L2: {FormatHelper.Bytes(used)} / {FormatHelper.Bytes(cap)}";
        }
    }

    public string HitRateSummary => Runtime.Engine != null
        ? $"Hit: {Runtime.Engine.Stats.HitRatePercent:0.0}%"
        : "Hit: —";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

public partial class MainWindow : Window
{
    private readonly CacheTaskManager _manager = new();
    private readonly ObservableCollection<TaskItemViewModel> _taskItems = new();
    private readonly DispatcherTimer _uiTimer;
    private WinForms.NotifyIcon? _trayIcon;
    private bool _forceExit;

    private static readonly SolidColorBrush BrushCyan = new(Color.FromRgb(34, 211, 238));
    private static readonly SolidColorBrush BrushCyanFill = new(Color.FromArgb(48, 34, 211, 238));
    private static readonly SolidColorBrush BrushAmber = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BrushAmberFill = new(Color.FromArgb(42, 245, 158, 11));
    private static readonly SolidColorBrush BrushGrid = new(Color.FromRgb(30, 41, 59));

    public MainWindow()
    {
        InitializeComponent();
        SetupTrayIcon();

        LstTasks.ItemsSource = _taskItems;
        ReloadTaskList();

        if (!WinFspLoader.IsWinFspInstalled())
        {
            LblWinFspStatus.Text = "WinFsp: CHƯA CÀI ĐẶT";
            LblWinFspStatus.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            LblStatusBar.Text = "Cảnh báo: Không tìm thấy WinFsp. Hãy cài WinFsp để gắn ổ ảo.";
        }
        else
        {
            _manager.StartAutoStartTasks();
        }

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        UpdateDashboard();
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "TurboCache — NVMe Game & HDD Cache",
            Icon = CreateLightningIcon(),
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Mở TurboCache", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Dừng tất cả & Thoát", null, (_, _) =>
        {
            _forceExit = true;
            Close();
        });
        _trayIcon.ContextMenuStrip = menu;
    }

    private static Icon CreateLightningIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.FromArgb(14, 116, 144));
            using var brush = new SolidBrush(System.Drawing.Color.FromArgb(34, 211, 238));
            g.FillPolygon(brush, [
                new System.Drawing.Point(18, 3),
                new System.Drawing.Point(8, 17),
                new System.Drawing.Point(15, 17),
                new System.Drawing.Point(12, 29),
                new System.Drawing.Point(24, 14),
                new System.Drawing.Point(17, 14)
            ]);
        }
        IntPtr hIcon = bmp.GetHicon();
        return System.Drawing.Icon.FromHandle(hIcon);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ReloadTaskList(string? selectId = null)
    {
        string? prevId = selectId ?? (LstTasks.SelectedItem as TaskItemViewModel)?.Runtime.Config.Id;
        _taskItems.Clear();
        foreach (var rt in _manager.Tasks)
            _taskItems.Add(new TaskItemViewModel(rt));

        LblTaskCount.Text = $"{_taskItems.Count} task";

        var match = _taskItems.FirstOrDefault(x => x.Runtime.Config.Id == prevId) ?? _taskItems.FirstOrDefault();
        if (match != null)
            LstTasks.SelectedItem = match;
    }

    private CacheTaskRuntime? SelectedRuntime => (LstTasks.SelectedItem as TaskItemViewModel)?.Runtime;

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        foreach (var item in _taskItems)
        {
            item.Runtime.Engine?.Stats.SampleBandwidth();
            item.Refresh();
        }
        UpdateDashboard();
    }

    private void LstTasks_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDashboard();
    }

    private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawChart();
    }

    private void UpdateDashboard()
    {
        var rt = SelectedRuntime;
        bool hasTask = rt != null;
        bool isRunning = rt?.State == TaskRunState.Running;
        bool isPaused = rt?.State == TaskRunState.Paused;
        bool isActive = isRunning || isPaused;

        BtnStart.IsEnabled = hasTask && !isActive;
        BtnStop.IsEnabled = hasTask && isActive;
        BtnPause.IsEnabled = hasTask && isActive;
        BtnPause.Content = isPaused ? "▶ Tiếp tục" : "⏸ Tạm dừng";
        BtnEdit.IsEnabled = hasTask && !isActive;
        BtnClearCache.IsEnabled = hasTask;
        BtnOpenDrive.IsEnabled = hasTask && isActive;
        BtnDeleteTask.IsEnabled = hasTask;

        if (rt == null)
        {
            KpiHitRate.Text = "—";
            KpiHitDetail.Text = "Chưa chọn tác vụ nào";
            KpiReadSpeed.Text = "0.0 MB/s";
            KpiSpeedBreakdown.Text = "Cache: 0.0 | HDD: 0.0 MB/s";
            KpiL2Used.Text = "0 / 0 GB";
            PbL2Usage.Value = 0;
            KpiL2Slots.Text = "Tạo Task mới để bắt đầu";
            KpiL1Used.Text = "0 MB";
            PbL1Usage.Value = 0;
            StatTotalRead.Text = StatL2Hit.Text = StatRamHit.Text = StatHddMiss.Text = StatTotalWrite.Text = "0 B";
            StatL2Written.Text = "0 B";
            StatEvictions.Text = "0";
            StatChunkSize.Text = "—";
            StatRoute.Text = "—";
            StatL2Path.Text = "—";
            DrawChart();
            return;
        }

        LblStatusBar.Text = rt.StatusMessage;
        StatChunkSize.Text = $"{rt.Config.ChunkSizeKB} KB";
        StatRoute.Text = $"{rt.Config.NormalizedSourcePath()} → {rt.Config.NormalizedMountDrive()}\\";
        StatL2Path.Text = rt.Config.L2CacheDirectory;

        var eng = rt.Engine;
        if (eng != null)
        {
            var s = eng.Stats;
            KpiHitRate.Text = $"{s.HitRatePercent:0.0}%";
            KpiHitRate.Foreground = s.HitRatePercent >= 60
                ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
                : (s.HitRatePercent >= 25
                    ? new SolidColorBrush(Color.FromRgb(34, 211, 238))
                    : new SolidColorBrush(Color.FromRgb(245, 158, 11)));
            KpiHitDetail.Text = $"{s.CacheHitRequests:N0} hit / {s.ReadRequests:N0} lượt đọc";

            KpiReadSpeed.Text = FormatHelper.Speed(s.CurrentTotalReadSpeedMBps);
            KpiSpeedBreakdown.Text = $"Cache: {FormatHelper.Speed(s.CurrentCacheSpeedMBps)} | HDD: {FormatHelper.Speed(s.CurrentHddSpeedMBps)}";

            KpiL2Used.Text = $"{FormatHelper.Bytes(eng.L2UsedBytes)} / {FormatHelper.Bytes(eng.L2CapacityBytes)}";
            PbL2Usage.Value = eng.L2CapacityBytes > 0 ? Math.Clamp(eng.L2UsedBytes * 100.0 / eng.L2CapacityBytes, 0, 100) : 0;
            KpiL2Slots.Text = $"{eng.L2UsedSlots:N0} / {eng.L2MaxSlots:N0} khối ({rt.Config.ChunkSizeKB} KB)";

            if (eng.L1MaxSlots <= 0)
            {
                KpiL1Used.Text = "0 MB (Tắt)";
                PbL1Usage.Value = 0;
                KpiL1Hint.Text = "Nhường toàn bộ RAM cho game";
            }
            else
            {
                KpiL1Used.Text = $"{FormatHelper.Bytes(eng.L1UsedBytes)} / {FormatHelper.Bytes(eng.L1CapacityBytes)}";
                PbL1Usage.Value = Math.Clamp(eng.L1UsedBytes * 100.0 / eng.L1CapacityBytes, 0, 100);
                KpiL1Hint.Text = $"{eng.L1UsedSlots:N0} / {eng.L1MaxSlots:N0} khối RAM";
            }

            StatTotalRead.Text = FormatHelper.Bytes(s.TotalReadBytes);
            StatL2Hit.Text = FormatHelper.Bytes(s.L2HitBytes);
            StatRamHit.Text = FormatHelper.Bytes(s.L1HitBytes + s.StagingHitBytes);
            StatHddMiss.Text = FormatHelper.Bytes(s.HddMissBytes);
            StatTotalWrite.Text = FormatHelper.Bytes(s.TotalWriteBytes);
            StatL2Written.Text = FormatHelper.Bytes(s.L2WrittenBytes);
            StatEvictions.Text = $"{s.EvictionCount:N0}";
        }
        else
        {
            long diskUsed = rt.GetPersistedL2DiskBytes();
            long cap = rt.Config.L2CapacityBytes;
            KpiHitRate.Text = "—";
            KpiHitRate.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            KpiHitDetail.Text = "Tác vụ đang dừng (Bấm ▶ Bắt đầu)";
            KpiReadSpeed.Text = "0.0 MB/s";
            KpiSpeedBreakdown.Text = "Cache: 0.0 | HDD: 0.0 MB/s";

            KpiL2Used.Text = $"{FormatHelper.Bytes(diskUsed)} / {FormatHelper.Bytes(cap)}";
            PbL2Usage.Value = cap > 0 ? Math.Clamp(diskUsed * 100.0 / cap, 0, 100) : 0;
            KpiL2Slots.Text = diskUsed > 0 ? "Dữ liệu L2 đã lưu sẵn trên NVMe" : "Chưa có dữ liệu đệm";

            KpiL1Used.Text = rt.Config.L1SizeMB == 0 ? "0 MB (Tắt)" : $"{rt.Config.L1SizeMB} MB";
            PbL1Usage.Value = 0;
            KpiL1Hint.Text = rt.Config.L1SizeMB == 0 ? "Tối ưu cho máy 16 GB RAM" : "Sẽ cấp phát khi chạy";

            StatTotalRead.Text = StatL2Hit.Text = StatRamHit.Text = StatHddMiss.Text = StatTotalWrite.Text = "0 B";
            StatL2Written.Text = "0 B";
            StatEvictions.Text = "0";
        }

        DrawChart();
    }

    private void DrawChart()
    {
        ChartCanvas.Children.Clear();
        double w = ChartCanvas.ActualWidth;
        double h = ChartCanvas.ActualHeight;
        if (w < 40 || h < 30) return;

        // Horizontal grid lines
        for (int i = 1; i <= 3; i++)
        {
            double y = h * i / 4.0;
            ChartCanvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = w,
                Y1 = y,
                Y2 = y,
                Stroke = BrushGrid,
                StrokeThickness = 1,
                StrokeDashArray = [3, 3]
            });
        }

        var eng = SelectedRuntime?.Engine;
        if (eng == null)
        {
            LblChartScale.Text = "Max: 100 MB/s";
            return;
        }

        var samples = eng.Stats.GetHistorySnapshot();
        double maxVal = 50.0;
        foreach (var s in samples)
        {
            if (s.CacheHitMBps > maxVal) maxVal = s.CacheHitMBps;
            if (s.HddMissMBps > maxVal) maxVal = s.HddMissMBps;
        }
        // Round scale cleanly up to nice step
        double scaleMax = Math.Ceiling(maxVal / 50.0) * 50.0;
        LblChartScale.Text = $"Max: {scaleMax:0} MB/s";

        DrawSeries(samples, s => s.HddMissMBps, scaleMax, w, h, BrushAmber, BrushAmberFill);
        DrawSeries(samples, s => s.CacheHitMBps, scaleMax, w, h, BrushCyan, BrushCyanFill);
    }

    private void DrawSeries(
        SpeedSample[] samples,
        Func<SpeedSample, double> selector,
        double scaleMax,
        double w,
        double h,
        Brush stroke,
        Brush fill)
    {
        int n = samples.Length;
        if (n < 2) return;

        var linePoints = new PointCollection(n);
        var areaPoints = new PointCollection(n + 2);
        areaPoints.Add(new Point(0, h));

        double stepX = w / (n - 1);
        for (int i = 0; i < n; i++)
        {
            double val = Math.Clamp(selector(samples[i]), 0, scaleMax);
            double x = i * stepX;
            double y = h - (val / scaleMax) * (h - 10) - 2;
            var pt = new Point(x, y);
            linePoints.Add(pt);
            areaPoints.Add(pt);
        }
        areaPoints.Add(new Point(w, h));

        ChartCanvas.Children.Add(new Polygon
        {
            Points = areaPoints,
            Fill = fill,
            StrokeThickness = 0
        });

        ChartCanvas.Children.Add(new Polyline
        {
            Points = linePoints,
            Stroke = stroke,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });
    }

    // --- TOOLBAR ACTIONS ---

    private void BtnNewTask_Click(object sender, RoutedEventArgs e)
    {
        var usedMounts = _manager.Tasks.Select(t => t.Config.NormalizedMountDrive());
        var dlg = new TaskEditorDialog(null, usedMounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var rt = _manager.AddTask(dlg.ResultConfig);
            ReloadTaskList(rt.Config.Id);
            UpdateDashboard();
        }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;
        if (rt.State == TaskRunState.Running || rt.State == TaskRunState.Paused)
        {
            System.Windows.MessageBox.Show("Vui lòng dừng tác vụ trước khi chỉnh sửa cấu hình.", "Đang chạy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var usedMounts = _manager.Tasks
            .Where(t => t != rt)
            .Select(t => t.Config.NormalizedMountDrive());

        var dlg = new TaskEditorDialog(rt.Config, usedMounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            rt.Config = dlg.ResultConfig;
            _manager.Save();
            ReloadTaskList(rt.Config.Id);
            UpdateDashboard();
        }
    }

    private void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;
        try
        {
            rt.Start();
            (LstTasks.SelectedItem as TaskItemViewModel)?.Refresh();
            UpdateDashboard();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Không thể khởi động Cache Task:\n\n{ex.Message}",
                "Lỗi khởi động", MessageBoxButton.OK, MessageBoxImage.Error);
            (LstTasks.SelectedItem as TaskItemViewModel)?.Refresh();
            UpdateDashboard();
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;
        rt.Stop();
        (LstTasks.SelectedItem as TaskItemViewModel)?.Refresh();
        UpdateDashboard();
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;
        rt.TogglePause();
        (LstTasks.SelectedItem as TaskItemViewModel)?.Refresh();
        UpdateDashboard();
    }

    private void BtnClearCache_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;

        var res = System.Windows.MessageBox.Show(
            $"Bạn có chắc muốn xóa toàn bộ dữ liệu đệm L2 NVMe của '{rt.Config.Name}'?\n" +
            "(Dữ liệu game gốc trên ổ HDD không bị ảnh hưởng, dung lượng NVMe sẽ được giải phóng ngay.)",
            "Xóa bộ đệm Cache", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes)
        {
            rt.ClearCache();
            (LstTasks.SelectedItem as TaskItemViewModel)?.Refresh();
            UpdateDashboard();
            LblStatusBar.Text = $"Đã xóa sạch bộ đệm L2 NVMe của '{rt.Config.Name}'.";
        }
    }

    private void BtnOpenDrive_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;
        string path = rt.Config.NormalizedMountDrive() + "\\";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Không mở được ổ {path}: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnDeleteTask_Click(object sender, RoutedEventArgs e)
    {
        var rt = SelectedRuntime;
        if (rt == null) return;

        var res = System.Windows.MessageBox.Show(
            $"Xóa tác vụ '{rt.Config.Name}' và dọn sạch file đệm L2 trên ổ NVMe?",
            "Xóa Cache Task", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (res == MessageBoxResult.Yes)
        {
            _manager.RemoveTask(rt, deleteCacheFiles: true);
            ReloadTaskList();
            UpdateDashboard();
        }
    }

    private void BtnResetStats_Click(object sender, RoutedEventArgs e)
    {
        SelectedRuntime?.Engine?.Stats.ResetCounters();
        UpdateDashboard();
    }

    private void BtnHideToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _trayIcon?.ShowBalloonTip(
            2000,
            "TurboCache đang chạy ngầm",
            "Nhấp đúp biểu tượng ⚡ dưới khay hệ thống để mở lại bảng điều khiển.",
            WinForms.ToolTipIcon.Info);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        bool anyRunning = _manager.Tasks.Any(t => t.State == TaskRunState.Running || t.State == TaskRunState.Paused);
        if (!_forceExit && anyRunning)
        {
            var choice = System.Windows.MessageBox.Show(
                "Đang có ổ ảo TurboCache hoạt động!\n\n" +
                "• Chọn [Yes] để thu nhỏ xuống khay hệ thống (giữ ổ ảo chạy ngầm khi chơi game).\n" +
                "• Chọn [No] để ngắt kết nối (Unmount) toàn bộ ổ ảo và thoát hẳn.\n" +
                "• Chọn [Cancel] để quay lại.",
                "TurboCache đang hoạt động",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (choice == MessageBoxResult.Yes)
            {
                e.Cancel = true;
                Hide();
                return;
            }
        }

        _uiTimer.Stop();
        _manager.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
    }
}
