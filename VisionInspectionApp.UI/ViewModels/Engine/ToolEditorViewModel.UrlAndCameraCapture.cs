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
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _fetchingCameraPreviews = new(StringComparer.OrdinalIgnoreCase);
        private void ScheduleAsyncCameraSnapshotFetch(ImageSourceDefinition source)
        {
            var nodeName = source.Name;
            if (string.IsNullOrWhiteSpace(nodeName)) return;
            if (!_fetchingCameraPreviews.TryAdd(nodeName, 0)) return;

            var camIndex = source.CameraIndex;
            var rtspUrl = string.IsNullOrWhiteSpace(source.RtspUrl) ? null : source.RtspUrl;

            Task.Run(async () =>
            {
                try
                {
                    var mat = await _cameraService.CaptureSnapshotAsync(camIndex, rtspUrl);
                    if (mat is not null && !mat.IsDisposed && !mat.Empty())
                    {
                        using (mat)
                        {
                            SetImageSourceCache(nodeName, "camera", mat);
                            if (!IsMultiCameraJob ||
                                string.Equals(ResolveOwningImageSourceForNode(SelectedNode)?.Name, nodeName, StringComparison.OrdinalIgnoreCase))
                            {
                                SetSharedImageForDisplay(mat, source);
                            }
                            UpdateMultiCameraTileFromMat(nodeName, mat, source);
                        }

                        var dispatcher = System.Windows.Application.Current?.Dispatcher;
                        if (dispatcher != null)
                        {
                            await dispatcher.InvokeAsync(() =>
                            {
                                if (IsMultiCameraJob || (SelectedNode is not null && string.Equals(SelectedNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase)))
                                {
                                    // Ảnh vừa thay đổi => cần cập nhật Preview ngay lập tức.
                                    RefreshPreviewsNow();
                                }
                            }, System.Windows.Threading.DispatcherPriority.Render);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Async camera preview fetch exception: {ex.Message}");
                }
                finally
                {
                    _fetchingCameraPreviews.TryRemove(nodeName, out _);
                }
            });
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingUrlDownloads = new(StringComparer.OrdinalIgnoreCase);

        public static string GetUrlImageCacheDirectory()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "UrlImages");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return dir;
        }

        public static string GetUrlImageDiskCachePath(string url)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            byte[] hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url.Trim()));
            string hashStr = Convert.ToHexString(hash);
            string ext = Path.GetExtension(url);
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 5) ext = ".png";
            return Path.Combine(GetUrlImageCacheDirectory(), $"{hashStr}{ext}");
        }

        public Mat? TryLoadUrlImageFromDiskCache(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            try
            {
                // 1. Nếu URL là đường dẫn tệp cục bộ hợp lệ đã tồn tại
                if (File.Exists(url))
                {
                    var m = Cv2.ImRead(url, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 2. Kiểm tra tệp ảnh gốc nét cao teach_image.png trong thư mục tạm thời của Job
                if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                {
                    string jobTeachPng = Path.Combine(CurrentTempWorkingDir, "teach_image.png");
                    if (File.Exists(jobTeachPng) && new FileInfo(jobTeachPng).Length > 0)
                    {
                        var m = Cv2.ImRead(jobTeachPng, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }

                    string fnInTemp = Path.GetFileName(url);
                    if (!string.IsNullOrWhiteSpace(fnInTemp) && !string.Equals(fnInTemp, "teach_preview.jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        string pFn = Path.Combine(CurrentTempWorkingDir, fnInTemp);
                        if (File.Exists(pFn) && new FileInfo(pFn).Length > 0)
                        {
                            var m = Cv2.ImRead(pFn, ImreadModes.Color);
                            if (m != null && !m.Empty()) return m;
                            m?.Dispose();
                        }
                    }
                }

                // 3. Kiểm tra Decoupled Cache ảnh gốc nét cao theo ProductCode: Cache/TeachImages/{ProductCode}_teach.png
                string teachCacheDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "TeachImages");
                if (!string.IsNullOrWhiteSpace(ProductCode))
                {
                    string prdCache = Path.Combine(teachCacheDir, $"{ProductCode}_teach.png");
                    if (File.Exists(prdCache) && new FileInfo(prdCache).Length > 0)
                    {
                        var m = Cv2.ImRead(prdCache, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }

                // 4. Kiểm tra Decoupled Cache ảnh gốc nét cao theo JobName: Cache/TeachImages/{JobName}_teach.png
                if (!string.IsNullOrWhiteSpace(CurrentJobFilePath))
                {
                    string jobName = Path.GetFileNameWithoutExtension(CurrentJobFilePath);
                    if (!string.IsNullOrWhiteSpace(jobName))
                    {
                        string jobCache = Path.Combine(teachCacheDir, $"{jobName}_teach.png");
                        if (File.Exists(jobCache) && new FileInfo(jobCache).Length > 0)
                        {
                            var m = Cv2.ImRead(jobCache, ImreadModes.Color);
                            if (m != null && !m.Empty()) return m;
                            m?.Dispose();
                        }
                    }
                }

                // 5. Kiểm tra Disk Cache riêng của URL: Cache/UrlImages/{hash}.png
                string urlCachePath = GetUrlImageDiskCachePath(url);
                if (File.Exists(urlCachePath) && new FileInfo(urlCachePath).Length > 0)
                {
                    var m = Cv2.ImRead(urlCachePath, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 6. Kiểm tra Disk Cache của JobManagerViewModel: Cache/TeachImages/{hash}.png
                string teachCachePath = JobManagerViewModel.GetDiskCacheFilePath(url);
                if (File.Exists(teachCachePath) && new FileInfo(teachCachePath).Length > 0)
                {
                    var m = Cv2.ImRead(teachCachePath, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 7. Kiểm tra trong thư mục Teaching/{fileName}
                string fileName = Path.GetFileName(url);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    string teachDirPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Teaching", fileName);
                    if (File.Exists(teachDirPath) && new FileInfo(teachDirPath).Length > 0)
                    {
                        var m = Cv2.ImRead(teachDirPath, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }

                // 8. FALLBACK CUỐI CÙNG (Last Resort): Chỉ nạp thumbnail nhẹ teach_preview.jpg nếu không tìm thấy bất kỳ ảnh gốc nét cao nào
                if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                {
                    string jobTeachPreview = Path.Combine(CurrentTempWorkingDir, "teach_preview.jpg");
                    if (File.Exists(jobTeachPreview) && new FileInfo(jobTeachPreview).Length > 0)
                    {
                        var m = Cv2.ImRead(jobTeachPreview, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"TryLoadUrlImageFromDiskCache error: {ex.Message}");
            }

            return null;
        }

        public void SaveUrlImageToDiskCache(string url, byte[] data)
        {
            if (string.IsNullOrWhiteSpace(url) || data == null || data.Length == 0) return;
            try
            {
                // 1. Lưu vào UrlImages cache
                string urlCachePath = GetUrlImageDiskCachePath(url);
                File.WriteAllBytes(urlCachePath, data);

                // 2. Lưu vào TeachImages cache
                string teachCachePath = JobManagerViewModel.GetDiskCacheFilePath(url);
                if (!File.Exists(teachCachePath))
                {
                    File.WriteAllBytes(teachCachePath, data);
                }

                // 3. Nếu có ProductCode, lưu vào Cache/TeachImages/{ProductCode}_teach.png
                if (!string.IsNullOrWhiteSpace(ProductCode))
                {
                    string teachDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "TeachImages");
                    Directory.CreateDirectory(teachDir);
                    string prdCache = Path.Combine(teachDir, $"{ProductCode}_teach.png");
                    File.WriteAllBytes(prdCache, data);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SaveUrlImageToDiskCache error: {ex.Message}");
            }
        }

        public void ScheduleAsyncUrlImageFetch(string nodeName, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            string key = $"{nodeName}_{url.Trim()}";
            if (!_pendingUrlDownloads.TryAdd(key, 0)) return;

            StatusBarText = $"⏳ Đang tải ảnh từ URL: {url}...";

            Task.Run(async () =>
            {
                try
                {
                    var (ok, data, err) = await _remoteServerService.DownloadFileAsync(url).ConfigureAwait(false);
                    if (ok && data != null && data.Length > 0)
                    {
                        SaveUrlImageToDiskCache(url, data);

                        var mat = Cv2.ImDecode(data, ImreadModes.Color);
                        if (mat != null && !mat.Empty())
                        {
                            // ✅ FIX RÒ RỈ: ảnh URL 20MP trước đây không bao giờ được dispose (~60MB mỗi lần tải).
                            // Chuyển quyền sở hữu cho SharedImageContext vừa tránh clone 60MB vừa đảm bảo giải phóng.
                            int matW = mat.Width;
                            int matH = mat.Height;
                            var srcDef = _config?.ImageSources?.FirstOrDefault(x => string.Equals(x.Name, nodeName, StringComparison.OrdinalIgnoreCase));
                            using (mat)
                            {
                                SetImageSourceCache(nodeName, url, mat);
                                if (!IsMultiCameraJob ||
                                    string.Equals(ResolveOwningImageSourceForNode(SelectedNode)?.Name, nodeName, StringComparison.OrdinalIgnoreCase))
                                {
                                    SetSharedImageForDisplay(mat, srcDef);
                                }
                            }

                            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                            {
                                StatusBarText = $"✅ Đã tải và nạp ảnh ({matW}x{matH}) từ Server URL!";
                                // Ảnh vừa tải xong => cập nhật Preview ngay lập tức (không debounce).
                                RefreshPreviewsNow();
                            }, System.Windows.Threading.DispatcherPriority.Render);
                        }
                        else
                        {
                            mat?.Dispose();
                        }
                    }
                    else
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            StatusBarText = $"⚠️ Không thể tải ảnh từ URL: {err}";
                        });
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Async URL image preview fetch exception: {ex.Message}");
                }
                finally
                {
                    _pendingUrlDownloads.TryRemove(key, out _);
                }
            });
        }

        public Mat? LoadImageFromSourceForPreview(ImageSourceDefinition source)
        {
            try
            {
                string? expectedCacheKey = null;
                switch (source.SourceType)
                {
                    case ImageSourceType.File:
                        if (string.IsNullOrWhiteSpace(source.FilePath) || !File.Exists(source.FilePath))
                        {
                            ClearImageSourceCache(source.Name);
                            return null;
                        }
                        expectedCacheKey = source.FilePath;
                        break;
                    case ImageSourceType.Url:
                        if (string.IsNullOrWhiteSpace(source.ImageUrl))
                        {
                            return null;
                        }
                        expectedCacheKey = source.ImageUrl;
                        break;
                    case ImageSourceType.Pdf:
                        if (!string.IsNullOrWhiteSpace(source.PdfRenderedImagePath))
                        {
                            expectedCacheKey = source.PdfRenderedImagePath;
                        }
                        break;
                    case ImageSourceType.Camera:
                        expectedCacheKey = "camera";
                        break;
                    case ImageSourceType.AndroidCamera:
                        expectedCacheKey = "android_camera";
                        break;
                    case ImageSourceType.Folder:
                    default:
                        expectedCacheKey = null;
                        break;
                }

                var cachedMat = GetImageSourceCache(source.Name, expectedCacheKey);
                if (cachedMat is not null && !cachedMat.Empty())
                {
                    return cachedMat;
                }

                if (source.SourceType == ImageSourceType.File)
                {
                    if (!string.IsNullOrWhiteSpace(source.FilePath) && File.Exists(source.FilePath))
                    {
                        System.Diagnostics.Debug.WriteLine($"Loading image from file: {source.FilePath}");
                        var mat = Cv2.ImRead(source.FilePath);
                        if (mat is not null && !mat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.FilePath, mat);
                            return mat;
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Url)
                {
                    if (!string.IsNullOrWhiteSpace(source.ImageUrl))
                    {
                        // 1. Thử nạp từ Disk Cache hoặc thư mục tạm của Job (.job zip)
                        var diskMat = TryLoadUrlImageFromDiskCache(source.ImageUrl);
                        if (diskMat is not null && !diskMat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.ImageUrl, diskMat);
                            return diskMat;
                        }

                        // 2. Tuyệt đối không chặn đồng bộ luồng UI WPF bằng .GetResult(). Kích hoạt tải bất đồng bộ ở background.
                        ScheduleAsyncUrlImageFetch(source.Name, source.ImageUrl);
                        return null;
                    }
                }
                else if (source.SourceType == ImageSourceType.Pdf)
                {
                    // 1. Thử nạp từ ảnh PNG đã render từ bản vẽ PDF nếu có sẵn
                    if (!string.IsNullOrWhiteSpace(source.PdfRenderedImagePath) && File.Exists(source.PdfRenderedImagePath))
                    {
                        var mat = Cv2.ImRead(source.PdfRenderedImagePath);
                        if (mat is not null && !mat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.PdfRenderedImagePath, mat);
                            return mat;
                        }
                    }

                    // 2. Nếu chưa có ảnh render nhưng có tệp PDF, tự động kết xuất ra ảnh theo chế độ cấu hình
                    if (!string.IsNullOrWhiteSpace(source.PdfPath) && File.Exists(source.PdfPath))
                    {
                        try
                        {
                            int page = Math.Max(1, source.PdfPageNumber);
                            string targetDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "PdfImages");
                            if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                            {
                                targetDir = Path.Combine(CurrentTempWorkingDir, "pdf_renders");
                            }
                            string imageFile;
                            if (source.PdfRenderMode == PdfRenderMode.MatchCamera1to1)
                            {
                                double ppm = source.PdfPixelsPerMm > 0.0001 ? source.PdfPixelsPerMm : (_config?.PixelsPerMm ?? 0.0);
                                if (ppm <= 0.001) ppm = 34.2;
                                imageFile = _pdfDocumentService.ConvertPdfToImageFileMatchingCamera(
                                    source.PdfPath,
                                    page,
                                    ppm,
                                    source.PdfFitToCameraCanvas,
                                    source.PdfCameraWidth > 0 ? source.PdfCameraWidth : 5472,
                                    source.PdfCameraHeight > 0 ? source.PdfCameraHeight : 3648,
                                    source.PdfCanvasAlignment,
                                    source.PdfCanvasOffsetX,
                                    source.PdfCanvasOffsetY,
                                    source.PdfRotation,
                                    targetDir);
                            }
                            else
                            {
                                double scale = source.PdfScale > 0 ? source.PdfScale : (300.0 / 72.0);
                                imageFile = _pdfDocumentService.ConvertPdfToImageFile(source.PdfPath, page, scale, targetDir);
                            }
                            source.PdfRenderedImagePath = imageFile;
                            var mat = Cv2.ImRead(imageFile);
                            if (mat is not null && !mat.Empty())
                            {
                                SetImageSourceCache(source.Name, imageFile, mat);
                                return mat;
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[LoadImageFromSourceForPreview] Lỗi kết xuất PDF '{source.PdfPath}': {ex.Message}");
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Folder)
                {
                    if (!string.IsNullOrWhiteSpace(source.FolderPath) && Directory.Exists(source.FolderPath))
                    {
                        var files = Directory.GetFiles(source.FolderPath, "*.*", SearchOption.TopDirectoryOnly).Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f).ToArray();
                        if (files.Length > 0)
                        {
                            var targetFile = files[_folderImageIndex % files.Length];
                            System.Diagnostics.Debug.WriteLine($"Loading image from folder: {targetFile}");
                            var mat = Cv2.ImRead(targetFile);
                            if (mat is not null && !mat.Empty())
                            {
                                SetImageSourceCache(source.Name, targetFile, mat);
                                return mat;
                            }
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Camera)
                {
                    // 1. If camera service is running in live mode, grab latest frame instantly (0ms)
                    if (_cameraService.IsRunning && (!IsMultiCameraJob || _cameraService.CurrentCameraIndex == source.CameraIndex))
                    {
                        var liveMat = _cameraService.TryGetLatestFrameClone();
                        if (liveMat is not null && !liveMat.Empty())
                        {
                            SetImageSourceCache(source.Name, "camera", liveMat);
                            return liveMat;
                        }
                    }

                    // 2. Chỉ fallback _sharedImage khi job 1 camera (Multi-Camera KHÔNG dùng nhầm ảnh của nhánh khác)
                    if (!IsMultiCameraJob)
                    {
                        using var existingSnap = _sharedImage.GetSnapshot();
                        if (existingSnap is not null && !existingSnap.Empty())
                        {
                            var clone = existingSnap.Clone();
                            SetImageSourceCache(source.Name, "camera", clone);
                            return clone;
                        }
                    }

                    // 3. Otherwise, fetch snapshot asynchronously in background so UI thread NEVER blocks
                    ScheduleAsyncCameraSnapshotFetch(source);
                }
                else if (source.SourceType == ImageSourceType.AndroidCamera)
                {
                    // 1. If camera service is running with Android camera, grab latest frame
                    if (_cameraService.IsRunning && _cameraService.ActiveDriver is AndroidCameraDriver)
                    {
                        var liveMat = _cameraService.TryGetLatestFrameClone();
                        if (liveMat is not null && !liveMat.Empty())
                        {
                            SetImageSourceCache(source.Name, "android_camera", liveMat);
                            return liveMat;
                        }
                    }

                    // 2. Chỉ fallback _sharedImage khi job 1 camera
                    if (!IsMultiCameraJob)
                    {
                        using var existingSnap = _sharedImage.GetSnapshot();
                        if (existingSnap is not null && !existingSnap.Empty())
                        {
                            var clone = existingSnap.Clone();
                            SetImageSourceCache(source.Name, "android_camera", clone);
                            return clone;
                        }
                    }

                    // 3. Fetch snapshot asynchronously from Android Camera
                    ScheduleAsyncAndroidCameraSnapshotFetch(source);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Exception in LoadImageFromSourceForPreview: {ex.Message}");
            }

            return null;
        }


    }
}
