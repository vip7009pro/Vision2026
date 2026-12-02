using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.UI.Controls;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Helper dựng ảnh thumbnail debug cho SurfaceCompare (tránh mất điểm trắng nhỏ khi WPF downscale
/// ảnh lớn về 70px) và mở cửa sổ phóng to full-res để soi pixel chi tiết.
/// </summary>
public static class SurfaceCompareDebugImageHelper
{
    private static readonly Dictionary<string, (System.Windows.Window Window, ImageViewerControl Viewer)> _openPopups =
        new(StringComparer.OrdinalIgnoreCase);
    public static ImageSource? ByteToBitmapSource(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Dựng thumbnail hiển thị cho ảnh mặt nạ nhị phân (Diff Thô / Diff Morphed).
    /// Khi ảnh lớn (>200px) mà chỉ có vài pixel trắng, WPF downscale mặc định sẽ trung bình hóa về đen ngòm;
    /// hàm này đếm chính xác số pixel trắng và tô viền halo nổi bật (đỏ/vàng) quanh điểm trắng để không bao giờ bị ẩn.
    /// </summary>
    public static ImageSource? BuildBinaryMaskThumbnail(byte[]? pngBytes, bool isMorphedDiff, out int nonZeroPixels)
    {
        nonZeroPixels = 0;
        if (pngBytes is null || pngBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var mask = Cv2.ImDecode(pngBytes, ImreadModes.Grayscale);
            if (mask.Empty())
            {
                return ByteToBitmapSource(pngBytes);
            }

            nonZeroPixels = Cv2.CountNonZero(mask);
            if (nonZeroPixels == 0)
            {
                return ByteToBitmapSource(pngBytes);
            }

            int maxDim = Math.Max(mask.Width, mask.Height);
            int haloRadius = maxDim > 180 ? Math.Clamp(maxDim / 110, 2, 14) : 1;

            using var halo = new Mat();
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(haloRadius * 2 + 1, haloRadius * 2 + 1));
            Cv2.Dilate(mask, halo, kernel);

            using var vis = new Mat(mask.Rows, mask.Cols, MatType.CV_8UC3, Scalar.Black);
            // Halo nổi bật: Đỏ cho Diff Morphed, Vàng cam cho Diff Thô
            var haloColor = isMorphedDiff ? new Scalar(0, 40, 255) : new Scalar(0, 200, 255);
            vis.SetTo(haloColor, halo);
            // Giữ nguyên pixel trắng thực tế đè lên trên
            vis.SetTo(Scalar.White, mask);

            var bmp = vis.ToBitmapSource();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return ByteToBitmapSource(pngBytes);
        }
    }

    /// <summary>
    /// Mở (hoặc tái sử dụng & đưa lên trên cùng) cửa sổ xem phóng to cho từng loại ảnh debug (key: Template/Current/Binary/Diff).
    /// Tối đa 1 cửa sổ cho mỗi loại ảnh debug (tổng tối đa 4 cửa sổ).
    /// </summary>
    public static void ShowFullResolutionPopup(string popupKey, string title, byte[]? pngBytes, bool isBinaryMask, bool isMorphedDiff)
    {
        if (pngBytes is null || pngBytes.Length == 0)
        {
            return;
        }

        ImageSource? source;
        string extraInfo = string.Empty;
        if (isBinaryMask)
        {
            source = BuildBinaryMaskThumbnail(pngBytes, isMorphedDiff, out int nonZero);
            extraInfo = $" — {nonZero:N0} px trắng";
        }
        else
        {
            source = ByteToBitmapSource(pngBytes);
        }

        if (source is null)
        {
            return;
        }

        string key = string.IsNullOrWhiteSpace(popupKey) ? title : popupKey;
        string fullTitle = $"{title}{extraInfo}";

        if (_openPopups.TryGetValue(key, out var existing))
        {
            if (existing.Window.IsVisible || existing.Window.IsLoaded)
            {
                existing.Window.Title = fullTitle;
                existing.Viewer.ImageSource = source;
                existing.Viewer.ResetView();
                if (existing.Window.WindowState == WindowState.Minimized)
                {
                    existing.Window.WindowState = WindowState.Normal;
                }
                existing.Window.Activate();
                return;
            }

            _openPopups.Remove(key);
        }

        var viewer = new ImageViewerControl
        {
            ImageSource = source
        };

        var win = new System.Windows.Window
        {
            Title = fullTitle,
            Width = 900,
            Height = 650,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Application.Current?.MainWindow,
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1C)),
            Content = viewer
        };

        _openPopups[key] = (win, viewer);
        win.Closed += (_, _) => _openPopups.Remove(key);
        win.Loaded += (_, _) => viewer.ResetView();
        win.Show();
    }
}
