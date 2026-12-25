using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.Services.Camera.Drivers;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        private void SetHistoricalPreview(ImageSource? image, List<OverlayItem>? overlays)
        {
            _allowHistoricalPreviewWrite = true;
            try
            {
                SelectedNodeOverlayItems = overlays ?? new List<OverlayItem>();
                if (image != null) SelectedNodePreviewImage = image;
            }
            finally
            {
                _allowHistoricalPreviewWrite = false;
            }
        }

        [ObservableProperty]
        private ImageSource? _finalPreviewImage;
        [ObservableProperty]
        private ImageSource? _linePreviewImage;
        [ObservableProperty]
        private ImageSource? _pointEdgePreviewImage;
        [ObservableProperty]
        private ImageSource? _blobThresholdPreviewImage;
        [ObservableProperty]
        private List<OverlayItem> _finalOverlayItems = new();
        [ObservableProperty]
        private int _processedImageCount = 0;
        [ObservableProperty]
        private string _continuousElapsedAndSpeedText = "Time: 00:00:00 (0.0 pcs/s • 0 EA/h • 0 EA/day)";

        private static readonly SolidColorBrush EmeraldBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        private static readonly SolidColorBrush EmeraldBorder = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));
        private static readonly SolidColorBrush AmberBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        private static readonly SolidColorBrush AmberBorder = new SolidColorBrush(Color.FromArgb(90, 245, 158, 11));
        private static readonly SolidColorBrush RubyBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        private static readonly SolidColorBrush RubyBorder = new SolidColorBrush(Color.FromArgb(90, 239, 68, 68));

        public static readonly SolidColorBrush EmptySlotBrush = new SolidColorBrush(Color.FromArgb(24, 128, 128, 128));
        public static readonly SolidColorBrush EmptySlotBorder = new SolidColorBrush(Color.FromArgb(48, 128, 128, 128));
        public static readonly SolidColorBrush OkSlotBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        public static readonly SolidColorBrush OkSlotBorder = new SolidColorBrush(Color.FromRgb(5, 150, 105));
        public static readonly SolidColorBrush NgSlotBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        public static readonly SolidColorBrush NgSlotBorder = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        private static readonly SolidColorBrush HighlightSlotBorder = new SolidColorBrush(Color.FromRgb(255, 213, 79)); // Amber / Gold #FFD54F

        static ToolEditorViewModel()
        {
            EmeraldBrush.Freeze();
            EmeraldBorder.Freeze();
            AmberBrush.Freeze();
            AmberBorder.Freeze();
            RubyBrush.Freeze();
            RubyBorder.Freeze();

            EmptySlotBrush.Freeze();
            EmptySlotBorder.Freeze();
            OkSlotBrush.Freeze();
            OkSlotBorder.Freeze();
            NgSlotBrush.Freeze();
            NgSlotBorder.Freeze();
            HighlightSlotBorder.Freeze();
        }

        private int _queueCurrentCount = 0;
        public int QueueCurrentCount
        {
            get => _queueCurrentCount;
            set
            {
                if (SetProperty(ref _queueCurrentCount, value))
                {
                    UpdateQueueVisuals();
                }
            }
        }

        /// <summary>
        /// Sức chứa hàng đợi frame cho Run Continuous (tương ứng thanh 16 nấc trên giao diện).
        /// Mỗi slot giữ 1 bản clone ảnh full-size (~60MB với ảnh 20MP) nên sức chứa càng lớn càng tốn RAM.
        /// </summary>
        public int QueueCapacity { get; set; } = 16;

        [ObservableProperty]
        private string _queueStatusText = "0/16";

        [ObservableProperty]
        private Brush _queueFillBrush = EmeraldBrush;

        [ObservableProperty]
        private Brush _queueBorderBrush = EmeraldBorder;

        [ObservableProperty]
        private bool _isQueueActive;

        [ObservableProperty]
        private string _queueToolTipText = "📦 Hàng Đợi Xử Lý Ảnh (Inspection Queue):\n• Đang chờ: 0/16 con hàng\n• Trạng thái: Trống\n• Chiều hiển thị: Trái ➔ Phải\n👉 Click vào khối Queue (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

        [ObservableProperty] private bool _queueSlot0Active;
        [ObservableProperty] private bool _queueSlot1Active;
        [ObservableProperty] private bool _queueSlot2Active;
        [ObservableProperty] private bool _queueSlot3Active;
        [ObservableProperty] private bool _queueSlot4Active;
        [ObservableProperty] private bool _queueSlot5Active;
        [ObservableProperty] private bool _queueSlot6Active;
        [ObservableProperty] private bool _queueSlot7Active;
        [ObservableProperty] private bool _queueSlot8Active;
        [ObservableProperty] private bool _queueSlot9Active;
        [ObservableProperty] private bool _queueSlot10Active;
        [ObservableProperty] private bool _queueSlot11Active;
        [ObservableProperty] private bool _queueSlot12Active;
        [ObservableProperty] private bool _queueSlot13Active;
        [ObservableProperty] private bool _queueSlot14Active;
        [ObservableProperty] private bool _queueSlot15Active;

        private int _isQueueVisualUpdatePending = 0;

        public void UpdateQueueVisuals()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _isQueueVisualUpdatePending, 1, 0) == 0)
                {
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            Interlocked.Exchange(ref _isQueueVisualUpdatePending, 0);
                            UpdateQueueVisualsDirect();
                        }));
                }
                return;
            }

            UpdateQueueVisualsDirect();
        }

        private void UpdateQueueCountFromWorker(int count)
        {
            int prev = Interlocked.Exchange(ref _queueCurrentCount, count);
            if (prev != count)
            {
                UpdateQueueVisuals();
            }
        }

        private void UpdateQueueVisualsDirect()
        {
            OnPropertyChanged(nameof(QueueCurrentCount));
            int count = Math.Clamp(Volatile.Read(ref _queueCurrentCount), 0, QueueCapacity);
            QueueStatusText = $"{count}/{QueueCapacity}";
            IsQueueActive = count > 0 || IsRunningContinuous;

            if (count >= 12)
            {
                QueueFillBrush = RubyBrush;
                QueueBorderBrush = RubyBorder;
            }
            else if (count >= 6)
            {
                QueueFillBrush = AmberBrush;
                QueueBorderBrush = AmberBorder;
            }
            else
            {
                QueueFillBrush = EmeraldBrush;
                QueueBorderBrush = EmeraldBorder;
            }

            QueueSlot0Active = count > 0;
            QueueSlot1Active = count > 1;
            QueueSlot2Active = count > 2;
            QueueSlot3Active = count > 3;
            QueueSlot4Active = count > 4;
            QueueSlot5Active = count > 5;
            QueueSlot6Active = count > 6;
            QueueSlot7Active = count > 7;
            QueueSlot8Active = count > 8;
            QueueSlot9Active = count > 9;
            QueueSlot10Active = count > 10;
            QueueSlot11Active = count > 11;
            QueueSlot12Active = count > 12;
            QueueSlot13Active = count > 13;
            QueueSlot14Active = count > 14;
            QueueSlot15Active = count > 15;

            string loadLevel = count >= 12 ? "⚠️ Tải cao (Nguy cơ rớt frame)" : (count >= 6 ? "⚡ Đang xử lý bận rộn" : (count > 0 ? "🟢 Hoạt động mượt mà" : "⚪ Hàng đợi trống"));
            QueueToolTipText = $"📦 Hàng Đợi Xử Lý Ảnh (Inspection Queue):\n" +
                               $"• Số con hàng đang chờ xử lý: {count}/{QueueCapacity}\n" +
                               $"• Tình trạng: {loadLevel}\n" +
                               $"• Tổng số ảnh đã xử lý: {ProcessedImageCount}\n" +
                               $"• Số frame bị rớt (Dropped): {_droppedContinuousFramesCount}\n" +
                               $"• Luồng xử lý: {(IsRunningContinuous ? "▶ Đang chạy liên tục" : "⏹ Tạm dừng")}\n" +
                               $"• Chiều hiển thị: {QueueDirectionDisplayText}\n" +
                               $"👉 Click vào khối Queue (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";
        }

        #region Recent 20 Parts Stepped Bar (OK/NG Inspection History)

        public readonly record struct SlotSnapshotPayload(Mat? ClonedMat, byte[]? EncodedOriginalBytes, string? SourceImageFilePath);

        public sealed class SlotCameraSnapshot : IDisposable
        {
            public BitmapSource? PreviewImage { get; set; }
            public Mat? SnapshotMat { get; set; }
            public int OriginalWidth { get; set; }
            public int OriginalHeight { get; set; }
            public string? SavedImagePath { get; set; }
            public string? SourceImageFilePath { get; set; }
            public double ProcessingMs { get; set; }
            public bool IsPass { get; set; } = true;
            public bool IsProxy { get; set; } = true;
            public string? FailureReason { get; set; }

            public void Dispose()
            {
                try
                {
                    if (SnapshotMat != null && !SnapshotMat.IsDisposed)
                    {
                        SnapshotMat.Dispose();
                    }
                }
                catch { }
                SnapshotMat = null;
            }
        }

        public sealed class RecentPartInspectionSlotItem : IDisposable
        {
            private readonly object _snapshotLock = new();
            private bool _disposed;
            private bool _isCompressing;

            public int SlotIndex { get; set; }
            public bool IsOk { get; set; }
            public DateTime Timestamp { get; set; } = DateTime.Now;
            public string FormattedTimestamp => Timestamp.ToString("HH:mm:ss.fff");
            public string StatusText => IsOk ? "OK" : "NG";
            public string NgReason { get; set; } = "";
            public string? SavedImagePath { get; set; }
            public string? SavedOutputNodeName { get; set; }
            public string? SourceImageFilePath { get; set; }
            public int OriginalImageWidth { get; set; }
            public int OriginalImageHeight { get; set; }
            public Mat? MemorySnapshot { get; set; }
            public Mat? PendingFullResSnapshot { get; set; }
            public byte[]? EncodedOriginalBytes { get; set; }
            public InspectionResult? Result { get; set; }
            public System.Collections.Generic.Dictionary<string, SlotCameraSnapshot>? CameraSnapshots { get; set; }

            private static bool IsValidMat(Mat? mat) => mat != null && !mat.IsDisposed && !mat.Empty();

            public bool HasAnyImageData
            {
                get
                {
                    lock (_snapshotLock)
                    {
                        if (_disposed) return false;
                        return IsValidMat(MemorySnapshot)
                            || IsValidMat(PendingFullResSnapshot)
                            || (EncodedOriginalBytes != null && EncodedOriginalBytes.Length > 0)
                            || !string.IsNullOrWhiteSpace(SourceImageFilePath)
                            || (CameraSnapshots != null && CameraSnapshots.Values.Any(c => c != null && (IsValidMat(c.SnapshotMat) || c.PreviewImage != null || !string.IsNullOrWhiteSpace(c.SourceImageFilePath))));
                    }
                }
            }

            public SlotSnapshotPayload ExtractSnapshotForPreview(bool preferOriginalQuality)
            {
                lock (_snapshotLock)
                {
                    if (_disposed)
                    {
                        return default;
                    }

                    Mat? cloned = null;
                    if (preferOriginalQuality)
                    {
                        if (IsValidMat(MemorySnapshot)
                            && (OriginalImageWidth <= 0 || (MemorySnapshot!.Width == OriginalImageWidth && MemorySnapshot.Height == OriginalImageHeight)))
                        {
                            try { cloned = MemorySnapshot.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(PendingFullResSnapshot))
                        {
                            try { cloned = PendingFullResSnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(MemorySnapshot))
                        {
                            try { cloned = MemorySnapshot!.Clone(); } catch { cloned = null; }
                        }

                        return new SlotSnapshotPayload(cloned, EncodedOriginalBytes, SourceImageFilePath);
                    }
                    else
                    {
                        if (IsValidMat(MemorySnapshot))
                        {
                            try { cloned = MemorySnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(PendingFullResSnapshot))
                        {
                            try { cloned = PendingFullResSnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        return new SlotSnapshotPayload(null, EncodedOriginalBytes, SourceImageFilePath);
                    }
                }
            }

            public bool TryCompressPendingFullResSnapshot(int proxyMaxWidth = 1280, int proxyMaxHeight = 720, int jpegQuality = 92)
            {
                Mat? fullMat;
                lock (_snapshotLock)
                {
                    if (_disposed || !IsValidMat(PendingFullResSnapshot))
                    {
                        return false;
                    }
                    fullMat = PendingFullResSnapshot;
                    _isCompressing = true;
                }

                Mat? proxyMat = null;
                byte[]? encoded = null;
                bool compressed = false;
                try
                {
                    proxyMat = CreateDisplayProxyMat(fullMat!, proxyMaxWidth, proxyMaxHeight);

                    Mat? encodeTemp = null;
                    try
                    {
                        Mat encodeInput = fullMat!;
                        if (fullMat!.Channels() == 4)
                        {
                            encodeTemp = new Mat();
                            Cv2.CvtColor(fullMat, encodeTemp, ColorConversionCodes.BGRA2BGR);
                            encodeInput = encodeTemp;
                        }

                        Cv2.ImEncode(".jpg", encodeInput, out byte[] rawJpg, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality));
                        if (rawJpg != null && rawJpg.Length > 0)
                        {
                            encoded = rawJpg;
                            compressed = true;
                        }
                    }
                    finally
                    {
                        encodeTemp?.Dispose();
                    }
                }
                catch
                {
                    encoded = null;
                }
                finally
                {
                    lock (_snapshotLock)
                    {
                        _isCompressing = false;
                        if (_disposed)
                        {
                            try { proxyMat?.Dispose(); } catch { }
                            try { fullMat?.Dispose(); } catch { }
                            PendingFullResSnapshot = null;
                        }
                        else
                        {
                            if (encoded != null && encoded.Length > 0)
                            {
                                EncodedOriginalBytes = encoded;
                            }
                            if (!IsValidMat(MemorySnapshot) && IsValidMat(proxyMat))
                            {
                                MemorySnapshot = proxyMat;
                            }
                            else
                            {
                                try { proxyMat?.Dispose(); } catch { }
                            }

                            try { fullMat?.Dispose(); } catch { }
                            PendingFullResSnapshot = null;
                        }
                    }
                }

                return compressed;
            }

            public void Dispose()
            {
                lock (_snapshotLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    try
                    {
                        if (MemorySnapshot != null && !MemorySnapshot.IsDisposed)
                        {
                            MemorySnapshot.Dispose();
                        }
                        MemorySnapshot = null;
                    }
                    catch { }

                    if (!_isCompressing)
                    {
                        try
                        {
                            if (PendingFullResSnapshot != null && !PendingFullResSnapshot.IsDisposed)
                            {
                                PendingFullResSnapshot.Dispose();
                            }
                            PendingFullResSnapshot = null;
                        }
                        catch { }
                    }

                    EncodedOriginalBytes = null;
                    if (CameraSnapshots != null)
                    {
                        foreach (var camSnap in CameraSnapshots.Values)
                        {
                            try { camSnap?.Dispose(); } catch { }
                        }
                        CameraSnapshots.Clear();
                        CameraSnapshots = null;
                    }
                }
            }
        }

        private const long DirectFullResOkMaxBytes = 16L * 1024 * 1024;
        private const int MaxPendingOriginalCompressions = 4;
        private int _pendingOriginalCompressionCount;
        private readonly System.Threading.SemaphoreSlim _slotCompressionSemaphore = new(Math.Min(2, Math.Max(1, Environment.ProcessorCount / 2)));

        private static Mat? CreateDisplayProxyMat(Mat? source, int maxWidth = 1280, int maxHeight = 720)
        {
            if (source == null || source.IsDisposed || source.Empty() || source.Width <= 0 || source.Height <= 0)
                return null;

            if (maxWidth > 0 && maxHeight > 0 && (source.Width > maxWidth || source.Height > maxHeight))
            {
                double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
                int tw = Math.Max(1, (int)Math.Round(source.Width * scale));
                int th = Math.Max(1, (int)Math.Round(source.Height * scale));
                var proxy = new Mat();
                Cv2.Resize(source, proxy, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Linear);
                return proxy;
            }

            return source.Clone();
        }

        private readonly List<bool> _recentPartsHistory = new(20);
        private readonly List<RecentPartInspectionSlotItem> _recentPartItems = new(20);
        private readonly object _recentPartsLock = new();

        [ObservableProperty] private string _recentPartsStatusText = "OK: 0 | NG: 0";
        [ObservableProperty] private string _recentPartsYieldText = "100.0%";
        [ObservableProperty] private int _recentPartsOkCount = 0;
        [ObservableProperty] private int _recentPartsNgCount = 0;
        [ObservableProperty] private int _recentPartsTotalCount = 0;
        [ObservableProperty] private Brush _recentPartsBorderBrush = EmeraldBorder;
        [ObservableProperty] private string _recentPartsToolTipText = "🎯 20 Con Hàng Gần Nhất:\n• Chưa có sản phẩm kiểm tra\n• Chiều luồng: Trái (Mới nhất: Nấc 1) ➔ Phải (Cũ dần: Nấc 20)\n👉 Click vào từng nấc để xem lại ảnh kết quả OK/NG!\n👉 Click vào khối Recent (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

        [ObservableProperty] private int _selectedRecentSlotIndex = -1;
        [ObservableProperty] private bool _isViewingHistoricalRecentPart = false;
        [ObservableProperty] private string _historicalViewingStatusText = string.Empty;
        private bool _hasSavedHistoricalOverlayVisibility;
        private bool _savedShowResultOverlay;
        private bool _savedShowRoisInSelectedPreview;

        // 20 Slot Brushes cho 20 nấc con hàng (Background & Border)
        [ObservableProperty] private Brush _recentPartSlot0Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot0Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot1Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot1Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot2Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot2Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot3Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot3Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot4Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot4Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot5Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot5Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot6Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot6Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot7Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot7Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot8Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot8Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot9Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot9Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot10Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot10Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot11Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot11Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot12Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot12Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot13Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot13Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot14Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot14Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot15Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot15Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot16Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot16Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot17Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot17Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot18Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot18Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot19Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot19Border = EmptySlotBorder;

        // 20 Slot Tooltips
        [ObservableProperty] private string _recentPartSlot0ToolTip = "⚪ Nấc 1: Trống";
        [ObservableProperty] private string _recentPartSlot1ToolTip = "⚪ Nấc 2: Trống";
        [ObservableProperty] private string _recentPartSlot2ToolTip = "⚪ Nấc 3: Trống";
        [ObservableProperty] private string _recentPartSlot3ToolTip = "⚪ Nấc 4: Trống";
        [ObservableProperty] private string _recentPartSlot4ToolTip = "⚪ Nấc 5: Trống";
        [ObservableProperty] private string _recentPartSlot5ToolTip = "⚪ Nấc 6: Trống";
        [ObservableProperty] private string _recentPartSlot6ToolTip = "⚪ Nấc 7: Trống";
        [ObservableProperty] private string _recentPartSlot7ToolTip = "⚪ Nấc 8: Trống";
        [ObservableProperty] private string _recentPartSlot8ToolTip = "⚪ Nấc 9: Trống";
        [ObservableProperty] private string _recentPartSlot9ToolTip = "⚪ Nấc 10: Trống";
        [ObservableProperty] private string _recentPartSlot10ToolTip = "⚪ Nấc 11: Trống";
        [ObservableProperty] private string _recentPartSlot11ToolTip = "⚪ Nấc 12: Trống";
        [ObservableProperty] private string _recentPartSlot12ToolTip = "⚪ Nấc 13: Trống";
        [ObservableProperty] private string _recentPartSlot13ToolTip = "⚪ Nấc 14: Trống";
        [ObservableProperty] private string _recentPartSlot14ToolTip = "⚪ Nấc 15: Trống";
        [ObservableProperty] private string _recentPartSlot15ToolTip = "⚪ Nấc 16: Trống";
        [ObservableProperty] private string _recentPartSlot16ToolTip = "⚪ Nấc 17: Trống";
        [ObservableProperty] private string _recentPartSlot17ToolTip = "⚪ Nấc 18: Trống";
        [ObservableProperty] private string _recentPartSlot18ToolTip = "⚪ Nấc 19: Trống";
        [ObservableProperty] private string _recentPartSlot19ToolTip = "⚪ Nấc 20: Trống";

        public void PushRecentPartInspectionResult(bool isOk)
        {
            PushRecentPartInspectionResult(isOk, null, null, null, "");
        }

        public void PushRecentPartInspectionResult(
            InspectionResult result,
            Mat? currentFrame = null,
            string? sourceImageFilePath = null,
            System.Collections.Generic.IReadOnlyDictionary<string, Mat>? framesByCamera = null)
        {
            var savedOutput = result.ImageOutputs?.FirstOrDefault(x => x.Saved && !string.IsNullOrEmpty(x.SavedFilePath));
            string? savedPath = savedOutput?.SavedFilePath;
            string ngReason = !result.Pass
                ? InspectionResultSummaryBuilder.BuildNgReasonsText(result).Replace("\n", "; ")
                : "";
            PushRecentPartInspectionResult(result.Pass, savedPath, currentFrame, result, ngReason, savedOutput?.Name, sourceImageFilePath, framesByCamera);
        }

        public void PushRecentPartInspectionResult(bool isOk, string? savedImagePath, Mat? currentFrame, InspectionResult? result = null, string ngReason = "")
        {
            PushRecentPartInspectionResult(isOk, savedImagePath, currentFrame, result, ngReason, null, null, null);
        }

        private void PushRecentPartInspectionResult(
            bool isOk,
            string? savedImagePath,
            Mat? currentFrame,
            InspectionResult? result,
            string ngReason,
            string? savedOutputNodeName,
            string? sourceImageFilePath,
            System.Collections.Generic.IReadOnlyDictionary<string, Mat>? framesByCamera)
        {
            Mat? snapshotClone = null;
            Mat? pendingFullRes = null;
            string? validSourceFilePath = !string.IsNullOrWhiteSpace(sourceImageFilePath) && File.Exists(sourceImageFilePath)
                ? sourceImageFilePath
                : null;
            bool scheduleBackgroundCompression = false;
            int origW = 0;
            int origH = 0;

            if (currentFrame != null && !currentFrame.IsDisposed && !currentFrame.Empty())
            {
                try
                {
                    origW = currentFrame.Width;
                    origH = currentFrame.Height;
                    long rawBytes = (long)currentFrame.Rows * currentFrame.Cols * currentFrame.ElemSize();

                    if (!isOk || rawBytes <= DirectFullResOkMaxBytes)
                    {
                        // Lưu trực tiếp full-resolution lossless cho NG hoặc ảnh OK kích thước <= 16MB
                        snapshotClone = currentFrame.Clone();
                    }
                    else if (validSourceFilePath != null)
                    {
                        // Ảnh OK lớn chạy từ File/Folder: giữ proxy 1280x720 nét và đường dẫn file gốc để đọc lại khi bật Ảnh gốc
                        snapshotClone = CreateDisplayProxyMat(currentFrame, 1280, 720);
                    }
                    else
                    {
                        // Ảnh OK lớn từ Camera/RAM: clone full-res tạm rồi nén JPEG Q=92 ở nền để vừa xem Ảnh gốc sắc nét vừa tiết kiệm RAM
                        if (Interlocked.Increment(ref _pendingOriginalCompressionCount) <= MaxPendingOriginalCompressions)
                        {
                            pendingFullRes = currentFrame.Clone();
                            scheduleBackgroundCompression = true;
                        }
                        else
                        {
                            Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                            snapshotClone = CreateDisplayProxyMat(currentFrame, 1280, 720);
                        }
                    }
                }
                catch
                {
                    if (scheduleBackgroundCompression)
                    {
                        Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                        scheduleBackgroundCompression = false;
                    }
                    try { snapshotClone?.Dispose(); } catch { }
                    try { pendingFullRes?.Dispose(); } catch { }
                    snapshotClone = null;
                    pendingFullRes = null;
                }
            }

            Dictionary<string, SlotCameraSnapshot>? cameraSnapshots = null;
            if (framesByCamera != null && framesByCamera.Count > 0)
            {
                cameraSnapshots = new Dictionary<string, SlotCameraSnapshot>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in framesByCamera)
                {
                    var camKey = kv.Key;
                    var f = kv.Value;
                    if (string.IsNullOrWhiteSpace(camKey) || f == null || f.IsDisposed || f.Empty()) continue;

                    bool camPass = isOk;
                    double procMs = 0;
                    string? failReason = null;
                    if (result != null && result.BranchResults.TryGetValue(camKey, out var br))
                    {
                        camPass = br.IsPass;
                        procMs = br.ProcessingTimeMs;
                        failReason = br.FailureReason;
                    }

                    long rawBytesCam = (long)f.Rows * f.Cols * f.ElemSize();
                    bool keepFullRes = ShouldKeepFullResSnapshot(isOk, camPass) || rawBytesCam <= DirectFullResOkMaxBytes;
                    Mat? camClone = keepFullRes ? f.Clone() : CreateDisplayProxyMat(f, 1280, 720);

                    string safeCamFolder = MultiCameraPalette.SanitizeCameraFolderName(camKey);
                    string? camSavedPath = result?.ImageOutputs?.FirstOrDefault(io =>
                        io.Saved && !string.IsNullOrEmpty(io.SavedFilePath) &&
                        io.SavedFilePath.Contains(safeCamFolder, StringComparison.OrdinalIgnoreCase))?.SavedFilePath;

                    var srcDefForCam = _config?.ImageSources?.FirstOrDefault(s => string.Equals(s.Name, camKey, StringComparison.OrdinalIgnoreCase));
                    string? camSourceFilePath = (srcDefForCam?.SourceType == ImageSourceType.File && !string.IsNullOrWhiteSpace(srcDefForCam.FilePath) && File.Exists(srcDefForCam.FilePath))
                        ? srcDefForCam.FilePath
                        : null;

                    cameraSnapshots[camKey] = new SlotCameraSnapshot
                    {
                        SnapshotMat = camClone,
                        OriginalWidth = f.Width,
                        OriginalHeight = f.Height,
                        IsPass = camPass,
                        IsProxy = !keepFullRes,
                        ProcessingMs = procMs,
                        FailureReason = failReason,
                        SavedImagePath = camSavedPath,
                        SourceImageFilePath = camSourceFilePath
                    };
                }
            }

            var item = new RecentPartInspectionSlotItem
            {
                IsOk = isOk,
                Timestamp = DateTime.Now,
                SavedImagePath = savedImagePath,
                SavedOutputNodeName = savedOutputNodeName,
                SourceImageFilePath = validSourceFilePath,
                OriginalImageWidth = origW,
                OriginalImageHeight = origH,
                MemorySnapshot = snapshotClone,
                PendingFullResSnapshot = pendingFullRes,
                Result = result,
                NgReason = ngReason,
                CameraSnapshots = cameraSnapshots
            };

            lock (_recentPartsLock)
            {
                _recentPartsHistory.Insert(0, isOk);
                _recentPartItems.Insert(0, item);

                if (_recentPartsHistory.Count > 20)
                {
                    _recentPartsHistory.RemoveAt(20);
                }

                if (_recentPartItems.Count > 20)
                {
                    var oldest = _recentPartItems[20];
                    _recentPartItems.RemoveAt(20);
                    oldest.Dispose();
                }
            }

            if (scheduleBackgroundCompression)
            {
                _ = Task.Run(async () =>
                {
                    bool semaphoreAcquired = false;
                    try
                    {
                        await _slotCompressionSemaphore.WaitAsync().ConfigureAwait(false);
                        semaphoreAcquired = true;
                        item.TryCompressPendingFullResSnapshot(proxyMaxWidth: 1280, proxyMaxHeight: 720, jpegQuality: 92);
                    }
                    catch
                    {
                        // Được bảo vệ giải phóng trong item.TryCompressPendingFullResSnapshot / Dispose
                    }
                    finally
                    {
                        if (semaphoreAcquired)
                        {
                            _slotCompressionSemaphore.Release();
                        }
                        Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                    }
                });
            }

            UpdateRecentPartsVisuals();
            HandleRecentPartHistoryUpdatedAfterPush();
        }

        public void ResetRecentPartsHistory()
        {
            lock (_recentPartsLock)
            {
                foreach (var item in _recentPartItems)
                {
                    item.Dispose();
                }
                _recentPartItems.Clear();
                _recentPartsHistory.Clear();
            }

            SelectedRecentSlotIndex = -1;
            IsViewingHistoricalRecentPart = false;
            HistoricalViewingStatusText = string.Empty;
            ClearRecentSlotPreviewState();

            UpdateRecentPartsVisuals();
        }

        private int _isRecentPartsVisualUpdatePending = 0;

        public void UpdateRecentPartsVisuals()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _isRecentPartsVisualUpdatePending, 1, 0) == 0)
                {
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            Interlocked.Exchange(ref _isRecentPartsVisualUpdatePending, 0);
                            UpdateRecentPartsVisualsDirect();
                        }));
                }
                return;
            }

            UpdateRecentPartsVisualsDirect();
        }

        private void UpdateRecentPartsVisualsDirect()
        {
            List<bool> snapshot;
            List<RecentPartInspectionSlotItem> itemsSnapshot;
            lock (_recentPartsLock)
            {
                snapshot = _recentPartsHistory.ToList();
                itemsSnapshot = _recentPartItems.ToList();
            }

            int total = snapshot.Count;
            int okCount = snapshot.Count(x => x);
            int ngCount = total - okCount;
            double yield = total > 0 ? (okCount * 100.0 / total) : 100.0;

            RecentPartsTotalCount = total;
            RecentPartsOkCount = okCount;
            RecentPartsNgCount = ngCount;
            RecentPartsStatusText = $"OK: {okCount} | NG: {ngCount}";
            RecentPartsYieldText = $"{yield:F1}%";

            if (ngCount > 0)
            {
                RecentPartsBorderBrush = ngCount >= 5 ? RubyBorder : AmberBorder;
            }
            else
            {
                RecentPartsBorderBrush = EmeraldBorder;
            }

            string recentFlowDirectionLine = IsQueueRightToLeft
                ? "• Chiều luồng: Phải (Mới nhất: Nấc 1) ➔ Trái (Cũ dần: Nấc 20)"
                : "• Chiều luồng: Trái (Mới nhất: Nấc 1) ➔ Phải (Cũ dần: Nấc 20)";
            RecentPartsToolTipText = $"🎯 Lịch Sử 20 Sản Phẩm Gần Nhất:\n" +
                                     $"• Đã kiểm tra: {total}/20 con hàng\n" +
                                     $"• Đạt (OK): {okCount} con hàng\n" +
                                     $"• Lỗi (NG): {ngCount} con hàng\n" +
                                     $"• Tỉ lệ đạt (Yield): {yield:F1}%\n" +
                                     $"{recentFlowDirectionLine}\n" +
                                     $"👉 Bấm vào từng nấc để xem lại ảnh kết quả OK/NG!\n" +
                                     $"👉 Click vào khối Recent (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

            for (int i = 0; i < 20; i++)
            {
                int displaySlotNumber = i + 1;
                Brush bg = EmptySlotBrush;
                bool isSelected = SelectedRecentSlotIndex == i;
                bool isPinnedSlot = IsPinnedRecentSlot && PinnedRecentSlotIndex == i;
                Brush border = isSelected || isPinnedSlot ? HighlightSlotBorder : EmptySlotBorder;
                string pinLabel = isPinnedSlot ? " 📌 [Đang ghim]" : "";
                string tip = $"⚪ Nấc {displaySlotNumber}{pinLabel}: Trống (Chưa có sản phẩm)";

                if (i < snapshot.Count)
                {
                    bool isOk = snapshot[i];
                    bg = isOk ? OkSlotBrush : NgSlotBrush;
                    border = (isSelected || isPinnedSlot) ? HighlightSlotBorder : (isOk ? OkSlotBorder : NgSlotBorder);

                    if (i < itemsSnapshot.Count)
                    {
                        var it = itemsSnapshot[i];
                        string fileInfo = !string.IsNullOrEmpty(it.SavedImagePath) ? $"Có file: {System.IO.Path.GetFileName(it.SavedImagePath)}" : (it.HasAnyImageData ? "Lưu trong RAM" : "Không có file");
                        string reasonInfo = !isOk && !string.IsNullOrEmpty(it.NgReason) ? $"\n• Lỗi: {it.NgReason}" : "";
                        tip = $"🎯 Nấc {displaySlotNumber}{pinLabel}: {(isOk ? "OK (Đạt)" : "NG (Lỗi)")}\n" +
                              $"• Giờ kiểm tra: {it.FormattedTimestamp}{reasonInfo}\n" +
                              $"• Tệp ảnh: {fileInfo}\n" +
                              $"👉 Click để xem lại ảnh con hàng này!";
                    }
                }

                SetRecentSlotVisual(i, bg, border);
                SetRecentSlotToolTip(i, tip);
            }
        }

        private void SetRecentSlotVisual(int slotIndex, Brush bg, Brush border)
        {
            switch (slotIndex)
            {
                case 0: RecentPartSlot0Bg = bg; RecentPartSlot0Border = border; break;
                case 1: RecentPartSlot1Bg = bg; RecentPartSlot1Border = border; break;
                case 2: RecentPartSlot2Bg = bg; RecentPartSlot2Border = border; break;
                case 3: RecentPartSlot3Bg = bg; RecentPartSlot3Border = border; break;
                case 4: RecentPartSlot4Bg = bg; RecentPartSlot4Border = border; break;
                case 5: RecentPartSlot5Bg = bg; RecentPartSlot5Border = border; break;
                case 6: RecentPartSlot6Bg = bg; RecentPartSlot6Border = border; break;
                case 7: RecentPartSlot7Bg = bg; RecentPartSlot7Border = border; break;
                case 8: RecentPartSlot8Bg = bg; RecentPartSlot8Border = border; break;
                case 9: RecentPartSlot9Bg = bg; RecentPartSlot9Border = border; break;
                case 10: RecentPartSlot10Bg = bg; RecentPartSlot10Border = border; break;
                case 11: RecentPartSlot11Bg = bg; RecentPartSlot11Border = border; break;
                case 12: RecentPartSlot12Bg = bg; RecentPartSlot12Border = border; break;
                case 13: RecentPartSlot13Bg = bg; RecentPartSlot13Border = border; break;
                case 14: RecentPartSlot14Bg = bg; RecentPartSlot14Border = border; break;
                case 15: RecentPartSlot15Bg = bg; RecentPartSlot15Border = border; break;
                case 16: RecentPartSlot16Bg = bg; RecentPartSlot16Border = border; break;
                case 17: RecentPartSlot17Bg = bg; RecentPartSlot17Border = border; break;
                case 18: RecentPartSlot18Bg = bg; RecentPartSlot18Border = border; break;
                case 19: RecentPartSlot19Bg = bg; RecentPartSlot19Border = border; break;
            }
        }

        private void SetRecentSlotToolTip(int slotIndex, string tip)
        {
            switch (slotIndex)
            {
                case 0: RecentPartSlot0ToolTip = tip; break;
                case 1: RecentPartSlot1ToolTip = tip; break;
                case 2: RecentPartSlot2ToolTip = tip; break;
                case 3: RecentPartSlot3ToolTip = tip; break;
                case 4: RecentPartSlot4ToolTip = tip; break;
                case 5: RecentPartSlot5ToolTip = tip; break;
                case 6: RecentPartSlot6ToolTip = tip; break;
                case 7: RecentPartSlot7ToolTip = tip; break;
                case 8: RecentPartSlot8ToolTip = tip; break;
                case 9: RecentPartSlot9ToolTip = tip; break;
                case 10: RecentPartSlot10ToolTip = tip; break;
                case 11: RecentPartSlot11ToolTip = tip; break;
                case 12: RecentPartSlot12ToolTip = tip; break;
                case 13: RecentPartSlot13ToolTip = tip; break;
                case 14: RecentPartSlot14ToolTip = tip; break;
                case 15: RecentPartSlot15ToolTip = tip; break;
                case 16: RecentPartSlot16ToolTip = tip; break;
                case 17: RecentPartSlot17ToolTip = tip; break;
                case 18: RecentPartSlot18ToolTip = tip; break;
                case 19: RecentPartSlot19ToolTip = tip; break;
            }
        }

        [RelayCommand]
        public void SelectRecentPartSlot(object? param)
        {
            if (param == null) return;
            int slotIndex = Convert.ToInt32(param);
            if (slotIndex < 0 || slotIndex >= 20) return;

            RecentPartInspectionSlotItem? item = null;
            lock (_recentPartsLock)
            {
                if (slotIndex < _recentPartItems.Count)
                {
                    item = _recentPartItems[slotIndex];
                }
            }

            // Khi Chạy liên tục: cột Preview chính giữ nguyên Live View,
            // preview của nấc được chọn hiển thị trực tiếp ở hàng dưới cột Kết quả kiểm tra.
            if (IsRunningContinuous)
            {
                HandleSelectRecentPartSlotContinuous(slotIndex, item);
                return;
            }

            int displaySlotNumber = ToDisplaySlotNumber(slotIndex);

            if (item == null)
            {
                StatusBarText = $"Nấc #{displaySlotNumber} chưa có dữ liệu sản phẩm.";
                return;
            }

            if (!IsViewingHistoricalRecentPart)
            {
                _savedShowResultOverlay = ShowResultOverlay;
                _savedShowRoisInSelectedPreview = ShowRoisInSelectedPreview;
                _hasSavedHistoricalOverlayVisibility = true;
            }

            SelectedRecentSlotIndex = slotIndex;
            IsViewingHistoricalRecentPart = true;
            ShowResultOverlay = false;
            ShowRoisInSelectedPreview = false;
            // Hủy lượt refresh live đang chờ (do đổi ShowResultOverlay/ShowRois kích hoạt) để không ghi đè ảnh lịch sử.
            CancelPendingRefresh();
            SetHistoricalPreview(null, new List<OverlayItem>());

            // Đồng bộ luôn preview nấc để sẵn sàng khi người dùng bấm Chạy liên tục
            SyncRecentSlotPreviewFromCurrentSelection(autoFit: false);

            // Kiểm tra cấu hình Node Image Output
            var imageOutputDefs = _config?.ImageOutputs ?? new List<ImageOutputDefinition>();
            var primaryIo = imageOutputDefs.FirstOrDefault(x => x.EnableOutput) ?? imageOutputDefs.FirstOrDefault();
            var saveCondition = primaryIo?.SaveCondition ?? ImageOutputCondition.Always;

            // Multi-Camera: dựng đầy đủ tiles kèm overlay vector chuẩn theo từng camera cho cả lưới chính lẫn preview 20 nấc.
            if (item.CameraSnapshots is { Count: > 0 })
            {
                var histTiles = BuildCameraTilesForSlot(item, IsOriginalQualityPreview);
                MultiCameraPreviewTiles.Clear();
                RecentSlotMultiCameraTiles.Clear();
                foreach (var t in histTiles)
                {
                    MultiCameraPreviewTiles.Add(t);
                    RecentSlotMultiCameraTiles.Add(t);
                }

                var activeTile = PickActiveCameraTile(histTiles, item.IsOk);
                if (activeTile != null)
                {
                    SelectedRecentSlotCameraKey = activeTile.CameraKey;
                    SetHistoricalPreview(activeTile.PreviewBitmap, activeTile.OverlayItems);
                }

                HistoricalViewingStatusText = $"🔍 Đang xem lại nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp} — {histTiles.Count} camera (có overlay kết quả)";
                StatusBarText = $"🔍 Đang xem lại {item.StatusText} nấc #{displaySlotNumber} lúc {item.FormattedTimestamp} ({histTiles.Count} camera kèm overlay vector).";
            }
            else
            {
                // 1-Camera: ưu tiên dựng trực tiếp từ RAM + vector overlay kết quả (OK lẫn NG) thay vì chỉ hiện ảnh gốc trần.
                bool shownFromRam = false;
                if (item.HasAnyImageData)
                {
                    try
                    {
                        bool useOrig = IsOriginalQualityPreview;
                        var payload = item.ExtractSnapshotForPreview(useOrig);
                        using var resolvedMat = ResolveSnapshotMatFromPayload(payload, item.OriginalImageWidth, item.OriginalImageHeight, useOrig);
                        var bmp = resolvedMat != null
                            ? ConvertSnapshotMatToBitmapSource(resolvedMat, item.OriginalImageWidth, item.OriginalImageHeight, useOrig, SelectedImageSourceDef() ?? _config?.ImageSources?.FirstOrDefault())
                            : null;
                        if (bmp != null)
                        {
                            int ovW = item.OriginalImageWidth > 0 ? item.OriginalImageWidth : bmp.PixelWidth;
                            int ovH = item.OriginalImageHeight > 0 ? item.OriginalImageHeight : bmp.PixelHeight;
                            var overlays = item.Result != null
                                ? BuildOverlaysForHistoricalResult(item.Result, ovW, ovH)
                                : new List<OverlayItem>();
                            SetHistoricalPreview(bmp, overlays);
                            shownFromRam = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        StatusBarText = $"Lỗi hiển thị ảnh snapshot nấc #{displaySlotNumber}: {ex.Message}";
                    }
                }

                if (shownFromRam)
                {
                    string conditionNotice = "";
                    if (item.IsOk && saveCondition == ImageOutputCondition.OnFail)
                    {
                        conditionNotice = " (Node Image Output đang đặt [Chỉ lưu ảnh NG], con hàng này OK nên không xuất file đĩa)";
                    }
                    else if (!item.IsOk && saveCondition == ImageOutputCondition.OnPass)
                    {
                        conditionNotice = " (Node Image Output đang đặt [Chỉ lưu ảnh OK], con hàng này NG nên không xuất file đĩa)";
                    }
                    else if (primaryIo == null || !primaryIo.EnableOutput)
                    {
                        conditionNotice = " (Chưa kích hoạt xuất file trong node Image Output)";
                    }

                    HistoricalViewingStatusText = $"🔍 Đang xem lại nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp} — Ảnh từ RAM (có overlay kết quả){conditionNotice}";
                    StatusBarText = $"🔍 Đang xem lại ảnh {item.StatusText} nấc #{displaySlotNumber} lúc {item.FormattedTimestamp} (Ảnh snapshot + overlay kết quả){conditionNotice}";
                }
                else if (!string.IsNullOrEmpty(item.SavedImagePath) && System.IO.File.Exists(item.SavedImagePath))
                {
                    try
                    {
                        using var fileMat = OpenCvSharp.Cv2.ImRead(item.SavedImagePath, OpenCvSharp.ImreadModes.Color);
                        if (fileMat != null && !fileMat.Empty())
                        {
                            var bmp = fileMat.ToBitmapSourceForDisplay();
                            if (bmp != null)
                            {
                                SetHistoricalPreview(bmp, new List<OverlayItem>());
                                HistoricalViewingStatusText = $"🔍 Đang xem lại nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp} — Tệp ảnh: {System.IO.Path.GetFileName(item.SavedImagePath)}";
                                StatusBarText = $"🔍 Đang xem lại ảnh {item.StatusText} của con hàng nấc #{displaySlotNumber} lúc {item.FormattedTimestamp}. Tệp: {item.SavedImagePath}";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[SelectRecentPartSlot] Read file error: {ex.Message}");
                    }
                }
                else
                {
                    HistoricalViewingStatusText = $"⚠️ Nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp}: Không có ảnh lưu trữ";
                    StatusBarText = $"⚠️ Con hàng nấc #{displaySlotNumber} không có tệp ảnh và không có snapshot trong RAM.";
                }
            }

            UpdateRecentPartsVisuals();
        }

        [RelayCommand]
        public void ExitRecentPartView()
        {
            IsViewingHistoricalRecentPart = false;
            if (!IsPinnedRecentSlot)
            {
                SelectedRecentSlotIndex = -1;
            }
            HistoricalViewingStatusText = string.Empty;

            if (_hasSavedHistoricalOverlayVisibility)
            {
                ShowResultOverlay = _savedShowResultOverlay;
                ShowRoisInSelectedPreview = _savedShowRoisInSelectedPreview;
                _hasSavedHistoricalOverlayVisibility = false;
            }

            // Báo View auto-fit TRƯỚC khi dựng lại ảnh live, để View bắt được lần gán ảnh live đầu tiên (kể cả khi dựng bất đồng bộ).
            RequestAutoFitImagePreview?.Invoke();
            RefreshPreviewsNow();
            if (IsMultiCameraJob)
            {
                RefreshMultiCameraPreviewTiles();
            }
            UpdateRecentPartsVisuals();
            StatusBarText = "▶ Đã quay lại màn hình kiểm tra hiện tại.";
        }

        [RelayCommand]
        public void OpenRecentPartImageFolder()
        {
            string? targetSavedPath = null;
            if (!string.IsNullOrEmpty(_displayedRecentSlotSavedPath) && System.IO.File.Exists(_displayedRecentSlotSavedPath))
            {
                targetSavedPath = _displayedRecentSlotSavedPath;
            }
            else if (SelectedRecentSlotIndex >= 0)
            {
                lock (_recentPartsLock)
                {
                    if (SelectedRecentSlotIndex < _recentPartItems.Count)
                    {
                        targetSavedPath = _recentPartItems[SelectedRecentSlotIndex].SavedImagePath;
                    }
                }
            }

            if (!string.IsNullOrEmpty(targetSavedPath) && System.IO.File.Exists(targetSavedPath))
            {
                try
                {
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{targetSavedPath}\"");
                    return;
                }
                catch { }
            }

            var folder = _config?.ImageOutputs?.FirstOrDefault(x => !string.IsNullOrEmpty(x.SaveFolderPath))?.SaveFolderPath;
            if (!string.IsNullOrEmpty(folder) && System.IO.Directory.Exists(folder))
            {
                try
                {
                    System.Diagnostics.Process.Start("explorer.exe", folder);
                }
                catch { }
            }
        }

        #endregion

        public event Action? RequestAutoFitImagePreview;

        /// <summary>
        /// Fit View tất cả các khung Image Preview trong Tab Tool Editor về mặc định
        /// (Preview chính và Preview nấc thanh 20 nấc).
        /// </summary>
        [RelayCommand]
        public void FitAllImagePreviews()
        {
            RequestAutoFitImagePreview?.Invoke();
            RequestAutoFitRecentSlotPreview?.Invoke();
        }

        [ObservableProperty]
        private string _instantaneousSpeedText = "0.0";

        private readonly object _instantaneousSpeedLock = new();
        private readonly System.Collections.Generic.Queue<long> _instantaneousStopwatchTicks = new();
        private const int InstantaneousWindowSize = 8;
        private long _lastPieceCompletionTimestamp = 0;

        private void RecordPieceCompleted()
        {
            long currentTick = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_instantaneousSpeedLock)
            {
                _instantaneousStopwatchTicks.Enqueue(currentTick);
                while (_instantaneousStopwatchTicks.Count > InstantaneousWindowSize)
                {
                    _instantaneousStopwatchTicks.Dequeue();
                }
                _lastPieceCompletionTimestamp = currentTick;
            }
        }

        private void ResetInstantaneousSpeed()
        {
            lock (_instantaneousSpeedLock)
            {
                _instantaneousStopwatchTicks.Clear();
                _lastPieceCompletionTimestamp = 0;
            }
            InstantaneousSpeedText = "0.0";
        }

        private static BitmapSource? _cachedStaticOkImage;
        private static readonly object _staticOkImageLock = new();

        public static BitmapSource GetOrCreateStaticOkImage()
        {
            if (_cachedStaticOkImage != null)
            {
                return _cachedStaticOkImage;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(GetOrCreateStaticOkImage);
            }

            lock (_staticOkImageLock)
            {
                if (_cachedStaticOkImage != null)
                {
                    return _cachedStaticOkImage;
                }

                const int width = 1280;
                const int height = 720;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    // Nền tối công nghiệp
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(15, 23, 42)), null, new System.Windows.Rect(0, 0, width, height));

                    // Quầng sáng mờ xung quanh
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(35, 16, 185, 129)), null, new System.Windows.Point(width / 2.0, 310), 210, 210);

                    // Khiên/Vòng tròn màu xanh lá nổi bật
                    var greenBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                    var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(52, 211, 153)), 10);
                    dc.DrawEllipse(greenBrush, borderPen, new System.Windows.Point(width / 2.0, 310), 150, 150);

                    // Chữ "OK" thật to ở giữa
                    var typefaceBold = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);
                    var okText = new FormattedText(
                        "OK",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        150,
                        Brushes.White,
                        1.0);
                    dc.DrawText(okText, new System.Windows.Point((width - okText.Width) / 2.0, 310 - okText.Height / 2.0));

                    // Tiêu đề trạng thái trên cùng
                    var topText = new FormattedText(
                        "⚡ LIVE CONTINUOUS INSPECTION",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        16,
                        new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                        1.0);
                    dc.DrawText(topText, new System.Windows.Point((width - topText.Width) / 2.0, 65));

                    // Nhãn PASS bên dưới
                    var passText = new FormattedText(
                        "CHẤT LƯỢNG ĐẠT (PASS)",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        32,
                        new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                        1.0);
                    dc.DrawText(passText, new System.Windows.Point((width - passText.Width) / 2.0, 500));

                    // Chú thích tối ưu hiệu năng
                    var typefaceRegular = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    var hintText = new FormattedText(
                        "Render Canvas: TẮT (Tối ưu tốc độ tối đa) • Tự động hiển thị chi tiết ảnh khi phát hiện lỗi NG",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        17,
                        new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                        1.0);
                    dc.DrawText(hintText, new System.Windows.Point((width - hintText.Width) / 2.0, 560));
                }

                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                ms.Position = 0;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                _cachedStaticOkImage = bmp;
                return bmp;
            }
        }

        private static BitmapSource? _cachedStaticNgImage;
        private static readonly object _staticNgImageLock = new();

        public static BitmapSource GetOrCreateStaticNgImage()
        {
            if (_cachedStaticNgImage != null)
            {
                return _cachedStaticNgImage;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(GetOrCreateStaticNgImage);
            }

            lock (_staticNgImageLock)
            {
                if (_cachedStaticNgImage != null)
                {
                    return _cachedStaticNgImage;
                }

                const int width = 1280;
                const int height = 720;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    // Nền tối công nghiệp
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(15, 23, 42)), null, new System.Windows.Rect(0, 0, width, height));

                    // Quầng sáng đỏ cảnh báo
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(40, 239, 68, 68)), null, new System.Windows.Point(width / 2.0, 310), 210, 210);

                    // Vòng tròn màu đỏ nổi bật
                    var redBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(248, 113, 113)), 10);
                    dc.DrawEllipse(redBrush, borderPen, new System.Windows.Point(width / 2.0, 310), 150, 150);

                    // Chữ "NG" thật to ở giữa
                    var typefaceBold = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);
                    var ngText = new FormattedText(
                        "NG",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        150,
                        Brushes.White,
                        1.0);
                    dc.DrawText(ngText, new System.Windows.Point((width - ngText.Width) / 2.0, 310 - ngText.Height / 2.0));

                    // Tiêu đề trạng thái trên cùng
                    var topText = new FormattedText(
                        "⛔ PLC STOP • ERROR ACTIVE",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        16,
                        new SolidColorBrush(Color.FromRgb(248, 113, 113)),
                        1.0);
                    dc.DrawText(topText, new System.Windows.Point((width - topText.Width) / 2.0, 65));

                    // Nhãn NG bên dưới
                    var failText = new FormattedText(
                        "PHÁT HIỆN LỖI (NG)",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        32,
                        new SolidColorBrush(Color.FromRgb(248, 113, 113)),
                        1.0);
                    dc.DrawText(failText, new System.Windows.Point((width - failText.Width) / 2.0, 500));

                    // Chú thích trạng thái
                    var typefaceRegular = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    var hintText = new FormattedText(
                        "Render Canvas: TẮT • Trạng thái ảnh thay thế theo nấc đã chọn trên thanh Queue 20 nấc",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        17,
                        new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                        1.0);
                    dc.DrawText(hintText, new System.Windows.Point((width - hintText.Width) / 2.0, 560));
                }

                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                ms.Position = 0;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                _cachedStaticNgImage = bmp;
                return bmp;
            }
        }

        private void SetStaticOkPreview()
        {
            var okImg = GetOrCreateStaticOkImage();
            if (!ReferenceEquals(SelectedNodePreviewImage, okImg))
            {
                SelectedNodePreviewImage = okImg;
            }
            SelectedNodeOverlayItems = null;
            FinalPreviewImage = okImg;
            FinalOverlayItems = null;
            _finalPreviewDirty = false;
        }

        private void SetStaticNgPreview()
        {
            var ngImg = GetOrCreateStaticNgImage();
            if (!ReferenceEquals(SelectedNodePreviewImage, ngImg))
            {
                SelectedNodePreviewImage = ngImg;
            }
            SelectedNodeOverlayItems = null;
            FinalPreviewImage = ngImg;
            FinalOverlayItems = null;
            _finalPreviewDirty = false;
        }

        private bool? TryGetSelectedRecentSlotIsOk()
        {
            int idx = SelectedRecentSlotIndex;
            if (idx < 0 || idx >= 20)
            {
                return null;
            }

            lock (_recentPartsLock)
            {
                if (idx < _recentPartItems.Count)
                {
                    return _recentPartItems[idx].IsOk;
                }
            }

            return null;
        }

        private bool ShouldAllowCanvasRender()
        {
            if (EnableCanvasRendering) return true;
            if (!IsRunningContinuous) return false;
            if (IsPlcStopActive && IsPlcErrorActive) return false;
            if (IsPlcRunActive && !IsPlcErrorActive) return false;
            return _lastRun != null && !_lastRun.Pass;
        }

        /// <summary>
        /// Áp dụng hiển thị ảnh thay thế OK/NG trên preview bên trái khi đang chạy liên tục và bỏ chọn Render Canvas.
        /// Trả về true nếu đã xử lý bằng ảnh thay thế (không cần render canvas); trả về false nếu cần render canvas thật.
        /// </summary>
        internal bool ApplyContinuousNoRenderPreview()
        {
            if (EnableCanvasRendering || !IsRunningContinuous)
            {
                return false;
            }

            // 1. PLC đang STOP và tag ERROR đang ON -> hiển thị ảnh thay thế OK/NG theo đúng nấc đã chọn trên thanh Queue 20 nấc
            if (IsPlcStopActive && IsPlcErrorActive)
            {
                bool? selectedSlotIsOk = TryGetSelectedRecentSlotIsOk();
                bool showOk = selectedSlotIsOk ?? (_lastRun == null || _lastRun.Pass);
                if (showOk)
                {
                    SetStaticOkPreview();
                }
                else
                {
                    SetStaticNgPreview();
                }
                return true;
            }

            // 2. PLC đang RUN và không có lỗi (ERROR OFF) -> hiển thị ảnh thay thế OK của con hàng hiện tại thời gian thực
            if (IsPlcRunActive && !IsPlcErrorActive)
            {
                SetStaticOkPreview();
                return true;
            }

            // 3. Mặc định (chưa kết nối PLC / chưa cấu hình tag trạng thái / IDLE / STOP không lỗi):
            // Pass -> ảnh thay thế OK; NG -> cho phép render canvas lỗi
            if (_lastRun == null || _lastRun.Pass)
            {
                SetStaticOkPreview();
                return true;
            }

            return false;
        }

        private int _isContinuousStatsUpdatePending;

        private void UpdateContinuousStats()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _isContinuousStatsUpdatePending, 1, 0) == 0)
                {
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.DataBind,
                        new Action(() =>
                        {
                            Interlocked.Exchange(ref _isContinuousStatsUpdatePending, 0);
                            UpdateContinuousStats();
                        }));
                }
                return;
            }

            SyncContinuousSummaryMetrics();
            FlushPendingContinuousSlotPreviewIfNeeded();

            int currentQueueCount = _industrialCameraFrameChannel?.Reader?.Count ?? 0;
            if (_queueCurrentCount != currentQueueCount)
            {
                QueueCurrentCount = currentQueueCount;
            }
            else
            {
                UpdateQueueVisuals();
            }

            RequestHandshakeUiUpdate();

            if (!_continuousStopwatch.IsRunning)
            {
                ContinuousElapsedAndSpeedText = "Time: 00:00:00 (0.0 pcs/s • 0 EA/h • 0 EA/day)";
                InstantaneousSpeedText = "0.0";
                if (_plcSessionTimer.IsSessionActive)
                {
                    StopPlcSessionTiming();
                }
                else
                {
                    RefreshPlcSessionTimingProperties(forceToolTipRefresh: false);
                }
                return;
            }

            var elapsed = _continuousStopwatch.Elapsed;
            var elapsedSec = elapsed.TotalSeconds;
            double speedPcs = elapsedSec > 0.05 ? ProcessedImageCount / elapsedSec : 0.0;
            double speedEaHour = speedPcs * 3600.0;
            double speedEaDay = speedEaHour * 24.0;
            ContinuousElapsedAndSpeedText = $"Time: {elapsed:hh\\:mm\\:ss} ({speedPcs:F1} pcs/s • {speedEaHour:N0} EA/h • {speedEaDay:N0} EA/day)";
            UpdatePlcSessionTimingStats();

            // Tính toán tốc độ tức thời (Instantaneous Speed pcs/s) theo rolling window
            double instantSpeed = 0.0;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_instantaneousSpeedLock)
            {
                if (_lastPieceCompletionTimestamp > 0)
                {
                    double secondsSinceLastPiece = (double)(now - _lastPieceCompletionTimestamp) / System.Diagnostics.Stopwatch.Frequency;
                    if (secondsSinceLastPiece <= 1.5 && _instantaneousStopwatchTicks.Count >= 2)
                    {
                        long oldest = _instantaneousStopwatchTicks.Peek();
                        double windowSec = (double)(_lastPieceCompletionTimestamp - oldest) / System.Diagnostics.Stopwatch.Frequency;
                        if (windowSec > 0.001)
                        {
                            instantSpeed = (_instantaneousStopwatchTicks.Count - 1) / windowSec;
                        }
                    }
                    else if (secondsSinceLastPiece <= 1.5 && _instantaneousStopwatchTicks.Count == 1 && LastResult?.Timings?.TotalMs > 0)
                    {
                        instantSpeed = 1000.0 / LastResult.Timings.TotalMs;
                    }
                }
            }
            InstantaneousSpeedText = instantSpeed > 0 ? $"{instantSpeed:F1}" : "0.0";
        }
        public ICommand LoadPreviewImageCommand { get; internal set; }
        public ICommand CaptureCameraImageCommand { get; internal set; }
        public ICommand CaptureAndSaveImageCommand { get; internal set; }
        public ICommand RunFlowCommand { get; internal set; }
        public ICommand RunOnceCommand { get; internal set; }
        public ICommand RunContinuousCommand { get; internal set; }
        public ICommand ManualTriggerCommand { get; internal set; }
        public ICommand RoiSelectedCommand { get; internal set; }
        public ICommand RoiEditedCommand { get; internal set; }
        public ICommand RoiDeletedCommand { get; internal set; }
    
        [ObservableProperty]
        private bool _linePreviewEnabled = true;
        [ObservableProperty]
        private bool _pointEdgePreviewEnabled = true;
        [ObservableProperty]
        private bool _preprocessPreviewEnabled = true;
        [ObservableProperty]
        private bool _showRoisInSelectedPreview = true;
        [ObservableProperty]
        private bool _showRoisInFinalPreview = true;
        [ObservableProperty]
        private bool _showResultOverlay = true;
        [ObservableProperty]
        private bool _enableCanvasRendering = true;
        [ObservableProperty]
        private bool _isOriginalQualityPreview = MatExtensions.UseOriginalQualityPreview;

        partial void OnIsOriginalQualityPreviewChanged(bool value)
        {
            MatExtensions.UseOriginalQualityPreview = value;
            var settingsService = _serviceProvider?.GetService(typeof(GlobalAppSettingsService)) as GlobalAppSettingsService;
            if (settingsService != null)
            {
                settingsService.Settings.UseOriginalQualityPreview = value;
                settingsService.Save();
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnEnableCanvasRenderingChanged(bool value)
        {
            if (!value)
            {
                if (IsRunningContinuous)
                {
                    if (!ApplyContinuousNoRenderPreview())
                    {
                        _finalPreviewDirty = true;
                        RefreshPreviews();
                    }
                }
                else
                {
                    ClearAllPreviewState();
                }
            }
            else
            {
                _finalPreviewDirty = true;
                RefreshPreviews();
            }
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnShowResultOverlayChanged(bool value)
        {
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnShowRoisInSelectedPreviewChanged(bool value)
        {
            if (_showRoisInFinalPreview != value)
            {
                _showRoisInFinalPreview = value;
                OnPropertyChanged(nameof(ShowRoisInFinalPreview));
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnShowRoisInFinalPreviewChanged(bool value)
        {
            if (_showRoisInSelectedPreview != value)
            {
                _showRoisInSelectedPreview = value;
                OnPropertyChanged(nameof(ShowRoisInSelectedPreview));
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnLinePreviewEnabledChanged(bool value)
        {
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnPointEdgePreviewEnabledChanged(bool value)
        {
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnPreprocessPreviewEnabledChanged(bool value)
        {
            // Đổi chế độ xem Global Preprocess => preview Final phải dựng lại bitmap.
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }

    }
}
