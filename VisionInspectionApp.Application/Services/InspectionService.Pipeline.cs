using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;
using ZXing;
using ZXing.Common;
using VisionInspectionApp.Application.Services;

namespace VisionInspectionApp.Application;

public partial class InspectionService
{
    /// <summary>
    /// Bộ đếm thời gian chờ slot của các heavy tool trong MỘT lần Inspect.
    /// Dùng lớp tham chiếu (không dùng biến local) để có thể <c>ref</c> trong lambda đa luồng.
    /// </summary>
    private sealed class ToolWaitCounter
    {
        public long Ticks;
    }

    /// <summary>Đổi số tick của Stopwatch sang mili-giây (làm tròn XUỐNG như các timing khác).</summary>
    private static int TicksToMs(long ticks)
        => (int)Math.Max(0, ticks * 1000L / Stopwatch.Frequency);

    private static readonly ConcurrentDictionary<string, (DateTime LastModified, Mat Mat)> _surfaceCompareTemplateCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ReaderWriterLockSlim _surfaceCompareTemplateCacheLock = new();
    private static readonly ConcurrentDictionary<string, (DateTime LastModified, Mat Mat)> _templateGrayCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ReaderWriterLockSlim _templateGrayCacheLock = new();

    public static void ClearSurfaceCompareTemplateCache(string? filePath = null)
        => ClearGrayscaleMatCache(_surfaceCompareTemplateCache, _surfaceCompareTemplateCacheLock, filePath);

    public static void ClearTemplateGrayCache(string? filePath = null)
        => ClearGrayscaleMatCache(_templateGrayCache, _templateGrayCacheLock, filePath);

    private static void ClearGrayscaleMatCache(
        ConcurrentDictionary<string, (DateTime LastModified, Mat Mat)> cache,
        ReaderWriterLockSlim cacheLock,
        string? filePath)
    {
        cacheLock.EnterWriteLock();
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                foreach (var kvp in cache)
                {
                    try { kvp.Value.Mat?.Dispose(); } catch { }
                }
                cache.Clear();
            }
            else if (cache.TryRemove(filePath, out var cached))
            {
                try { cached.Mat?.Dispose(); } catch { }
            }
        }
        finally
        {
            cacheLock.ExitWriteLock();
        }
    }

    private static Mat? GetCachedGrayscaleMat(
        ConcurrentDictionary<string, (DateTime LastModified, Mat Mat)> cache,
        ReaderWriterLockSlim cacheLock,
        string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(filePath);
            cacheLock.EnterReadLock();
            try
            {
                if (cache.TryGetValue(filePath, out var cached) &&
                    cached.LastModified == lastWrite &&
                    cached.Mat != null &&
                    !cached.Mat.IsDisposed &&
                    !cached.Mat.Empty())
                {
                    return cached.Mat.Clone();
                }
            }
            finally
            {
                cacheLock.ExitReadLock();
            }

            // Đọc giải mã PNG ngoài lock để các luồng khác không bị chặn I/O
            var loaded = Cv2.ImRead(filePath, ImreadModes.Grayscale);
            if (loaded.Empty())
            {
                loaded.Dispose();
                return null;
            }

            Mat? staleMat = null;
            cacheLock.EnterWriteLock();
            try
            {
                if (cache.TryGetValue(filePath, out var existing))
                {
                    if (existing.LastModified == lastWrite && existing.Mat != null && !existing.Mat.IsDisposed && !existing.Mat.Empty())
                    {
                        loaded.Dispose();
                        return existing.Mat.Clone();
                    }
                    staleMat = existing.Mat;
                }

                cache[filePath] = (lastWrite, loaded.Clone());
                return loaded;
            }
            finally
            {
                cacheLock.ExitWriteLock();
                try { staleMat?.Dispose(); } catch { }
            }
        }
        catch
        {
            return null;
        }
    }

    private static Mat? GetCachedSurfaceCompareTemplate(string filePath)
        => GetCachedGrayscaleMat(_surfaceCompareTemplateCache, _surfaceCompareTemplateCacheLock, filePath);

    public InspectionResult Inspect(
        Mat image,
        VisionConfig config,
        DB.Services.IDbManagerService? dbManagerOverride,
        InspectionExecutionOptions? options)
    {
        var effectiveOptions = options ?? InspectionExecutionOptions.Default;
        var effectiveDbManager = dbManagerOverride ?? _dbManager;
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        // Chặn thực thi nếu bản quyền không hợp lệ hoặc hết hạn
        _licenseService?.AssertCanExecuteInspection();

        var result = new InspectionResult();

        var swTotal = Stopwatch.StartNew();

        var matsToDispose = new List<Mat>();
        var matsLock = new object();
        int maxConcurrentHeavyTools = effectiveOptions.MaxConcurrentHeavyToolsOverride is int heavyOverride && heavyOverride > 0
            ? Math.Clamp(heavyOverride, 1, Math.Max(1, Environment.ProcessorCount))
            : PerformanceSettings.Default.ResolveEffectiveMaxConcurrentHeavyTools(Environment.ProcessorCount, activeWorkers: 1, config.MaxConcurrentHeavyTools);
        using var heavyToolGate = new SemaphoreSlim(maxConcurrentHeavyTools, maxConcurrentHeavyTools);
        var flowDiagnostics = VisionDiagnostics.Begin("Inspection");
        // Bộ đếm thời gian chờ slot của các heavy tool (tường minh phần "chờ tool").
        var toolWait = new ToolWaitCounter();

        Task<T> RunHeavyTool<T>(string toolName, Func<T> action) => Task.Run(() =>
        {
            // Đo thời gian tool PHẢI CHỜ slot (semaphore) + độ trễ scheduling của Task.
            // Thời gian này KHÔNG nằm trong stopwatch riêng của từng tool (stopwatch đó chỉ
            // bắt đầu sau khi đã vào được slot) nên trước đây bị "ẩn" khỏi mọi bảng thời gian.
            var swWait = Stopwatch.StartNew();
            heavyToolGate.Wait();
            swWait.Stop();
            Interlocked.Add(ref toolWait.Ticks, swWait.ElapsedTicks);

            var diagnostics = VisionDiagnostics.Begin(toolName);
            try
            {
                return action();
            }
            finally
            {
                diagnostics.CompleteAfterCleanup();
                heavyToolGate.Release();
            }
        });

        try
        {
            // Đo riêng pha hiệu chuẩn + Undistort: đây là thời gian THỰC nằm trong TotalMs
            // nhưng không thuộc bất kỳ tool nào (trước đây bị "ẩn" khỏi bảng thời gian).
            var swCalib = Stopwatch.StartNew();

            ChessboardCalibrationService.EnsureCalibration(config);

            var effectiveCalib = ChessboardCalibrationService.GetEffectiveCalibration(config);
            if (effectiveCalib is not null && effectiveCalib.IsCalibrated &&
                (config.ImageSources?.Any(s => s.EnableUndistort) ?? false))
            {
                var undistorted = ChessboardCalibrationService.Undistort(image, effectiveCalib);
                image = undistorted;
                matsToDispose.Add(undistorted);
            }

            swCalib.Stop();
            result.Timings.CalibrationUndistortMs = (int)Math.Max(0, swCalib.ElapsedMilliseconds);

            // Đo giai đoạn "khởi tạo khung chạy": dựng chỉ mục node/edge, các dictionary tra cứu,
            // Lazy/cache và khai báo local function.
            var swSetup = Stopwatch.StartNew();

            const int guidedRadiusPx = 50;
            var track = _trackByProductCode.GetOrAdd(config.ProductCode ?? string.Empty, _ => new TrackState());

            static Roi IntersectRoi(Roi a, Roi b)
            {
                if (a.Width <= 0 || a.Height <= 0) return new Roi();
                if (b.Width <= 0 || b.Height <= 0) return new Roi();

                var ax2 = a.X + a.Width;
                var ay2 = a.Y + a.Height;
                var bx2 = b.X + b.Width;
                var by2 = b.Y + b.Height;

                var x1 = Math.Max(a.X, b.X);
                var y1 = Math.Max(a.Y, b.Y);
                var x2 = Math.Min(ax2, bx2);
                var y2 = Math.Min(ay2, by2);

                var w = x2 - x1;
                var h = y2 - y1;
                if (w <= 0 || h <= 0) return new Roi();
                return new Roi { X = x1, Y = y1, Width = w, Height = h };
            }

            static Roi ClampRoiToImage(Roi roi, Mat img)
            {
                if (roi.Width <= 0 || roi.Height <= 0) return new Roi();

                var x1 = Math.Clamp(roi.X, 0, Math.Max(0, img.Width - 1));
                var y1 = Math.Clamp(roi.Y, 0, Math.Max(0, img.Height - 1));
                var x2 = Math.Clamp(roi.X + roi.Width, 0, img.Width);
                var y2 = Math.Clamp(roi.Y + roi.Height, 0, img.Height);

                var w = x2 - x1;
                var h = y2 - y1;
                if (w <= 0 || h <= 0) return new Roi();
                return new Roi { X = x1, Y = y1, Width = w, Height = h };
            }

            static Roi WindowRoi(Point2d center, int radius, int templateWidth = 0, int templateHeight = 0)
            {
                // Khi có kích thước template, cửa sổ tìm kiếm dẫn hướng phải đủ lớn để chứa TRỌN template
                // (kể cả khi xoay) cộng thêm biên dịch chuyển ±radius, tránh cắt xén template gây tụt điểm từ lần chạy thứ 2.
                int halfSpan = radius;
                if (templateWidth > 0 && templateHeight > 0)
                {
                    int halfDiag = (int)Math.Ceiling(Math.Sqrt((double)templateWidth * templateWidth + (double)templateHeight * templateHeight) / 2.0);
                    halfSpan = halfDiag + radius;
                }

                var x = (int)Math.Round(center.X - halfSpan);
                var y = (int)Math.Round(center.Y - halfSpan);
                var s = halfSpan * 2;
                return new Roi { X = x, Y = y, Width = s, Height = s };
            }
            var nodesById = (config.ToolGraph?.Nodes ?? new List<ToolGraphNode>())
                .Where(n => !string.IsNullOrWhiteSpace(n.Id))
                .ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

            var imageSourcesByName = (config.ImageSources ?? new List<ImageSourceDefinition>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

            var preprocessNodesByName = (config.PreprocessNodes ?? new List<PreprocessNodeDefinition>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

            var cropNodesByName = (config.Crops ?? new List<CropDefinition>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

            var edges = config.ToolGraph?.Edges ?? new List<ToolGraphEdge>();

            // Default (backward-compatible) processing path (lazy + thread-safe).
            var processedDefault = new Lazy<Mat>(() =>
            {
                // Đo riêng Preprocess toàn ảnh: cũng nằm TRONG TotalMs nhưng không thuộc tool nào
                // (các tool dùng chung ảnh này, nếu gán cho 1 tool sẽ bị tính trùng).
                var swGlobalPre = Stopwatch.StartNew();
                var m = _preprocessor.Run(image, config.Preprocess);
                swGlobalPre.Stop();
                result.Timings.GlobalPreprocessMs = (int)Math.Max(0, swGlobalPre.ElapsedMilliseconds);
                lock (matsLock) matsToDispose.Add(m);
                return m;
            });
            Mat GetProcessedDefault() => processedDefault.Value;

            var preprocessMatCache = new ConcurrentDictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
            var cropMatCache = new ConcurrentDictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);

            var templateCache = new ConcurrentDictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);

            Mat GetTemplateGray(string? templatePath)
            {
                if (string.IsNullOrWhiteSpace(templatePath))
                {
                    return new Mat();
                }

                return templateCache.GetOrAdd(templatePath, p =>
                {
                    var t = effectiveOptions.EnableStaticTemplateCache
                        ? (GetCachedGrayscaleMat(_templateGrayCache, _templateGrayCacheLock, p) ?? new Mat())
                        : Cv2.ImRead(p, ImreadModes.Grayscale);
                    lock (matsLock) matsToDispose.Add(t);
                    return t;
                });
            }

            Mat GetCropNodeOutput(string cropNodeId)
            {
                return cropMatCache.GetOrAdd(cropNodeId, id =>
                {
                    if (!nodesById.TryGetValue(id, out var node)
                        || !string.Equals(node.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                    {
                        return image;
                    }

                    cropNodesByName.TryGetValue(node.RefName ?? string.Empty, out var cropDef);
                    if (cropDef is null || cropDef.CropRoi is null || cropDef.CropRoi.Width <= 0 || cropDef.CropRoi.Height <= 0)
                    {
                        return image;
                    }

                    var inEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, id, StringComparison.OrdinalIgnoreCase)
                                                          && (string.Equals(e.ToPort, "In", StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "Image", StringComparison.OrdinalIgnoreCase)));
                    Mat baseMat = image;
                    if (inEdge is not null && nodesById.TryGetValue(inEdge.FromNodeId, out var fromNode))
                    {
                        if (string.Equals(fromNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = GetPreprocessNodeOutput(fromNode.Id);
                        }
                        else if (string.Equals(fromNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = GetCropNodeOutput(fromNode.Id);
                        }
                        else if (string.Equals(fromNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = image;
                        }
                    }

                    var cropped = CropProcessor.Run(baseMat, cropDef.CropRoi);
                    lock (matsLock) matsToDispose.Add(cropped);
                    return cropped;
                });
            }

            Mat GetPreprocessNodeOutput(string preprocessNodeId)
            {
                return preprocessMatCache.GetOrAdd(preprocessNodeId, id =>
                {
                    if (!nodesById.TryGetValue(id, out var node)
                        || !string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                    {
                        return image;
                    }

                    preprocessNodesByName.TryGetValue(node.RefName ?? string.Empty, out var preDef);
                    var settings = preDef?.Settings ?? new PreprocessSettings();
                    var rois = preDef?.Rois;

                    // Preprocess node input: either raw image or another preprocess/crop output connected to "In" or "Image".
                    var inEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, id, StringComparison.OrdinalIgnoreCase)
                                                          && (string.Equals(e.ToPort, "In", StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "Image", StringComparison.OrdinalIgnoreCase)));
                    Mat baseMat = image;
                    if (inEdge is not null && nodesById.TryGetValue(inEdge.FromNodeId, out var fromNode))
                    {
                        if (string.Equals(fromNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = GetPreprocessNodeOutput(fromNode.Id);
                        }
                        else if (string.Equals(fromNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = GetCropNodeOutput(fromNode.Id);
                        }
                        else if (string.Equals(fromNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = image;
                        }
                    }

                    Point2d? originTeach = null;
                    Point2d? originFound = null;
                    double originAngleDeg = 0.0;
                    if (result.Origin != null && result.Origin.Pass && config.Origin != null)
                    {
                        originTeach = new Point2d(config.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                        var mr = result.Origin.MatchRect;
                        originFound = (mr.Width > 0 && mr.Height > 0)
                            ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                            : new Point2d(result.Origin.Position.X, result.Origin.Position.Y);
                        originAngleDeg = result.Origin.AngleDeg;
                    }

                    var __sw = Stopwatch.StartNew();
                    var m = _preprocessor.Run(baseMat, settings, rois, originTeach, originFound, originAngleDeg);
                    __sw.Stop();
                    if (!string.IsNullOrWhiteSpace(node.RefName))
                    {
                        result.Timings.NodeTimings[node.RefName] = (int)__sw.ElapsedMilliseconds;
                    }
                    lock (matsLock) matsToDispose.Add(m);
                    return m;
                });
            }

            Mat GetNodeOutputImage(string nodeId)
            {
                if (!nodesById.TryGetValue(nodeId, out var node)) return image;
                if (string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    return GetPreprocessNodeOutput(node.Id);
                }
                if (string.Equals(node.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                {
                    return GetCropNodeOutput(node.Id);
                }
                if (string.Equals(node.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    return image;
                }
                
                var inEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, node.Id, StringComparison.OrdinalIgnoreCase)
                                                    && (string.Equals(e.ToPort, "In", StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "Image", StringComparison.OrdinalIgnoreCase)));
                if (inEdge is not null)
                {
                    return GetNodeOutputImage(inEdge.FromNodeId);
                }
                return image;
            }

            (Mat ImageMat, PreprocessSettings Settings) ResolveToolPreprocess(string toolType, string toolRefName)
            {
                var defaultSettings = config.Preprocess;

                var toolNode = nodesById.Values.FirstOrDefault(n =>
                    (string.Equals(n.Type, toolType, StringComparison.OrdinalIgnoreCase) ||
                     (string.Equals(toolType, "Origin", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(n.Type, "BranchOrigin", StringComparison.OrdinalIgnoreCase)))
                    && (string.Equals(toolType, "Origin", StringComparison.OrdinalIgnoreCase) || string.Equals(n.RefName, toolRefName, StringComparison.OrdinalIgnoreCase)));
                if (toolNode is null)
                {
                    return (image, defaultSettings);
                }

                var imageEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, toolNode.Id, StringComparison.OrdinalIgnoreCase));
                
                if (imageEdge is null || !nodesById.TryGetValue(imageEdge.FromNodeId, out var fromNode))
                {
                    return (image, defaultSettings);
                }

                if (string.Equals(fromNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    var ppMat = GetPreprocessNodeOutput(fromNode.Id);
                    return (ppMat, new PreprocessSettings());
                }
                else if (string.Equals(fromNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                {
                    var cropMat = GetCropNodeOutput(fromNode.Id);
                    return (cropMat, defaultSettings);
                }
                else if (string.Equals(fromNode.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
                {
                    var arithMat = GetNodeOutputImage(fromNode.Id);
                    return (arithMat, defaultSettings);
                }
                else if (string.Equals(fromNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    // Direct ImageSource: pass raw image; downstream tools extract ROI first before applying local preprocess.
                    // This eliminates redundant 20 MP full-resolution preprocess computations (~18ms saving).
                    return (image, defaultSettings);
                }

                return (image, defaultSettings);
            }

            (Mat ImageMat, PreprocessSettings? Settings, ImagePreprocessor? Preprocessor) ResolveToolPreprocessForRoiFirst(string toolType, string toolRefName)
            {
                var defaultSettings = config.Preprocess;

                var toolNode = nodesById.Values.FirstOrDefault(n =>
                    (string.Equals(n.Type, toolType, StringComparison.OrdinalIgnoreCase) ||
                     (string.Equals(toolType, "Origin", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(n.Type, "BranchOrigin", StringComparison.OrdinalIgnoreCase)))
                    && (string.Equals(toolType, "Origin", StringComparison.OrdinalIgnoreCase) || string.Equals(n.RefName, toolRefName, StringComparison.OrdinalIgnoreCase)));
                if (toolNode is null)
                {
                    return (image, defaultSettings, _preprocessor);
                }

                var imageEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, toolNode.Id, StringComparison.OrdinalIgnoreCase));
                if (imageEdge is null || !nodesById.TryGetValue(imageEdge.FromNodeId, out var fromNode))
                {
                    return (image, defaultSettings, _preprocessor);
                }

                if (string.Equals(fromNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    // For ROI-first tools (like Caliper and SurfaceCompare), do NOT run preprocess on the full 20MP image!
                    // Instead, extract the source image feed (Crop, ImageSource, or predecessor) and pass the PreprocessSettings
                    // so the tool can run the preprocessor only on its tiny local ROI patch.
                    preprocessNodesByName.TryGetValue(fromNode.RefName ?? string.Empty, out var preDef);
                    var nodeSettings = preDef?.Settings ?? defaultSettings;

                    // Trace upstream of the Preprocess node to get the raw base image (Crop, ImageSource, etc.)
                    var currNode = fromNode;
                    Mat baseMat = image;
                    while (currNode != null)
                    {
                        var inEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, currNode.Id, StringComparison.OrdinalIgnoreCase)
                                                              && (string.IsNullOrWhiteSpace(e.ToPort) || string.Equals(e.ToPort, "In", StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "Image", StringComparison.OrdinalIgnoreCase)));
                        if (inEdge is null || !nodesById.TryGetValue(inEdge.FromNodeId, out var parentNode))
                        {
                            break;
                        }

                        if (string.Equals(parentNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                        {
                            currNode = parentNode;
                            continue;
                        }
                        else if (string.Equals(parentNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = GetCropNodeOutput(parentNode.Id);
                        }
                        else if (string.Equals(parentNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                        {
                            baseMat = image;
                        }
                        else
                        {
                            baseMat = GetNodeOutputImage(parentNode.Id);
                        }
                        break;
                    }

                    return (baseMat, nodeSettings, _preprocessor);
                }
                else if (string.Equals(fromNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                {
                    var cropMat = GetCropNodeOutput(fromNode.Id);
                    return (cropMat, defaultSettings, _preprocessor);
                }
                else if (string.Equals(fromNode.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
                {
                    var arithMat = GetNodeOutputImage(fromNode.Id);
                    return (arithMat, defaultSettings, _preprocessor);
                }
                else if (string.Equals(fromNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    return (image, defaultSettings, _preprocessor);
                }

                return (image, defaultSettings, _preprocessor);
            }

            // 0. Execute BeforeFlow DB Nodes (Read/Write before flow)

            swSetup.Stop();
            result.Timings.FrameworkSetupMs = (int)Math.Max(0, swSetup.ElapsedMilliseconds);
            result.Timings.ToolQueueWaitMs = TicksToMs(Interlocked.Read(ref toolWait.Ticks));

            ExecuteDbNodes(config, result, effectiveDbManager, DbExecutionTiming.BeforeFlow);

            // Origin
            // Origin template (origin.png) is saved from Image 1 (Global Preprocess only).
            // At runtime, both runtime image and template must go through the SAME full pipeline:
            //   Runtime image: Raw → Global Preprocess → Local Preprocess (node) = Image 2
            //   Template:      Image 1 (origin.png) → PreprocessTemplateForMatch(originPre) = Image 2
            // This ensures symmetric comparison in the same "space".
            var (originMat, originPre) = ResolveToolPreprocess("Origin", config.Origin.Name);

            // Nạp/chuyển gray ảnh template Origin — nằm TRONG TotalMs, trước cửa sổ đo Origin.
            var swOriginTempl = Stopwatch.StartNew();
            var originTempl = GetTemplateGray(config.Origin.TemplateImageFile);
            swOriginTempl.Stop();
            result.Timings.OriginTemplateLoadMs = (int)Math.Max(0, swOriginTempl.ElapsedMilliseconds);

            var hasOriginNode = nodesById.Values.Any(n =>
                string.Equals(n.Type, "Origin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n.Type, "BranchOrigin", StringComparison.OrdinalIgnoreCase));
            var hasOriginTemplate = config.Origin != null && !string.IsNullOrWhiteSpace(config.Origin.TemplateImageFile) && config.Origin.TemplateRoi.Width > 0 && config.Origin.TemplateRoi.Height > 0 && originTempl != null && !originTempl.Empty();

            Point2d originTeach;
            Point2d originFound;
            double angleDeg;
            double templateAngleDeg = 0.0;
            double poseAngleDeg = 0.0;
            bool originPass = true;
            MatchResult originMatch = new MatchResult(new Point2d(0, 0), 1.0, 0.0, new Rect());

            if (hasOriginNode && hasOriginTemplate)
            {
                var originDefBase = config.Origin!;
                var originDef = originDefBase;
                var usedGuidedOrigin = false;
                if (effectiveOptions.EnableTracking && track.LastOriginPos is not null)
                {
                    var guide = ClampRoiToImage(WindowRoi(track.LastOriginPos.Value, guidedRadiusPx, originTempl.Width, originTempl.Height), originMat);
                    var shrunk = IntersectRoi(originDefBase.SearchRoi, guide);
                    if (shrunk.Width >= originTempl.Width && shrunk.Height >= originTempl.Height)
                    {
                        usedGuidedOrigin = true;
                        originDef = new PointDefinition
                        {
                            Name = originDefBase.Name,
                            MinScore = originDefBase.MinScore,
                            MatchScoreThreshold = originDefBase.MatchScoreThreshold,
                            TemplateImageFile = originDefBase.TemplateImageFile,
                            TemplateRoi = originDefBase.TemplateRoi,
                            SearchRoi = shrunk,
                            WorldPosition = originDefBase.WorldPosition,
                            OffsetPx = originDefBase.OffsetPx,
                            Algorithm = originDefBase.Algorithm,
                            OriginAlgorithm = originDefBase.OriginAlgorithm,
                            MinAngle = originDefBase.MinAngle,
                            MaxAngle = originDefBase.MaxAngle,
                            AngleStep = originDefBase.AngleStep,
                            EdgePoint = originDefBase.EdgePoint,
                            ShapeModel = originDefBase.ShapeModel,
                            EdgeThresholdMin = originDefBase.EdgeThresholdMin,
                            EdgeThresholdMax = originDefBase.EdgeThresholdMax,
                            MvpAutoThresh = originDefBase.MvpAutoThresh,
                            MvpEdgeThreshold = originDefBase.MvpEdgeThreshold,
                            MvpLengthThreshold = originDefBase.MvpLengthThreshold,
                            MvpMaxPyramidLayers = originDefBase.MvpMaxPyramidLayers,
                            MvpLockOriginCenter = originDefBase.MvpLockOriginCenter,
                            MvpOriginX = originDefBase.MvpOriginX,
                            MvpOriginY = originDefBase.MvpOriginY,
                            MvpEraserMask = originDefBase.MvpEraserMask,
                            MvpDetectionRoiMode = originDefBase.MvpDetectionRoiMode
                        };
                    }
                }

                var tOrigin0 = swTotal.ElapsedMilliseconds;
                var stepDeg = originDef.AngleStep > 0 ? originDef.AngleStep : 1.0;
                originMatch = _matcher.MatchWithRotation(originMat, originDef, originTempl, originPre, originDef.MinAngle, originDef.MaxAngle, stepDeg);
                if (usedGuidedOrigin && originMatch.Score < originDefBase.MatchScoreThreshold)
                {
                    var stepDegBase = originDefBase.AngleStep > 0 ? originDefBase.AngleStep : 1.0;
                    var retry = _matcher.MatchWithRotation(originMat, originDefBase, originTempl, originPre, originDefBase.MinAngle, originDefBase.MaxAngle, stepDegBase);

                    if (retry.Score > originMatch.Score)
                    {
                        originMatch = retry;
                    }
                }
                templateAngleDeg = originMatch.AngleDeg;
                poseAngleDeg = templateAngleDeg - config.Origin.TemplateRoi.Angle;
                originPass = originMatch.Score >= config.Origin.MatchScoreThreshold;
                result.Origin = new PointMatchResult(
                    config.Origin.Name,
                    originMatch.Position,
                    originMatch.MatchRect,
                    originMatch.Score,
                    config.Origin.MatchScoreThreshold,
                    originPass,
                    poseAngleDeg,
                    originMatch.FeaturePoints);
                if (!string.IsNullOrWhiteSpace(result.Origin.Name))
                {
                    result.OriginsByName[result.Origin.Name] = result.Origin;
                }
                
                System.Diagnostics.Debug.WriteLine($"[ORIGIN INSPECT] Tool='{config.Origin.Name ?? "Origin"}', Pass={originPass}, Score={originMatch.Score:F4} (Thr={config.Origin.MatchScoreThreshold:F4}) | Pos_px=({originMatch.Position.X:F2}, {originMatch.Position.Y:F2}), PoseAngle={poseAngleDeg:F2}°, MatchAngle={templateAngleDeg:F2}°");
                if (config.PixelsPerMm > 0 && Math.Abs(config.PixelsPerMm - 1.0) > 1e-6)
                {
                    double pxMm = config.PixelsPerMm;
                    System.Diagnostics.Debug.WriteLine($"[ORIGIN INSPECT] Calibrated Pos_mm=({originMatch.Position.X / pxMm:F3}, {originMatch.Position.Y / pxMm:F3}) (Scale={pxMm:F4} px/mm)");
                }

                result.Timings.OriginMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tOrigin0);
                result.Timings.NodeTimings[config.Origin.Name ?? "Origin"] = result.Timings.OriginMs;

                if (!originPass)
                {
                    // SHORT-CIRCUIT: Origin failed to match. Skip all downstream vision tools immediately.
                    PopulateOriginFailedResults(config, result);
                    result.Pass = false;

                    if (!effectiveOptions.DeferPostFlowSideEffects)
                    {
                        ExecutePlcNodes(config, result, _plcManager);
                        ExecuteDbNodes(config, result, effectiveDbManager, DbExecutionTiming.AfterFlow);
                    }
                    ExecuteImageOutputs(config, result, image, GetNodeOutputImage, nodesById, edges, effectiveOptions);

                    result.Timings.ToolQueueWaitMs = TicksToMs(Interlocked.Read(ref toolWait.Ticks));
                    result.Timings.TotalMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds);
                    return result;
                }

                originTeach = new Point2d(config.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && config.Origin.TemplateRoi.Width > 0)
                {
                    originTeach = new Point2d(config.Origin.TemplateRoi.X + config.Origin.TemplateRoi.Width / 2.0, config.Origin.TemplateRoi.Y + config.Origin.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && config.Origin.SearchRoi.Width > 0)
                {
                    originTeach = new Point2d(config.Origin.SearchRoi.X + config.Origin.SearchRoi.Width / 2.0, config.Origin.SearchRoi.Y + config.Origin.SearchRoi.Height / 2.0);
                }
                originFound = originMatch.Position;
                angleDeg = poseAngleDeg;
            }
            else
            {
                originPass = true;
                templateAngleDeg = 0.0;
                poseAngleDeg = 0.0;
                result.Origin = new PointMatchResult(
                    config.Origin?.Name ?? "Origin",
                    default,
                    default,
                    1.0,
                    config.Origin?.MatchScoreThreshold ?? 0.5,
                    true,
                    0.0,
                    new List<Point2d>());
                result.Timings.OriginMs = 0;
                if (!string.IsNullOrWhiteSpace(config.Origin?.Name))
                {
                    result.Timings.NodeTimings[config.Origin.Name] = 0;
                }

                originTeach = new Point2d(0, 0);
                originFound = new Point2d(0, 0);
                angleDeg = 0.0;
            }

            var tTools0 = swTotal.ElapsedMilliseconds;
            var pointTasks = (config.Points ?? new List<PointDefinition>())
                .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => RunHeavyTool($"Point:{p.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var defBase = TransformPointDefinition(p, originTeach, originFound, angleDeg);
                    var def = defBase;

                    var (matForPoint, preForPoint) = ResolveToolPreprocess("Point", p.Name);

                    // Guided ROI (B): prioritize last known point position; otherwise use expected center from transformed SearchRoi.
                    Point2d center;
                    if (effectiveOptions.EnableTracking && track.LastPointPos.TryGetValue(p.Name, out var lastP))
                    {
                        center = lastP;
                    }
                    else
                    {
                        center = new Point2d(def.SearchRoi.X + def.SearchRoi.Width / 2.0, def.SearchRoi.Y + def.SearchRoi.Height / 2.0);
                    }

                    var guide = ClampRoiToImage(WindowRoi(center, guidedRadiusPx, def.TemplateRoi.Width, def.TemplateRoi.Height), matForPoint);
                    var shrunk = IntersectRoi(def.SearchRoi, guide);
                    if (shrunk.Width >= Math.Max(1, def.TemplateRoi.Width) && shrunk.Height >= Math.Max(1, def.TemplateRoi.Height))
                    {
                        def = new PointDefinition
                        {
                            Name = def.Name,
                            MatchScoreThreshold = def.MatchScoreThreshold,
                            TemplateImageFile = def.TemplateImageFile,
                            TemplateRoi = def.TemplateRoi,
                            SearchRoi = shrunk,
                            WorldPosition = def.WorldPosition,
                            OffsetPx = def.OffsetPx,
                            Algorithm = def.Algorithm,
                            OriginAlgorithm = def.OriginAlgorithm,
                            MinAngle = def.MinAngle,
                            MaxAngle = def.MaxAngle,
                            AngleStep = def.AngleStep,
                            EdgePoint = def.EdgePoint,

                            ShapeModel = def.ShapeModel,
                            EdgeThresholdMin = def.EdgeThresholdMin,
                            EdgeThresholdMax = def.EdgeThresholdMax
                        };
                    }

                    static (bool Found, Point2d Position, double Score, Rect MatchRect) FindPointByEdge(Mat matBgrOrGray, Roi roiTeach, EdgePointSettings ep, Point2d originTeach, Point2d originFound, double angleDeg)
                    {
                        if (matBgrOrGray is null || roiTeach.Width <= 0 || roiTeach.Height <= 0)
                        {
                            return (false, default, 0.0, default);
                        }

                        using var patch = ExtractStraightRoi(matBgrOrGray, roiTeach, originTeach, originFound, angleDeg, out var centerFound);
                        if (patch.Empty())
                        {
                            return (false, default, 0.0, default);
                        }

                        using var patchGrayOwned = patch.Channels() == 1 ? null : patch.CvtColor(ColorConversionCodes.BGR2GRAY);
                        Mat gray = patchGrayOwned ?? patch;

                        var rect = new Rect(0, 0, patch.Width, patch.Height);

                        var stripCount = Math.Clamp(ep.StripCount, 1, 200);
                        var stripWidth = Math.Clamp(ep.StripWidth, 1, Math.Max(1, Math.Min(rect.Width, rect.Height)));
                        var stripLength = Math.Clamp(ep.StripLength, 3, Math.Max(3, Math.Max(rect.Width, rect.Height)));

                        var sumX = 0.0;
                        var sumY = 0.0;
                        var sumG = 0.0;
                        var foundN = 0;

                        static double InterpPeak(double a, double b, double c)
                        {
                            var denom = (a - 2 * b + c);
                            if (Math.Abs(denom) < 1e-12) return 0.0;
                            return 0.5 * (a - c) / denom;
                        }

                        for (var i = 0; i < stripCount; i++)
                        {
                            if (ep.Orientation == CaliperOrientation.Vertical)
                            {
                                var xCenter = (i + 0.5) * rect.Width / stripCount;
                                var x0 = (int)Math.Round(xCenter - stripWidth / 2.0);
                                var y0 = (int)Math.Round((rect.Height - stripLength) / 2.0);
                                var sr = new Rect(x0, y0, stripWidth, stripLength)
                                    .Intersect(new Rect(0, 0, rect.Width, rect.Height));
                                if (sr.Width <= 0 || sr.Height <= 2) continue;

                                using var s = new Mat(gray, sr);
                                using var prof = new Mat();
                                Cv2.Reduce(s, prof, dim: ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_64F);

                                var n = prof.Rows;
                                if (n < 3) continue;

                                var bestIdx = -1;
                                var bestVal = 0.0;
                                for (var y = 1; y < n - 1; y++)
                                {
                                    var v0 = prof.Get<double>(y - 1, 0);
                                    var v1 = prof.Get<double>(y, 0);
                                    var v2 = prof.Get<double>(y + 1, 0);
                                    var g = (v2 - v0) * 0.5;
                                    if (ep.Polarity == EdgePolarity.DarkToLight) { if (g <= 0) continue; }
                                    else if (ep.Polarity == EdgePolarity.LightToDark) { if (g >= 0) continue; g = -g; }
                                    else { g = Math.Abs(g); }

                                    if (g > bestVal)
                                    {
                                        bestVal = g;
                                        bestIdx = y;
                                    }
                                }

                                if (bestIdx < 1 || bestIdx >= n - 1) continue;
                                if (bestVal < ep.MinEdgeStrength) continue;

                                var gL = Math.Abs(prof.Get<double>(bestIdx, 0) - prof.Get<double>(bestIdx - 1, 0));
                                var gC = Math.Abs(prof.Get<double>(bestIdx + 1, 0) - prof.Get<double>(bestIdx - 1, 0)) * 0.5;
                                var gR = Math.Abs(prof.Get<double>(bestIdx + 1, 0) - prof.Get<double>(bestIdx, 0));
                                var sub = InterpPeak(gL, gC, gR);

                                var ySub = bestIdx + sub;
                                var xLocal = sr.X + sr.Width / 2.0;
                                var yLocal = sr.Y + ySub;
                                var ptGlobal = MapToGlobal(new Point2d(xLocal, yLocal), patch.Width, patch.Height, centerFound, angleDeg);

                                sumX += ptGlobal.X;
                                sumY += ptGlobal.Y;
                                sumG += bestVal;
                                foundN++;
                            }
                            else
                            {
                                var yCenter = (i + 0.5) * rect.Height / stripCount;
                                var y0 = (int)Math.Round(yCenter - stripWidth / 2.0);
                                var x0 = (int)Math.Round((rect.Width - stripLength) / 2.0);
                                var sr = new Rect(x0, y0, stripLength, stripWidth)
                                    .Intersect(new Rect(0, 0, rect.Width, rect.Height));
                                if (sr.Width <= 2 || sr.Height <= 0) continue;

                                using var s = new Mat(gray, sr);
                                using var prof = new Mat();
                                Cv2.Reduce(s, prof, dim: ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_64F);

                                var n = prof.Cols;
                                if (n < 3) continue;

                                var bestIdx = -1;
                                var bestVal = 0.0;
                                for (var x = 1; x < n - 1; x++)
                                {
                                    var v0 = prof.Get<double>(0, x - 1);
                                    var v1 = prof.Get<double>(0, x);
                                    var v2 = prof.Get<double>(0, x + 1);
                                    var g = (v2 - v0) * 0.5;
                                    if (ep.Polarity == EdgePolarity.DarkToLight) { if (g <= 0) continue; }
                                    else if (ep.Polarity == EdgePolarity.LightToDark) { if (g >= 0) continue; g = -g; }
                                    else { g = Math.Abs(g); }

                                    if (g > bestVal)
                                    {
                                        bestVal = g;
                                        bestIdx = x;
                                    }
                                }

                                if (bestIdx < 1 || bestIdx >= n - 1) continue;
                                if (bestVal < ep.MinEdgeStrength) continue;

                                var gL = Math.Abs(prof.Get<double>(0, bestIdx) - prof.Get<double>(0, bestIdx - 1));
                                var gC = Math.Abs(prof.Get<double>(0, bestIdx + 1) - prof.Get<double>(0, bestIdx - 1)) * 0.5;
                                var gR = Math.Abs(prof.Get<double>(0, bestIdx + 1) - prof.Get<double>(0, bestIdx));
                                var sub = InterpPeak(gL, gC, gR);

                                var xSub = bestIdx + sub;
                                var xLocal = sr.X + xSub;
                                var yLocal = sr.Y + sr.Height / 2.0;
                                var ptGlobal = MapToGlobal(new Point2d(xLocal, yLocal), patch.Width, patch.Height, centerFound, angleDeg);

                                sumX += ptGlobal.X;
                                sumY += ptGlobal.Y;
                                sumG += bestVal;
                                foundN++;
                            }
                        }

                        if (foundN <= 0)
                        {
                            return (false, default, foundN == 0 ? 0.0 : sumG / foundN, default);
                        }

                        var pos = centerFound;
                        var score = sumG / foundN;
                        var matchRect = new Rect(
                            (int)Math.Round(centerFound.X - roiTeach.Width / 2.0),
                            (int)Math.Round(centerFound.Y - roiTeach.Height / 2.0),
                            roiTeach.Width,
                            roiTeach.Height);
                        return (true, pos, score, matchRect);
                    }

                    Point2d basePos;
                    Rect matchRect;
                    double score;
                    double thr;
                    bool pass;
                    List<Point2d>? featurePoints = null;

                    double detectedAngleDeg = templateAngleDeg;

                    if (p.Algorithm == PointFindAlgorithm.EdgePoint)
                    {
                        var r = FindPointByEdge(matForPoint, p.TemplateRoi, p.EdgePoint, originTeach, originFound, angleDeg);
                        basePos = r.Position;
                        matchRect = r.MatchRect;
                        score = r.Score;
                        thr = p.EdgePoint.MinEdgeStrength;
                        pass = r.Found;
                    }
                    else
                    {
                        var templ = GetTemplateGray(def.TemplateImageFile);
                        MatchResult m;
                        if (p.Algorithm == PointFindAlgorithm.MvpShapeMatch2)
                        {
                            def.OriginAlgorithm = OriginAlgorithm.MvpShapeMatch2;
                            var minA = p.MinAngle != 0 ? p.MinAngle : -15.0;
                            var maxA = p.MaxAngle != 0 ? p.MaxAngle : 15.0;
                            var stepA = p.AngleStep > 0 ? p.AngleStep : 1.0;
                            m = _matcher.MatchWithRotation(matForPoint, def, templ, preForPoint, minA, maxA, stepA);
                        }
                        else if (p.Algorithm == PointFindAlgorithm.MvpShapeMatch
                            || p.Algorithm == PointFindAlgorithm.MvpShapePyramid
                            || p.Algorithm == PointFindAlgorithm.ShapePyramid
                            || p.Algorithm == PointFindAlgorithm.ShapeBased)
                        {
                            def.OriginAlgorithm = OriginAlgorithm.MvpShapeMatch;
                            var minA = p.MinAngle != 0 ? p.MinAngle : -15.0;
                            var maxA = p.MaxAngle != 0 ? p.MaxAngle : 15.0;
                            var stepA = p.AngleStep > 0 ? p.AngleStep : 1.0;
                            m = _matcher.MatchWithRotation(matForPoint, def, templ, preForPoint, minA, maxA, stepA);
                        }
                        else
                        {
                            m = _matcher.MatchWithFixedRotation(matForPoint, def, templ, templateAngleDeg, preForPoint);
                            if (!ReferenceEquals(def, defBase) && m.Score < defBase.MatchScoreThreshold)
                            {
                                var templ2 = GetTemplateGray(defBase.TemplateImageFile);
                                var retry = _matcher.MatchWithFixedRotation(matForPoint, defBase, templ2, templateAngleDeg, preForPoint);
                                if (retry.Score > m.Score)
                                {
                                    m = retry;
                                }
                            }
                        }

                        basePos = m.Position;
                        matchRect = m.MatchRect;
                        score = m.Score;
                        thr = p.MatchScoreThreshold;
                        pass = score >= thr;
                        featurePoints = m.FeaturePoints;
                        if (m.AngleDeg != 0) detectedAngleDeg = m.AngleDeg;
                    }

                    var off = new Point2d(p.OffsetPx.X, p.OffsetPx.Y);
                    var offRot = Rotate(off, new Point2d(0, 0), detectedAngleDeg);
                    var pos = new Point2d(basePos.X + offRot.X, basePos.Y + offRot.Y);
                    __sw.Stop();
                    result.Timings.NodeTimings[p.Name] = (int)__sw.ElapsedMilliseconds;
                    return new PointMatchResult(p.Name, pos, matchRect, score, thr, pass, detectedAngleDeg, featurePoints);
                }))
                .ToArray();

            var lineTasks = (config.Lines ?? new List<LineToolDefinition>())
                .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Name) && l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)
                .Select(l => RunHeavyTool($"Line:{l.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var (matForLine, _) = ResolveToolPreprocess("Line", l.Name);
                    var det = _lineDetector.DetectLongestLine(matForLine, l.SearchRoi, l.Canny1, l.Canny2, l.HoughThreshold, l.MinLineLength, l.MaxLineGap, originTeach, originFound, angleDeg);
                    __sw.Stop(); result.Timings.NodeTimings[l.Name] = (int)__sw.ElapsedMilliseconds; return det with { Name = l.Name };
                }))
                .ToArray();

            var blobTasks = (config.BlobDetections ?? new List<BlobDetectionDefinition>())
                .Where(b => b is not null && !string.IsNullOrWhiteSpace(b.Name) && b.InspectRoi.Width > 0 && b.InspectRoi.Height > 0)
                .Select(b => RunHeavyTool($"Blob:{b.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var (matForBlob, _) = ResolveToolPreprocess("BlobDetection", b.Name);
                    using var crop = ExtractStraightRoi(matForBlob, b.InspectRoi, originTeach, originFound, angleDeg, out var centerFound);
                    var totalAngle = angleDeg + b.InspectRoi.Angle;
                    var effectiveCalib = ChessboardCalibrationService.GetEffectiveCalibration(config);
                    var calibPpm = (effectiveCalib is not null && effectiveCalib.IsCalibrated && effectiveCalib.PixelsPerMm > 0)
                        ? effectiveCalib.PixelsPerMm
                        : ((config.ChessboardCalibration is not null && config.ChessboardCalibration.IsCalibrated && config.ChessboardCalibration.PixelsPerMm > 0)
                            ? config.ChessboardCalibration.PixelsPerMm
                            : config.PixelsPerMm);
                    var isCalibrated = calibPpm > 0 && Math.Abs(calibPpm - 1.0) > 1e-6;
                    var scale = isCalibrated ? calibPpm : 1.0;
                    var blobs = DetectBlobsInCrop(
                        crop,
                        b.InspectRoi,
                        b.Rois,
                        b.Polarity,
                        b.Threshold,
                        b.MinBlobArea,
                        b.MaxBlobArea,
                        centerFound,
                        totalAngle,
                        b.CountingMode,
                        scale,
                        b.MaxBlobWidth,
                        b.MaxBlobLength,
                        b.SpecMode);
                    __sw.Stop();
                    result.Timings.NodeTimings[b.Name] = (int)__sw.ElapsedMilliseconds;

                    var passCount = blobs.Count <= b.MaxAllowedBlobs;

                    double? minDistance = null;
                    int? minBlobA = null;
                    int? minBlobB = null;
                    if (blobs.Count >= 2)
                    {
                        for (var i = 0; i < blobs.Count - 1; i++)
                        {
                            for (var j = i + 1; j < blobs.Count; j++)
                            {
                                var dx = blobs[i].Centroid.X - blobs[j].Centroid.X;
                                var dy = blobs[i].Centroid.Y - blobs[j].Centroid.Y;
                                var distPx = Math.Sqrt(dx * dx + dy * dy);
                                var dist = distPx / scale;
                                if (!minDistance.HasValue || dist < minDistance.Value)
                                {
                                    minDistance = dist;
                                    minBlobA = i;
                                    minBlobB = j;
                                }
                            }
                        }
                    }

                    var passDist = true;
                    if (b.MinBlobDistance > 0 && blobs.Count >= 2)
                    {
                        if (minDistance.HasValue && minDistance.Value < b.MinBlobDistance)
                        {
                            passDist = false;
                        }
                    }

                    var passSize = true;
                    double? maxMeasuredW = null;
                    double? maxMeasuredL = null;
                    List<int>? invalidBlobs = null;
                    var checkSize = b.SpecMode == BlobSpecMode.Millimeter && (b.MaxBlobWidth > 0 || b.MaxBlobLength > 0);

                    for (var i = 0; i < blobs.Count; i++)
                    {
                        var blob = blobs[i];
                        var bw = (b.SpecMode == BlobSpecMode.Millimeter) ? (blob.BoundingBox.Width / scale) : blob.BoundingBox.Width;
                        var bh = (b.SpecMode == BlobSpecMode.Millimeter) ? (blob.BoundingBox.Height / scale) : blob.BoundingBox.Height;
                        var minDim = Math.Min(bw, bh);
                        var maxDim = Math.Max(bw, bh);

                        if (!maxMeasuredW.HasValue || minDim > maxMeasuredW.Value)
                            maxMeasuredW = minDim;
                        if (!maxMeasuredL.HasValue || maxDim > maxMeasuredL.Value)
                            maxMeasuredL = maxDim;

                        if (checkSize)
                        {
                            // Ở chế độ Millimeter, mọi blob lọt qua DetectBlobsInCrop đều là blob vượt quá kích thước cho phép
                            passSize = false;
                            invalidBlobs ??= new List<int>();
                            invalidBlobs.Add(i);
                        }
                    }

                    var pass = passCount && passDist && passSize;
                    return new BlobDetectionResult(
                        b.Name,
                        blobs.Count,
                        blobs,
                        pass,
                        b.MaxAllowedBlobs,
                        b.MinBlobDistance,
                        minDistance,
                        minBlobA,
                        minBlobB,
                        b.MaxBlobWidth,
                        b.MaxBlobLength,
                        maxMeasuredW,
                        maxMeasuredL,
                        invalidBlobs,
                        b.SpecMode);
                }))
                .ToArray();

                var surfaceCompareTasks = (config.SurfaceCompares ?? new List<SurfaceCompareDefinition>())
                    .Where(sc => sc is not null && !string.IsNullOrWhiteSpace(sc.Name) && sc.InspectRoi.Width > 0 && sc.InspectRoi.Height > 0)
                    .Select(sc => RunHeavyTool($"SurfaceCompare:{sc.Name}", () =>
                    {
                        var __sw = System.Diagnostics.Stopwatch.StartNew();
                        var (matForSc, scSettings) = ResolveToolPreprocess("SurfaceCompare", sc.Name);
                        var res = RunSurfaceCompare(matForSc, originTeach, originFound, angleDeg, sc, _preprocessor, scSettings ?? new PreprocessSettings(), effectiveOptions.CaptureDebugImages);
                        __sw.Stop(); result.Timings.NodeTimings[sc.Name] = (int)__sw.ElapsedMilliseconds; return res;
                    }))
                    .ToArray();

                var contourCompareTasks = (config.ContourCompares ?? new List<ContourCompareDefinition>())
                    .Where(cc => cc is not null && !string.IsNullOrWhiteSpace(cc.Name) && ((cc.InspectRoi.Width > 0 && cc.InspectRoi.Height > 0) || (cc.TemplateRoi.Width > 0 && cc.TemplateRoi.Height > 0)))
                    .Select(cc => RunHeavyTool($"ContourCompare:{cc.Name}", () =>
                    {
                        var __sw = System.Diagnostics.Stopwatch.StartNew();
                        var (matForCc, ccSettings) = ResolveToolPreprocess("ContourCompare", cc.Name);
                        var res = RunContourCompare(matForCc, originTeach, originFound, angleDeg, cc, _preprocessor, ccSettings, effectiveOptions.CaptureDebugImages);
                        __sw.Stop(); result.Timings.NodeTimings[cc.Name] = (int)__sw.ElapsedMilliseconds; return res;
                    }))
                    .ToArray();

                var objectCountingTasks = (config.ObjectCountings ?? new List<ObjectCountingDefinition>())
                    .Where(oc => oc is not null && !string.IsNullOrWhiteSpace(oc.Name) && IsObjectCountingActiveInGraph(config, oc.Name) && ((oc.SearchRoi.Width > 0 && oc.SearchRoi.Height > 0) || (oc.TemplateRoi.Width > 0 && oc.TemplateRoi.Height > 0)))
                    .Select(oc => RunHeavyTool($"ObjectCounting:{oc.Name}", () =>
                    {
                        var __sw = System.Diagnostics.Stopwatch.StartNew();
                        var (matForOc, ocSettings) = ResolveToolPreprocess("ObjectCounting", oc.Name);
                        var res = RunObjectCounting(matForOc, originTeach, originFound, angleDeg, oc, _preprocessor, ocSettings);
                        __sw.Stop(); result.Timings.NodeTimings[oc.Name] = (int)__sw.ElapsedMilliseconds; return res;
                    }))
                    .ToArray();


            var colorDiffTasks = (config.ColorDiffs ?? new List<ColorDiffDefinition>())
                .Where(cd => cd is not null && !string.IsNullOrWhiteSpace(cd.Name))
                .Select(cd => RunHeavyTool($"ColorDiff:{cd.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var (matForCd, _) = ResolveToolPreprocess("ColorDiff", cd.Name);
                    var cdTransformed = new ColorDiffDefinition
                    {
                        Name = cd.Name,
                        ImageSourceRef = cd.ImageSourceRef,
                        InspectRoi = TransformRoiKeepSize(cd.InspectRoi, originTeach, originFound, angleDeg),
                        UseRefColor = cd.UseRefColor,
                        RefL = cd.RefL,
                        RefA = cd.RefA,
                        RefB = cd.RefB,
                        RefRoi = TransformRoiKeepSize(cd.RefRoi, originTeach, originFound, angleDeg),
                        MaxDeltaE = cd.MaxDeltaE
                    };
                    var cdRes = ColorDiffProcessor.Run(matForCd, cdTransformed);
                    __sw.Stop();
                    result.Timings.NodeTimings[cd.Name] = (int)__sw.ElapsedMilliseconds;
                    return cdRes;
                }))
                .ToArray();

            var cropTasks = (config.Crops ?? new List<CropDefinition>())
                .Where(cr => cr is not null && !string.IsNullOrWhiteSpace(cr.Name))
                .Select(cr => RunHeavyTool($"Crop:{cr.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var cropNode = nodesById.Values.FirstOrDefault(n => string.Equals(n.Type, "Crop", StringComparison.OrdinalIgnoreCase) && string.Equals(n.RefName, cr.Name, StringComparison.OrdinalIgnoreCase));
                    Mat croppedMat = cropNode is not null ? GetCropNodeOutput(cropNode.Id) : CropProcessor.Run(image, cr.CropRoi);
                    __sw.Stop();
                    result.Timings.NodeTimings[cr.Name] = (int)__sw.ElapsedMilliseconds;
                    return new CropResult(cr.Name, croppedMat is not null && !croppedMat.Empty(), croppedMat?.Width ?? 0, croppedMat?.Height ?? 0);
                }))
                .ToArray();

            var imgArithmeticTasks = (config.ImgArithmetics ?? new List<ImgArithmeticDefinition>())
                .Where(ari => ari is not null && !string.IsNullOrWhiteSpace(ari.Name))
                .Select(ari => RunHeavyTool($"ImgArithmetic:{ari.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    using var resMat = ImgArithmeticProcessor.Run(image, image, ari);
                    __sw.Stop();
                    result.Timings.NodeTimings[ari.Name] = (int)__sw.ElapsedMilliseconds;
                    return new ImgArithmeticResult(ari.Name, !resMat.Empty(), ari.Op, resMat.Width, resMat.Height);
                }))
                .ToArray();

            var lpdTasks = (config.LinePairDetections ?? new List<LinePairDetectionDefinition>())
                .Where(lpd => lpd is not null && !string.IsNullOrWhiteSpace(lpd.Name) && lpd.SearchRoi.Width > 0 && lpd.SearchRoi.Height > 0)
                .Select(lpd => RunHeavyTool($"LinePair:{lpd.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var (matForLpd, _) = ResolveToolPreprocess("LinePairDetection", lpd.Name);
                    var top = _lineDetector.DetectTopLines(matForLpd, lpd.SearchRoi, lpd.Canny1, lpd.Canny2, lpd.HoughThreshold, lpd.MinLineLength, lpd.MaxLineGap, topN: 2, originTeach, originFound, angleDeg);
                    if (top.Count < 2)
                    {
                        __sw.Stop(); result.Timings.NodeTimings[lpd.Name] = (int)__sw.ElapsedMilliseconds; return new LinePairDetectionResult(
                            lpd.Name,
                            Found: false,
                            default, default, default, default,
                            double.NaN,
                            lpd.Nominal,
                            lpd.TolerancePlus,
                            lpd.ToleranceMinus,
                            Pass: false,
                            default,
                            default);
                    }

                    var l1 = top[0];
                    var l2 = top[1];
                    var (distPx, ca, cb) = Geometry2D.SegmentToSegmentDistance(l1.P1, l1.P2, l2.P1, l2.P2);
                    var value = (config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(ca, cb, config.GetEffectivePpmX(), config.GetEffectivePpmY()) : (config.PixelsPerMm > 0 ? distPx / config.PixelsPerMm : distPx);
                    var pass = value >= (lpd.Nominal - lpd.ToleranceMinus) && value <= (lpd.Nominal + lpd.TolerancePlus);

                    __sw.Stop(); result.Timings.NodeTimings[lpd.Name] = (int)__sw.ElapsedMilliseconds; return new LinePairDetectionResult(
                        lpd.Name,
                        Found: true,
                        l1.P1, l1.P2,
                        l2.P1, l2.P2,
                        value,
                        lpd.Nominal,
                        lpd.TolerancePlus,
                        lpd.ToleranceMinus,
                        pass,
                        ca,
                        cb);
                }))
                .ToArray();

            var caliperTasks = (config.Calipers ?? new List<CaliperDefinition>())
                .Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Name) && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                .Select(c => RunHeavyTool($"Caliper:{c.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var roi = TransformRoiKeepSize(c.SearchRoi, originTeach, originFound, angleDeg);
                    var (matForCal, calSettings, calPreprocessor) = ResolveToolPreprocessForRoiFirst("Caliper", c.Name);
                    var res = VisionEngine.CaliperDetector.Detect(matForCal, c, originTeach, originFound, angleDeg, calPreprocessor, calSettings);
                    __sw.Stop(); result.Timings.NodeTimings[c.Name] = (int)__sw.ElapsedMilliseconds; return res;
                }))
                .ToArray();

            static EdgePairDetectResult DetectEdgePair(Mat matBgrOrGray, Roi roiTeach, EdgePairDetectDefinition def, double pixelsPerMm, Point2d originTeach, Point2d originFound, double angleDeg, double pixelsPerMmX = 0, double pixelsPerMmY = 0)
            {
                if (matBgrOrGray is null || roiTeach.Width <= 0 || roiTeach.Height <= 0)
                {
                    return new EdgePairDetectResult(def.Name, Found: false, default, default, default, default, double.NaN, def.Nominal, def.TolerancePlus, def.ToleranceMinus, Pass: false, default, default,
                        new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>());
                }

                using var patch = ExtractStraightRoi(matBgrOrGray, roiTeach, originTeach, originFound, angleDeg, out var centerFound);
                if (patch.Empty())
                {
                    return new EdgePairDetectResult(def.Name, Found: false, default, default, default, default, double.NaN, def.Nominal, def.TolerancePlus, def.ToleranceMinus, Pass: false, default, default,
                        new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>());
                }

                using var patchGrayOwned = patch.Channels() == 1 ? null : patch.CvtColor(ColorConversionCodes.BGR2GRAY);
                Mat gray = patchGrayOwned ?? patch;

                var rect = new Rect(0, 0, patch.Width, patch.Height);

                var stripCount = Math.Clamp(def.StripCount, 1, 200);
                var scanLength = def.Orientation == CaliperOrientation.Vertical ? rect.Height : rect.Width;
                var orthogonalSize = def.Orientation == CaliperOrientation.Vertical ? rect.Width : rect.Height;
                var stripWidth = Math.Clamp(def.StripWidth, 1, Math.Max(1, orthogonalSize));
                var stripLength = Math.Clamp(def.StripLength, 3, Math.Max(3, scanLength));
                var minSep = Math.Clamp(def.MinEdgeSeparationPx, 1, Math.Max(1, Math.Max(rect.Width, rect.Height)));

                var e1 = new List<CaliperEdgePoint>(stripCount);
                var e2 = new List<CaliperEdgePoint>(stripCount);

                static double InterpPeak(double a, double b, double c)
                {
                    var denom = (a - 2 * b + c);
                    if (Math.Abs(denom) < 1e-12) return 0.0;
                    return 0.5 * (a - c) / denom;
                }

                for (var i = 0; i < stripCount; i++)
                {
                    if (def.Orientation == CaliperOrientation.Vertical)
                    {
                        var xCenter = (i + 0.5) * rect.Width / stripCount;
                        var x0 = (int)Math.Round(xCenter - stripWidth / 2.0);
                        var y0 = (int)Math.Round((rect.Height - stripLength) / 2.0);
                        var sr = new Rect(x0, y0, stripWidth, stripLength)
                            .Intersect(new Rect(0, 0, rect.Width, rect.Height));
                        if (sr.Width <= 0 || sr.Height <= 2) continue;

                        using var s = new Mat(gray, sr);
                        using var prof = new Mat();
                        Cv2.Reduce(s, prof, dim: ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_64F);
                        var n = prof.Rows;
                        if (n < 3) continue;

                        double Sm(int y)
                        {
                            var y0 = Math.Max(0, y - 1);
                            var y1 = Math.Max(0, Math.Min(n - 1, y));
                            var y2 = Math.Min(n - 1, y + 1);
                            return (prof.Get<double>(y0, 0) + prof.Get<double>(y1, 0) + prof.Get<double>(y2, 0)) / 3.0;
                        }

                        var candidates = new List<(int idx, double g)>(n);
                        var maxG = 0.0;
                        for (var y = 1; y < n - 1; y++)
                        {
                            var v0 = Sm(y - 1);
                            var v2 = Sm(y + 1);
                            var g = (v2 - v0) * 0.5;
                            if (def.Polarity == EdgePolarity.DarkToLight) { if (g <= 0) continue; }
                            else if (def.Polarity == EdgePolarity.LightToDark) { if (g >= 0) continue; g = -g; }
                            else { g = Math.Abs(g); }

                            if (g > maxG) maxG = g;
                            candidates.Add((y, g));
                        }

                        if (candidates.Count < 2) continue;

                        var effMin = Math.Max(0.0, Math.Min(def.MinEdgeStrength, maxG * 0.5));
                        candidates.Sort((a, b) => b.g.CompareTo(a.g));
                        if (candidates.Count > 40) candidates.RemoveRange(40, candidates.Count - 40);

                        var bestA = (-1, 0.0);
                        var bestB = (-1, 0.0);
                        var bestScore = double.NegativeInfinity;
                        for (var a = 0; a < candidates.Count; a++)
                        {
                            for (var b = a + 1; b < candidates.Count; b++)
                            {
                                var candA = candidates[a];
                                var candB = candidates[b];
                                if (Math.Abs(candA.idx - candB.idx) < minSep) continue;
                                var score = candA.g + candB.g;
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    bestA = candA;
                                    bestB = candB;
                                }
                            }
                        }

                        if (bestA.Item1 < 1 || bestB.Item1 < 1) continue;
                        if (bestA.Item2 < effMin || bestB.Item2 < effMin) continue;

                        var idxA = bestA.Item1;
                        var idxB = bestB.Item1;
                        var valA = bestA.Item2;
                        var valB = bestB.Item2;
                        if (idxA > idxB)
                        {
                            (idxA, idxB) = (idxB, idxA);
                            (valA, valB) = (valB, valA);
                        }

                        double SubAt(int idx)
                        {
                            var gL = Math.Abs(prof.Get<double>(idx, 0) - prof.Get<double>(idx - 1, 0));
                            var gC = Math.Abs(prof.Get<double>(idx + 1, 0) - prof.Get<double>(idx - 1, 0)) * 0.5;
                            var gR = Math.Abs(prof.Get<double>(idx + 1, 0) - prof.Get<double>(idx, 0));
                            return InterpPeak(gL, gC, gR);
                        }

                        var ySubA = idxA + SubAt(idxA);
                        var ySubB = idxB + SubAt(idxB);
                        var xLocal = rect.X + sr.X + sr.Width / 2.0;
                        var ptA = MapToGlobal(new Point2d(xLocal, rect.Y + sr.Y + ySubA), patch.Width, patch.Height, centerFound, angleDeg);
                        var ptB = MapToGlobal(new Point2d(xLocal, rect.Y + sr.Y + ySubB), patch.Width, patch.Height, centerFound, angleDeg);
                        e1.Add(new CaliperEdgePoint(ptA.X, ptA.Y, valA));
                        e2.Add(new CaliperEdgePoint(ptB.X, ptB.Y, valB));
                    }
                    else
                    {
                        var yCenter = (i + 0.5) * rect.Height / stripCount;
                        var y0 = (int)Math.Round(yCenter - stripWidth / 2.0);
                        var x0 = (int)Math.Round((rect.Width - stripLength) / 2.0);
                        var sr = new Rect(x0, y0, stripLength, stripWidth)
                            .Intersect(new Rect(0, 0, rect.Width, rect.Height));
                        if (sr.Width <= 2 || sr.Height <= 0) continue;

                        using var s = new Mat(gray, sr);
                        using var prof = new Mat();
                        Cv2.Reduce(s, prof, dim: ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_64F);
                        var n = prof.Cols;
                        if (n < 3) continue;

                        double Sm(int x)
                        {
                            var x0 = Math.Max(0, x - 1);
                            var x1 = Math.Max(0, Math.Min(n - 1, x));
                            var x2 = Math.Min(n - 1, x + 1);
                            return (prof.Get<double>(0, x0) + prof.Get<double>(0, x1) + prof.Get<double>(0, x2)) / 3.0;
                        }

                        var candidates = new List<(int idx, double g)>(n);
                        var maxG = 0.0;
                        for (var x = 1; x < n - 1; x++)
                        {
                            var v0 = Sm(x - 1);
                            var v2 = Sm(x + 1);
                            var g = (v2 - v0) * 0.5;
                            if (def.Polarity == EdgePolarity.DarkToLight) { if (g <= 0) continue; }
                            else if (def.Polarity == EdgePolarity.LightToDark) { if (g >= 0) continue; g = -g; }
                            else { g = Math.Abs(g); }

                            if (g > maxG) maxG = g;
                            candidates.Add((x, g));
                        }

                        if (candidates.Count < 2) continue;

                        var effMin = Math.Max(0.0, Math.Min(def.MinEdgeStrength, maxG * 0.5));
                        candidates.Sort((a, b) => b.g.CompareTo(a.g));
                        if (candidates.Count > 40) candidates.RemoveRange(40, candidates.Count - 40);

                        var bestA = (-1, 0.0);
                        var bestB = (-1, 0.0);
                        var bestScore = double.NegativeInfinity;
                        for (var a = 0; a < candidates.Count; a++)
                        {
                            for (var b = a + 1; b < candidates.Count; b++)
                            {
                                var candA = candidates[a];
                                var candB = candidates[b];
                                if (Math.Abs(candA.idx - candB.idx) < minSep) continue;
                                var score = candA.g + candB.g;
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    bestA = candA;
                                    bestB = candB;
                                }
                            }
                        }

                        if (bestA.Item1 < 1 || bestB.Item1 < 1) continue;
                        if (bestA.Item2 < effMin || bestB.Item2 < effMin) continue;

                        var idxA = bestA.Item1;
                        var idxB = bestB.Item1;
                        var valA = bestA.Item2;
                        var valB = bestB.Item2;
                        if (idxA > idxB)
                        {
                            (idxA, idxB) = (idxB, idxA);
                            (valA, valB) = (valB, valA);
                        }

                        double SubAt(int idx)
                        {
                            var gL = Math.Abs(prof.Get<double>(0, idx) - prof.Get<double>(0, idx - 1));
                            var gC = Math.Abs(prof.Get<double>(0, idx + 1) - prof.Get<double>(0, idx - 1)) * 0.5;
                            var gR = Math.Abs(prof.Get<double>(0, idx + 1) - prof.Get<double>(0, idx));
                            return InterpPeak(gL, gC, gR);
                        }

                        var xSubA = idxA + SubAt(idxA);
                        var xSubB = idxB + SubAt(idxB);
                        var yLocal = rect.Y + sr.Y + sr.Height / 2.0;
                        var ptA = MapToGlobal(new Point2d(rect.X + sr.X + xSubA, yLocal), patch.Width, patch.Height, centerFound, angleDeg);
                        var ptB = MapToGlobal(new Point2d(rect.X + sr.X + xSubB, yLocal), patch.Width, patch.Height, centerFound, angleDeg);
                        e1.Add(new CaliperEdgePoint(ptA.X, ptA.Y, valA));
                        e2.Add(new CaliperEdgePoint(ptB.X, ptB.Y, valB));
                    }
                }

                if (e1.Count < 2 || e2.Count < 2)
                {
                    return new EdgePairDetectResult(def.Name, Found: false, default, default, default, default, double.NaN, def.Nominal, def.TolerancePlus, def.ToleranceMinus, Pass: false, default, default, e1, e2);
                }

                static (Point2d p1, Point2d p2) FitLineFromPoints(List<CaliperEdgePoint> pts)
                {
                    var meanX = pts.Average(p => p.X);
                    var meanY = pts.Average(p => p.Y);
                    var sxx = 0.0;
                    var syy = 0.0;
                    var sxy = 0.0;
                    foreach (var p in pts)
                    {
                        var dx = p.X - meanX;
                        var dy = p.Y - meanY;
                        sxx += dx * dx;
                        syy += dy * dy;
                        sxy += dx * dy;
                    }
                    var theta = 0.5 * Math.Atan2(2 * sxy, (sxx - syy));
                    var dir = new Point2d(Math.Cos(theta), Math.Sin(theta));
                    var minT = double.PositiveInfinity;
                    var maxT = double.NegativeInfinity;
                    foreach (var p in pts)
                    {
                        var t = (p.X - meanX) * dir.X + (p.Y - meanY) * dir.Y;
                        if (t < minT) minT = t;
                        if (t > maxT) maxT = t;
                    }
                    return (new Point2d(meanX + minT * dir.X, meanY + minT * dir.Y), new Point2d(meanX + maxT * dir.X, meanY + maxT * dir.Y));
                }

                var (l1p1, l1p2) = FitLineFromPoints(e1);
                var (l2p1, l2p2) = FitLineFromPoints(e2);
                var (distPx, ca, cb) = Geometry2D.SegmentToSegmentDistance(l1p1, l1p2, l2p1, l2p2);
                var value = (pixelsPerMmX > 0.0001 || pixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(ca, cb, pixelsPerMmX, pixelsPerMmY) : (pixelsPerMm > 0 ? distPx / pixelsPerMm : distPx);
                var pass = value >= (def.Nominal - def.ToleranceMinus) && value <= (def.Nominal + def.TolerancePlus);

                return new EdgePairDetectResult(def.Name, Found: true, l1p1, l1p2, l2p1, l2p2, value, def.Nominal, def.TolerancePlus, def.ToleranceMinus, pass, ca, cb, e1, e2);
            }

            static CircleFinderResult DetectCircle(Mat matBgrOrGray, Roi roi, CircleFinderDefinition def)
            {
                var name = def.Name ?? string.Empty;
                if (matBgrOrGray is null || matBgrOrGray.Empty() || roi.Width <= 0 || roi.Height <= 0)
                {
                    return new CircleFinderResult(name, Found: false, default, 0.0, 0.0);
                }

                if (def.Algorithm == CircleFindAlgorithm.RadialCaliper)
                {
                    var stripCount = Math.Clamp(def.StripCount > 0 ? def.StripCount : 32, 4, 360);
                    var stripWidth = Math.Max(1, def.StripWidth > 0 ? def.StripWidth : 10);
                    var stripLength = Math.Max(5, def.StripLength > 0 ? def.StripLength : 40);
                    var minEdgeStrength = Math.Max(1, def.MinEdgeStrength);

                    var centerEst = new Point2d(roi.X + roi.Width / 2.0, roi.Y + roi.Height / 2.0);
                    var nominalR = (roi.Width + roi.Height) / 4.0;

                    var halfL = stripLength / 2.0;
                    var halfW = stripWidth / 2.0;
                    var startAngleRad = def.MinAngleDeg * Math.PI / 180.0;
                    var endAngleRad = def.MaxAngleDeg * Math.PI / 180.0;
                    if (Math.Abs(endAngleRad - startAngleRad) < 1e-4) endAngleRad = startAngleRad + 2.0 * Math.PI;
                    var sweepRad = endAngleRad - startAngleRad;
                    var angleStep = sweepRad / stripCount;

                    var detectedPoints = new List<Point2d>();

                    using var grayOwnedLoc = matBgrOrGray.Channels() == 1 ? null : matBgrOrGray.CvtColor(ColorConversionCodes.BGR2GRAY);
                    Mat grayMat = grayOwnedLoc ?? matBgrOrGray;

                    byte SampleBilinear(double x, double y)
                    {
                        var ix = (int)Math.Floor(x);
                        var iy = (int)Math.Floor(y);
                        if (ix < 0 || ix >= grayMat.Cols - 1 || iy < 0 || iy >= grayMat.Rows - 1)
                        {
                            if (ix >= 0 && ix < grayMat.Cols && iy >= 0 && iy < grayMat.Rows)
                                return grayMat.At<byte>(iy, ix);
                            return 0;
                        }

                        var fx = x - ix;
                        var fy = y - iy;
                        var v00 = grayMat.At<byte>(iy, ix);
                        var v10 = grayMat.At<byte>(iy, ix + 1);
                        var v01 = grayMat.At<byte>(iy + 1, ix);
                        var v11 = grayMat.At<byte>(iy + 1, ix + 1);
                        var top = v00 + fx * (v10 - v00);
                        var bottom = v01 + fx * (v11 - v01);
                        return (byte)Math.Clamp(top + fy * (bottom - top), 0, 255);
                    }

                    for (var i = 0; i < stripCount; i++)
                    {
                        var angle = startAngleRad + (i + 0.5) * angleStep;
                        var ux = Math.Cos(angle);
                        var uy = Math.Sin(angle);
                        var vx = -uy;
                        var vy = ux;

                        var radialSamples = stripLength + 1;
                        var profile = new double[radialSamples];
                        var widthStepCount = Math.Max(1, stripWidth);

                        for (var rIdx = 0; rIdx < radialSamples; rIdx++)
                        {
                            var rOffset = -halfL + (rIdx * stripLength / Math.Max(1, radialSamples - 1));
                            var sampleCenterPt = new Point2d(centerEst.X + (nominalR + rOffset) * ux, centerEst.Y + (nominalR + rOffset) * uy);
                            double sumVal = 0;
                            for (var wIdx = 0; wIdx < widthStepCount; wIdx++)
                            {
                                var wOffset = -halfW + (wIdx * stripWidth / Math.Max(1, widthStepCount - 1));
                                sumVal += SampleBilinear(sampleCenterPt.X + wOffset * vx, sampleCenterPt.Y + wOffset * vy);
                            }
                            profile[rIdx] = sumVal / widthStepCount;
                        }

                        var deriv = new double[radialSamples];
                        for (var rIdx = 1; rIdx < radialSamples - 1; rIdx++) deriv[rIdx] = (profile[rIdx + 1] - profile[rIdx - 1]) / 2.0;

                        int bestIdx = -1;
                        double bestVal = 0;
                        for (var rIdx = 1; rIdx < radialSamples - 1; rIdx++)
                        {
                            var dVal = deriv[rIdx];
                            bool isCandidate = def.Polarity switch { EdgePolarity.LightToDark => dVal < -minEdgeStrength, EdgePolarity.DarkToLight => dVal > minEdgeStrength, _ => Math.Abs(dVal) > minEdgeStrength };
                            if (!isCandidate) continue;

                            if (def.EdgeSelection == EdgeSelection.First)
                            {
                                bestIdx = rIdx;
                                bestVal = dVal;
                                break;
                            }
                            if (def.EdgeSelection == EdgeSelection.Last)
                            {
                                bestIdx = rIdx;
                                bestVal = dVal;
                            }
                            else
                            {
                                if (Math.Abs(dVal) > Math.Abs(bestVal)) { bestIdx = rIdx; bestVal = dVal; }
                            }
                        }

                        if (bestIdx > 0 && bestIdx < radialSamples - 1)
                        {
                            var subOffset = (Math.Abs(deriv[bestIdx - 1] - 2.0 * deriv[bestIdx] + deriv[bestIdx + 1]) < 1e-6) ? 0 : (deriv[bestIdx - 1] - deriv[bestIdx + 1]) / (2.0 * (deriv[bestIdx - 1] - 2.0 * deriv[bestIdx] + deriv[bestIdx + 1]));
                            var finalR = -halfL + ((bestIdx + Math.Clamp(subOffset, -0.9, 0.9)) * stripLength / Math.Max(1, radialSamples - 1));
                            detectedPoints.Add(new Point2d(centerEst.X + (nominalR + finalR) * ux, centerEst.Y + (nominalR + finalR) * uy));
                        }
                    }

                    if (detectedPoints.Count < 3) return new CircleFinderResult(name, Found: false, default, 0.0, 0.0);

                    var rnd = new Random(name.GetHashCode());
                    var bestInlierCount = -1;
                    Point2d circleCenter = centerEst;
                    double bestRadius = nominalR;
                    for (var iter = 0; iter < 100; iter++)
                    {
                        var p1 = detectedPoints[rnd.Next(detectedPoints.Count)];
                        var p2 = detectedPoints[rnd.Next(detectedPoints.Count)];
                        var p3 = detectedPoints[rnd.Next(detectedPoints.Count)];
                        var d = 2.0 * (p1.X * (p2.Y - p3.Y) + p2.X * (p3.Y - p1.Y) + p3.X * (p1.Y - p2.Y));
                        if (Math.Abs(d) < 1e-9) continue;
                        var c = new Point2d(((p1.X * p1.X + p1.Y * p1.Y) * (p2.Y - p3.Y) + (p2.X * p2.X + p2.Y * p2.Y) * (p3.Y - p1.Y) + (p3.X * p3.X + p3.Y * p3.Y) * (p1.Y - p2.Y)) / d,
                                            ((p1.X * p1.X + p1.Y * p1.Y) * (p3.X - p2.X) + (p2.X * p2.X + p2.Y * p2.Y) * (p1.X - p3.X) + (p3.X * p3.X + p3.Y * p3.Y) * (p2.X - p1.X)) / d);
                        var r = Math.Sqrt((c.X - p1.X) * (c.X - p1.X) + (c.Y - p1.Y) * (c.Y - p1.Y));
                        var inlCount = detectedPoints.Count(p => Math.Abs(Math.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y)) - r) <= 3.0);
                        if (inlCount > bestInlierCount) { bestInlierCount = inlCount; circleCenter = c; bestRadius = r; }
                    }
                    return new CircleFinderResult(name, bestInlierCount >= 3, circleCenter, bestRadius, bestInlierCount / (double)stripCount);
                }

                var rect = new Rect(roi.X, roi.Y, roi.Width, roi.Height).Intersect(new Rect(0, 0, matBgrOrGray.Width, matBgrOrGray.Height));
                if (rect.Width <= 2 || rect.Height <= 2) return new CircleFinderResult(name, Found: false, default, 0.0, 0.0);
                using var crop = new Mat(matBgrOrGray, rect);
                Mat gray = crop.Channels() == 1 ? crop : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
                var minR = Math.Max(0, def.MinRadiusPx); var maxR = Math.Max(0, def.MaxRadiusPx);

                if (def.Algorithm == CircleFindAlgorithm.HoughCircles)
                {
                    using var blur = new Mat(); Cv2.GaussianBlur(gray, blur, new Size(0, 0), 1.2);
                    var circles = Cv2.HoughCircles(blur, HoughModes.Gradient, Math.Max(1.0, def.HoughDp), Math.Max(1.0, def.HoughMinDistPx), Math.Max(1.0, def.HoughParam1), Math.Max(1.0, def.HoughParam2), minR, maxR);
                    if (circles is null || circles.Length == 0) return new CircleFinderResult(name, Found: false, default, 0.0, 0.0);
                    var best = circles.OrderByDescending(c => c.Radius).First();
                    return new CircleFinderResult(name, Found: true, new Point2d(rect.X + best.Center.X, rect.Y + best.Center.Y), best.Radius, Score: 1.0);
                }
                
                using var edges = new Mat(); Cv2.Canny(gray, edges, def.Canny1, def.Canny2);
                Cv2.FindContours(edges, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                var bestScore = double.NegativeInfinity; var bestCenter = new Point2d(); var bestR = 0.0;
                foreach (var cnt in contours)
                {
                    if (cnt is null || cnt.Length < 20) continue;
                    var area = Math.Abs(Cv2.ContourArea(cnt)); var peri = Cv2.ArcLength(cnt, closed: true);
                    if (peri <= 1e-9 || (4.0 * Math.PI * area / (peri * peri)) < def.MinCircularity) continue;
                    Cv2.MinEnclosingCircle(cnt, out var c, out var r);
                    if ((minR > 0 && r < minR) || (maxR > 0 && r > maxR)) continue;
                    var score = (4.0 * Math.PI * area / (peri * peri)) * Math.Sqrt(area);
                    if (score > bestScore) { bestScore = score; bestCenter = new Point2d(rect.X + c.X, rect.Y + c.Y); bestR = r; }
                }
                return bestScore <= double.NegativeInfinity ? new CircleFinderResult(name, Found: false, default, 0.0, 0.0) : new CircleFinderResult(name, Found: true, bestCenter, bestR, Score: bestScore);
            }

            var epdTasks = (config.EdgePairDetections ?? new List<EdgePairDetectDefinition>())
                .Where(epd => epd is not null && !string.IsNullOrWhiteSpace(epd.Name) && epd.SearchRoi.Width > 0 && epd.SearchRoi.Height > 0)
                .Select(epd => RunHeavyTool($"EdgePair:{epd.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var (matForEpd, _) = ResolveToolPreprocess("EdgePairDetect", epd.Name);
                    var res = DetectEdgePair(matForEpd, epd.SearchRoi, epd, config.PixelsPerMm, originTeach, originFound, angleDeg, config.GetEffectivePpmX(), config.GetEffectivePpmY());
                    __sw.Stop(); result.Timings.NodeTimings[epd.Name] = (int)__sw.ElapsedMilliseconds; return res;
                }))
                .ToArray();

            var circleTasks = (config.CircleFinders ?? new List<CircleFinderDefinition>())
                .Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Name) && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                .Select(c => RunHeavyTool($"Circle:{c.Name}", () =>
                {
                    var __sw = System.Diagnostics.Stopwatch.StartNew();
                    var roi = TransformRoiKeepSize(c.SearchRoi, originTeach, originFound, angleDeg);
                    var (matForCircle, _) = ResolveToolPreprocess("CircleFinder", c.Name);
                    var res = DetectCircle(matForCircle, roi, c);
                    __sw.Stop(); result.Timings.NodeTimings[c.Name] = (int)__sw.ElapsedMilliseconds; return res;
                }))
                .ToArray();

            static BarcodeFormat[] ResolveFormats(List<CodeSymbology> sym)
            {
                if (sym is null || sym.Count == 0) return Array.Empty<BarcodeFormat>();
                var fmts = new HashSet<BarcodeFormat>();
                foreach (var s in sym)
                {
                    switch (s)
                    {
                        case CodeSymbology.Qr: fmts.Add(BarcodeFormat.QR_CODE); break;
                        case CodeSymbology.DataMatrix: fmts.Add(BarcodeFormat.DATA_MATRIX); break;
                        case CodeSymbology.Pdf417: fmts.Add(BarcodeFormat.PDF_417); break;
                        case CodeSymbology.Aztec: fmts.Add(BarcodeFormat.AZTEC); break;
                        case CodeSymbology.Barcode1D:
                            fmts.Add(BarcodeFormat.CODE_128); fmts.Add(BarcodeFormat.CODE_39); fmts.Add(BarcodeFormat.CODE_93);
                            fmts.Add(BarcodeFormat.EAN_13); fmts.Add(BarcodeFormat.EAN_8); fmts.Add(BarcodeFormat.UPC_A);
                            fmts.Add(BarcodeFormat.UPC_E); fmts.Add(BarcodeFormat.ITF); fmts.Add(BarcodeFormat.CODABAR); break;
                    }
                }
                return fmts.ToArray();
            }

            var codeDetectionTasks = (config.CodeDetections ?? new List<CodeDetectionDefinition>())
                .Where(cdt => cdt is not null && !string.IsNullOrWhiteSpace(cdt.Name) && cdt.SearchRoi.Width > 0 && cdt.SearchRoi.Height > 0)
                .Select(cdt => RunHeavyTool($"CDT:{cdt.Name}", () =>
                {
                    var __swNode = System.Diagnostics.Stopwatch.StartNew();
                    var totalAngleDeg = angleDeg + cdt.SearchRoi.Angle;
                    var (matForCode, _) = ResolveToolPreprocess("CodeDetection", cdt.Name);

                    using var crop = ExtractStraightRoi(matForCode, cdt.SearchRoi, originTeach, originFound, angleDeg, out var centerFound);
                    if (crop.Empty() || crop.Width <= 0 || crop.Height <= 0)
                    {
                        __swNode.Stop();
                        result.Timings.NodeTimings[cdt.Name] = (int)__swNode.ElapsedMilliseconds;
                        return new CodeDetectionResult(cdt.Name, Found: false, Text: string.Empty, BoundingBox: default, Angle: totalAngleDeg, Pass: false, ExpectedSpec: cdt.ExpectedText ?? "");
                    }

                    using var gray = crop.Channels() == 1 ? crop.Clone() : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
                    var reader = new BarcodeReaderGeneric { AutoRotate = false, Options = new DecodingOptions { TryHarder = true, PossibleFormats = ResolveFormats(cdt.Symbologies).ToList(), TryInverted = true } };

                    ZXing.Result? TryDecodeMat(Mat m)
                    {
                        if (m.Empty() || m.Width <= 0 || m.Height <= 0) return null;
                        using var mCont = m.IsContinuous() ? m.Clone() : m.Clone();
                        var buf = new byte[mCont.Cols * mCont.Rows];
                        Marshal.Copy(mCont.Data, buf, 0, buf.Length);
                        var src = new RGBLuminanceSource(buf, mCont.Cols, mCont.Rows, RGBLuminanceSource.BitmapFormat.Gray8);
                        var r = reader.Decode(src);
                        if (r != null && !string.IsNullOrWhiteSpace(r.Text)) return r;
                        var multi = reader.DecodeMultiple(src);
                        return multi?.FirstOrDefault(x => x != null && !string.IsNullOrWhiteSpace(x.Text));
                    }

                    ZXing.Result? decoded = null; Mat? matchedMat = null; Mat? matchedMatToDispose = null; double scanRotAngle = 0.0;
                    decoded = TryDecodeMat(gray); if (decoded != null) matchedMat = gray;
                    if (decoded == null) { var eq = new Mat(); Cv2.EqualizeHist(gray, eq); decoded = TryDecodeMat(eq); if (decoded != null) { matchedMat = eq; matchedMatToDispose = eq; } else eq.Dispose(); }
                    if (decoded == null) { var adapt = new Mat(); Cv2.AdaptiveThreshold(gray, adapt, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, 21, 5); decoded = TryDecodeMat(adapt); if (decoded != null) { matchedMat = adapt; matchedMatToDispose = adapt; } else adapt.Dispose(); }
                    if (decoded == null) { var otsu = new Mat(); Cv2.Threshold(gray, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu); decoded = TryDecodeMat(otsu); if (decoded != null) { matchedMat = otsu; matchedMatToDispose = otsu; } else otsu.Dispose(); }
                    if (decoded == null) { var inv = new Mat(); Cv2.BitwiseNot(gray, inv); decoded = TryDecodeMat(inv); if (decoded != null) { matchedMat = inv; matchedMatToDispose = inv; } else inv.Dispose(); }

                    if (decoded == null && cdt.TryHarder)
                    {
                        double[] extraAngles = { 90.0, 180.0, 270.0, 5.0, -5.0, 10.0, -10.0, 15.0, -15.0, 45.0, -45.0 };
                        foreach (var a in extraAngles)
                        {
                            var rotMat = new Mat();
                            if (Math.Abs(a - 90.0) < 0.1) Cv2.Rotate(gray, rotMat, RotateFlags.Rotate90Clockwise);
                            else if (Math.Abs(a - 180.0) < 0.1) Cv2.Rotate(gray, rotMat, RotateFlags.Rotate180);
                            else if (Math.Abs(a - 270.0) < 0.1) Cv2.Rotate(gray, rotMat, RotateFlags.Rotate90Counterclockwise);
                            else { var center = new Point2f(gray.Cols / 2.0f, gray.Rows / 2.0f); using var rot = Cv2.GetRotationMatrix2D(center, a, 1.0); Cv2.WarpAffine(gray, rotMat, rot, gray.Size(), InterpolationFlags.Linear, BorderTypes.Replicate); }
                            decoded = TryDecodeMat(rotMat);
                            if (decoded != null) { matchedMat = rotMat; matchedMatToDispose = rotMat; scanRotAngle = a; break; }
                            var eqRot = new Mat(); Cv2.EqualizeHist(rotMat, eqRot); decoded = TryDecodeMat(eqRot);
                            if (decoded != null) { matchedMat = eqRot; matchedMatToDispose = eqRot; scanRotAngle = a; rotMat.Dispose(); break; }
                            eqRot.Dispose(); rotMat.Dispose();
                        }
                    }

                    if (decoded is null || string.IsNullOrWhiteSpace(decoded.Text)) { matchedMatToDispose?.Dispose(); __swNode.Stop(); result.Timings.NodeTimings[cdt.Name] = (int)__swNode.ElapsedMilliseconds; return new CodeDetectionResult(cdt.Name, Found: false, Text: string.Empty, BoundingBox: default, Angle: totalAngleDeg, Pass: false, ExpectedSpec: cdt.ExpectedText ?? ""); }
                    var rawPts = decoded.ResultPoints; var ptsInCrop = new List<Point2d>();
                    if (rawPts is not null)
                    {
                        if (Math.Abs(scanRotAngle) > 0.001)
                        {
                            var center = new Point2f(gray.Cols / 2.0f, gray.Rows / 2.0f); using var rot = Cv2.GetRotationMatrix2D(center, scanRotAngle, 1.0); using var invRot = new Mat(); Cv2.InvertAffineTransform(rot, invRot);
                            foreach (var p in rawPts) ptsInCrop.Add(new Point2d(p.X * invRot.At<double>(0, 0) + p.Y * invRot.At<double>(0, 1) + invRot.At<double>(0, 2), p.X * invRot.At<double>(1, 0) + p.Y * invRot.At<double>(1, 1) + invRot.At<double>(1, 2)));
                        }
                        else foreach (var p in rawPts) ptsInCrop.Add(new Point2d(p.X, p.Y));
                    }

                    Point2d localCenter;
                    double codeW = 40.0;
                    double codeH = 40.0;

                    if (ptsInCrop.Count >= 4)
                    {
                        // 4 corners: DataMatrix, Aztec, or 4-point QR
                        double d01 = Math.Sqrt(Math.Pow(ptsInCrop[1].X - ptsInCrop[0].X, 2) + Math.Pow(ptsInCrop[1].Y - ptsInCrop[0].Y, 2));
                        double d12 = Math.Sqrt(Math.Pow(ptsInCrop[2].X - ptsInCrop[1].X, 2) + Math.Pow(ptsInCrop[2].Y - ptsInCrop[1].Y, 2));
                        double d23 = Math.Sqrt(Math.Pow(ptsInCrop[3].X - ptsInCrop[2].X, 2) + Math.Pow(ptsInCrop[3].Y - ptsInCrop[2].Y, 2));
                        double d30 = Math.Sqrt(Math.Pow(ptsInCrop[0].X - ptsInCrop[3].X, 2) + Math.Pow(ptsInCrop[0].Y - ptsInCrop[3].Y, 2));

                        codeW = Math.Max(20.0, Math.Max(d01, d23) * 1.18);
                        codeH = Math.Max(20.0, Math.Max(d12, d30) * 1.18);
                        localCenter = new Point2d((ptsInCrop[0].X + ptsInCrop[1].X + ptsInCrop[2].X + ptsInCrop[3].X) / 4.0,
                                                  (ptsInCrop[0].Y + ptsInCrop[1].Y + ptsInCrop[2].Y + ptsInCrop[3].Y) / 4.0);
                    }
                    else if (ptsInCrop.Count == 3)
                    {
                        // 3 finder patterns of QR Code (A, B, C)
                        var pA = ptsInCrop[0];
                        var pB = ptsInCrop[1];
                        var pC = ptsInCrop[2];

                        double dAB = Math.Sqrt(Math.Pow(pB.X - pA.X, 2) + Math.Pow(pB.Y - pA.Y, 2));
                        double dBC = Math.Sqrt(Math.Pow(pC.X - pB.X, 2) + Math.Pow(pC.Y - pB.Y, 2));
                        double dCA = Math.Sqrt(Math.Pow(pA.X - pC.X, 2) + Math.Pow(pA.Y - pC.Y, 2));

                        // Hypotenuse is the longest side connecting 2 opposite finders across center
                        Point2d pCorner, pSide1, pSide2;
                        double sideLen;

                        if (dBC >= dAB && dBC >= dCA)
                        {
                            pCorner = pA; pSide1 = pB; pSide2 = pC;
                            sideLen = (dAB + dCA) / 2.0;
                        }
                        else if (dCA >= dAB && dCA >= dBC)
                        {
                            pCorner = pB; pSide1 = pC; pSide2 = pA;
                            sideLen = (dBC + dAB) / 2.0;
                        }
                        else
                        {
                            pCorner = pC; pSide1 = pA; pSide2 = pB;
                            sideLen = (dCA + dBC) / 2.0;
                        }

                        // True center of the QR code is the midpoint of the hypotenuse
                        localCenter = new Point2d((pSide1.X + pSide2.X) / 2.0, (pSide1.Y + pSide2.Y) / 2.0);

                        // Full QR size = sideLen * 1.52 (covers the full 3.5-module finder pattern rims + quiet zone on all sides)
                        double qrDim = Math.Max(30.0, sideLen * 1.52);
                        codeW = qrDim;
                        codeH = qrDim;
                    }
                    else if (ptsInCrop.Count == 2)
                    {
                        // 1D Barcode scanline endpoints (P0, P1)
                        double d01 = Math.Sqrt(Math.Pow(ptsInCrop[1].X - ptsInCrop[0].X, 2) + Math.Pow(ptsInCrop[1].Y - ptsInCrop[0].Y, 2));
                        codeW = Math.Max(30.0, d01 * 1.04);
                        // 1D barcode stripes height is typically 18% to 22% of its length
                        codeH = Math.Clamp(d01 * 0.20, 15.0, Math.Min(crop.Height * 0.45, 300.0));
                        localCenter = new Point2d((ptsInCrop[0].X + ptsInCrop[1].X) / 2.0, (ptsInCrop[0].Y + ptsInCrop[1].Y) / 2.0);
                    }
                    else if (ptsInCrop.Count == 1)
                    {
                        codeW = Math.Max(30.0, crop.Width * 0.6);
                        codeH = Math.Max(30.0, crop.Height * 0.6);
                        localCenter = ptsInCrop[0];
                    }
                    else
                    {
                        codeW = Math.Max(30.0, crop.Width * 0.7);
                        codeH = Math.Max(30.0, crop.Height * 0.7);
                        localCenter = new Point2d(crop.Width / 2.0, crop.Height / 2.0);
                    }

                    matchedMatToDispose?.Dispose();
                    int wBox = (int)Math.Max(10, Math.Round(codeW));
                    int hBox = (int)Math.Max(10, Math.Round(codeH));
                    var globalCenter = MapToGlobal(localCenter, crop.Width, crop.Height, centerFound, totalAngleDeg);
                    var bb = new Rect((int)Math.Round(globalCenter.X - wBox / 2.0), (int)Math.Round(globalCenter.Y - hBox / 2.0), wBox, hBox);

                    bool isCodePass = true;
                    if (!string.IsNullOrWhiteSpace(cdt.ExpectedText))
                    {
                        isCodePass = string.Equals(decoded.Text?.Trim(), cdt.ExpectedText.Trim(), StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        isCodePass = !string.IsNullOrWhiteSpace(decoded.Text);
                    }

                    __swNode.Stop();
                    result.Timings.NodeTimings[cdt.Name] = (int)__swNode.ElapsedMilliseconds;
                    return new CodeDetectionResult(cdt.Name, Found: true, Text: decoded.Text, BoundingBox: bb, Angle: totalAngleDeg, Pass: isCodePass, ExpectedSpec: cdt.ExpectedText ?? "");
                }))
                .ToArray();

            var ocrTasks = (config.Ocrs ?? new List<OcrDefinition>())
                .Where(ocr => ocr is not null && !string.IsNullOrWhiteSpace(ocr.Name) && ocr.SearchRoi.Width > 0 && ocr.SearchRoi.Height > 0)
                .Select(ocr => RunHeavyTool($"OCR:{ocr.Name}", () =>
                {
                    var __swNode = System.Diagnostics.Stopwatch.StartNew();
                    var (matForOcr, _) = ResolveToolPreprocess("OCR", ocr.Name);

                    var ocrRes = OcrDetector.Detect(matForOcr, ocr, originTeach, originFound, angleDeg);

                    __swNode.Stop();
                    result.Timings.NodeTimings[ocr.Name] = (int)__swNode.ElapsedMilliseconds;
                    return ocrRes;
                }))
                .ToArray();

            var allHeavyTasks = new List<Task>(pointTasks.Length + lineTasks.Length + blobTasks.Length + surfaceCompareTasks.Length + contourCompareTasks.Length + objectCountingTasks.Length + colorDiffTasks.Length + cropTasks.Length + imgArithmeticTasks.Length + lpdTasks.Length + caliperTasks.Length + epdTasks.Length + circleTasks.Length + codeDetectionTasks.Length + ocrTasks.Length);
            allHeavyTasks.AddRange(pointTasks); allHeavyTasks.AddRange(lineTasks); allHeavyTasks.AddRange(blobTasks); allHeavyTasks.AddRange(surfaceCompareTasks); allHeavyTasks.AddRange(contourCompareTasks); allHeavyTasks.AddRange(objectCountingTasks); allHeavyTasks.AddRange(colorDiffTasks); allHeavyTasks.AddRange(cropTasks); allHeavyTasks.AddRange(imgArithmeticTasks); allHeavyTasks.AddRange(lpdTasks); allHeavyTasks.AddRange(caliperTasks); allHeavyTasks.AddRange(epdTasks); allHeavyTasks.AddRange(circleTasks); allHeavyTasks.AddRange(codeDetectionTasks); allHeavyTasks.AddRange(ocrTasks);

            var tBatch1Start = swTotal.ElapsedMilliseconds;
            if (allHeavyTasks.Count > 0) Task.WaitAll(allHeavyTasks.ToArray());
            var tBatch1Done = swTotal.ElapsedMilliseconds;
            var batch1DurationMs = (int)Math.Max(0, tBatch1Done - tBatch1Start);

            result.Timings.PointsMs = pointTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.LinesMs = lineTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.BlobsMs = blobTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.SurfaceCompareMs = (surfaceCompareTasks.Length > 0 || contourCompareTasks.Length > 0 || objectCountingTasks.Length > 0) ? batch1DurationMs : 0;
            result.Timings.LpdMs = lpdTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.CalipersMs = caliperTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.EdgePairDetectMs = epdTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.CdtMs = codeDetectionTasks.Length > 0 ? batch1DurationMs : 0;
            result.Timings.OcrMs = ocrTasks.Length > 0 ? batch1DurationMs : 0;

            var foundPoints = new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in pointTasks) { var pr = t.Result; result.Points.Add(pr); foundPoints[pr.Name] = pr.Position; }
            var foundLines = new Dictionary<string, LineDetectResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in lineTasks) { var lr = t.Result; result.Lines.Add(lr); foundLines[lr.Name] = lr; }
            foreach (var t in blobTasks) result.BlobDetections.Add(t.Result);
            foreach (var t in surfaceCompareTasks) result.SurfaceCompares.Add(t.Result);
            foreach (var t in contourCompareTasks) result.ContourCompares.Add(t.Result);
            foreach (var t in objectCountingTasks) result.ObjectCountings.Add(t.Result);
            foreach (var t in lpdTasks) result.LinePairDetections.Add(t.Result);
            foreach (var t in caliperTasks) result.Calipers.Add(t.Result);
            foreach (var t in epdTasks) result.EdgePairDetections.Add(t.Result);
            foreach (var t in circleTasks) { var cir = t.Result; result.CircleFinders.Add(cir); if (cir.Found) foundPoints[cir.Name] = cir.Center; }
            foreach (var t in colorDiffTasks) result.ColorDiffs.Add(t.Result);
            foreach (var t in cropTasks) result.Crops.Add(t.Result);
            foreach (var t in imgArithmeticTasks) result.ImgArithmetics.Add(t.Result);
            foreach (var t in codeDetectionTasks) result.CodeDetections.Add(t.Result);
            foreach (var t in ocrTasks) result.Ocrs.Add(t.Result);


            if (result.Origin is not null && result.Origin.Pass) foundPoints["Origin"] = result.Origin.Position;

            if (config.CreatePoints != null) foreach (var cp in config.CreatePoints) if (cp is not null && !string.IsNullOrWhiteSpace(cp.Name)) { var __sw = System.Diagnostics.Stopwatch.StartNew(); var res = GeometryCreationProcessor.EvaluateCreatePoint(cp, foundPoints); __sw.Stop(); result.Timings.NodeTimings[cp.Name] = (int)__sw.ElapsedMilliseconds; result.CreatePoints.Add(res); if (res.Success) foundPoints[res.Name] = new Point2d(res.X, res.Y); }
            if (config.CreateLines != null)
            {
                foreach (var cl in config.CreateLines)
                {
                    if (cl is not null && !string.IsNullOrWhiteSpace(cl.Name))
                    {
                        var __sw = System.Diagnostics.Stopwatch.StartNew();
                        var res = GeometryCreationProcessor.EvaluateCreateLine(cl, foundPoints);
                        __sw.Stop();
                        result.Timings.NodeTimings[cl.Name] = (int)__sw.ElapsedMilliseconds;
                        result.CreateLines.Add(res);
                        if (res.Success)
                        {
                            var p1 = new Point2d(res.X1, res.Y1);
                            var p2 = new Point2d(res.X2, res.Y2);
                            var dx = p2.X - p1.X;
                            var dy = p2.Y - p1.Y;
                            foundLines[res.Name] = new LineDetectResult(res.Name, p1, p2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                        }
                    }
                }
            }
            if (config.CreateRects != null) foreach (var cr in config.CreateRects) if (cr is not null && !string.IsNullOrWhiteSpace(cr.Name)) { var __sw = System.Diagnostics.Stopwatch.StartNew(); var res = GeometryCreationProcessor.EvaluateCreateRect(cr, foundPoints); __sw.Stop(); result.Timings.NodeTimings[cr.Name] = (int)__sw.ElapsedMilliseconds; result.CreateRects.Add(res); }
            if (config.CreateCircles != null) foreach (var cc in config.CreateCircles) if (cc is not null && !string.IsNullOrWhiteSpace(cc.Name)) { var __sw = System.Diagnostics.Stopwatch.StartNew(); var res = GeometryCreationProcessor.EvaluateCreateCircle(cc, foundPoints); __sw.Stop(); result.Timings.NodeTimings[cc.Name] = (int)__sw.ElapsedMilliseconds; result.CreateCircles.Add(res); }

            foreach (var cal in result.Calipers) if (cal.Found) { var dx = cal.LineP2.X - cal.LineP1.X; var dy = cal.LineP2.Y - cal.LineP1.Y; foundLines[cal.Name] = new LineDetectResult(cal.Name, cal.LineP1, cal.LineP2, Math.Sqrt(dx * dx + dy * dy), Found: true); }

            foreach (var lpd in result.LinePairDetections)
            {
                if (lpd.Found)
                {
                    var dx1 = lpd.L1P2.X - lpd.L1P1.X; var dy1 = lpd.L1P2.Y - lpd.L1P1.Y;
                    var l1 = new LineDetectResult($"{lpd.Name}.L1", lpd.L1P1, lpd.L1P2, Math.Sqrt(dx1 * dx1 + dy1 * dy1), Found: true);
                    foundLines[$"{lpd.Name}.L1"] = l1;
                    foundLines[$"{lpd.Name}_L1"] = l1;
                    foundLines[$"{lpd.Name}.Line1"] = l1;

                    var dx2 = lpd.L2P2.X - lpd.L2P1.X; var dy2 = lpd.L2P2.Y - lpd.L2P1.Y;
                    var l2 = new LineDetectResult($"{lpd.Name}.L2", lpd.L2P1, lpd.L2P2, Math.Sqrt(dx2 * dx2 + dy2 * dy2), Found: true);
                    foundLines[$"{lpd.Name}.L2"] = l2;
                    foundLines[$"{lpd.Name}_L2"] = l2;
                    foundLines[$"{lpd.Name}.Line2"] = l2;

                    foundLines[lpd.Name] = l1;
                }
            }

            foreach (var epd in result.EdgePairDetections)
            {
                if (epd.Pass || epd.Found)
                {
                    var dx1 = epd.L1P2.X - epd.L1P1.X; var dy1 = epd.L1P2.Y - epd.L1P1.Y;
                    var l1 = new LineDetectResult($"{epd.Name}.E1", epd.L1P1, epd.L1P2, Math.Sqrt(dx1 * dx1 + dy1 * dy1), Found: true);
                    foundLines[$"{epd.Name}.E1"] = l1;
                    foundLines[$"{epd.Name}_E1"] = l1;
                    foundLines[$"{epd.Name}.Line1"] = l1;

                    var dx2 = epd.L2P2.X - epd.L2P1.X; var dy2 = epd.L2P2.Y - epd.L2P1.Y;
                    var l2 = new LineDetectResult($"{epd.Name}.E2", epd.L2P1, epd.L2P2, Math.Sqrt(dx2 * dx2 + dy2 * dy2), Found: true);
                    foundLines[$"{epd.Name}.E2"] = l2;
                    foundLines[$"{epd.Name}_E2"] = l2;
                    foundLines[$"{epd.Name}.Line2"] = l2;

                    foundLines[epd.Name] = l1;
                }
            }

            LineDetectResult? ResolveLine(string name)
            {
                if (string.IsNullOrWhiteSpace(name)) return null;
                var trimmed = name.Trim();
                if (foundLines.TryGetValue(trimmed, out var l) && l.Found) return l;
                if (foundLines.TryGetValue(name, out var lRaw) && lRaw.Found) return lRaw;

                // 1. Direct check in result collections
                var lineMatch = result.Lines.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (lineMatch != null && lineMatch.Found)
                {
                    foundLines[name] = lineMatch;
                    return lineMatch;
                }

                var calMatch = result.Calipers.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (calMatch != null && calMatch.Found)
                {
                    var dx = calMatch.LineP2.X - calMatch.LineP1.X; var dy = calMatch.LineP2.Y - calMatch.LineP1.Y;
                    var res = new LineDetectResult(calMatch.Name, calMatch.LineP1, calMatch.LineP2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                    foundLines[name] = res;
                    return res;
                }

                var lpdMatch = result.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (lpdMatch != null && lpdMatch.Found)
                {
                    var dx = lpdMatch.L1P2.X - lpdMatch.L1P1.X; var dy = lpdMatch.L1P2.Y - lpdMatch.L1P1.Y;
                    var res = new LineDetectResult(lpdMatch.Name, lpdMatch.L1P1, lpdMatch.L1P2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                    foundLines[name] = res;
                    return res;
                }

                var epdMatch = result.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (epdMatch != null && (epdMatch.Pass || epdMatch.Found))
                {
                    var dx = epdMatch.L1P2.X - epdMatch.L1P1.X; var dy = epdMatch.L1P2.Y - epdMatch.L1P1.Y;
                    var res = new LineDetectResult(epdMatch.Name, epdMatch.L1P1, epdMatch.L1P2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                    foundLines[name] = res;
                    return res;
                }

                var clMatch = result.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (clMatch != null && clMatch.Success)
                {
                    var p1 = new Point2d(clMatch.X1, clMatch.Y1);
                    var p2 = new Point2d(clMatch.X2, clMatch.Y2);
                    var dx = p2.X - p1.X; var dy = p2.Y - p1.Y;
                    var res = new LineDetectResult(clMatch.Name, p1, p2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                    foundLines[name] = res;
                    return res;
                }

                // 2. Fallbacks to evaluate line directly if not yet evaluated
                var lDef = config.Lines?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (lDef != null && lDef.SearchRoi.Width > 0 && lDef.SearchRoi.Height > 0)
                {
                    var (matForLine, _) = ResolveToolPreprocess("Line", lDef.Name);
                    var det = _lineDetector.DetectLongestLine(matForLine, lDef.SearchRoi, lDef.Canny1, lDef.Canny2, lDef.HoughThreshold, lDef.MinLineLength, lDef.MaxLineGap, originTeach, originFound, angleDeg);
                    if (det.Found)
                    {
                        var res = det with { Name = lDef.Name };
                        foundLines[name] = res;
                        return res;
                    }
                }

                var cDef = config.Calipers?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (cDef != null && cDef.SearchRoi.Width > 0 && cDef.SearchRoi.Height > 0)
                {
                    var (matForCal, calSettings, calPreprocessor) = ResolveToolPreprocessForRoiFirst("Caliper", cDef.Name);
                    var det = CaliperDetector.Detect(matForCal, cDef, originTeach, originFound, angleDeg, calPreprocessor, calSettings);
                    if (det.Found)
                    {
                        var dx = det.LineP2.X - det.LineP1.X; var dy = det.LineP2.Y - det.LineP1.Y;
                        var res = new LineDetectResult(cDef.Name, det.LineP1, det.LineP2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                        foundLines[name] = res;
                        return res;
                    }
                }

                var clDef = config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (clDef != null)
                {
                    var res = GeometryCreationProcessor.EvaluateCreateLine(clDef, foundPoints);
                    if (res.Success)
                    {
                        var p1 = new Point2d(res.X1, res.Y1);
                        var p2 = new Point2d(res.X2, res.Y2);
                        var dx = p2.X - p1.X; var dy = p2.Y - p1.Y;
                        var lr = new LineDetectResult(clDef.Name, p1, p2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                        foundLines[name] = lr;
                        return lr;
                    }
                }

                var lpdDef = config.LinePairDetections?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (lpdDef != null && lpdDef.SearchRoi.Width > 0 && lpdDef.SearchRoi.Height > 0)
                {
                    var (matForLpd, _) = ResolveToolPreprocess("LinePairDetection", lpdDef.Name);
                    var top = _lineDetector.DetectTopLines(matForLpd, lpdDef.SearchRoi, lpdDef.Canny1, lpdDef.Canny2, lpdDef.HoughThreshold, lpdDef.MinLineLength, lpdDef.MaxLineGap, topN: 2, originTeach, originFound, angleDeg);
                    if (top.Count > 0)
                    {
                        var lr = top[0] with { Name = lpdDef.Name };
                        foundLines[name] = lr;
                        return lr;
                    }
                }

                var epdDef = config.EdgePairDetections?.FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (epdDef != null && epdDef.SearchRoi.Width > 0 && epdDef.SearchRoi.Height > 0)
                {
                    var (matForEpd, _) = ResolveToolPreprocess("EdgePairDetect", epdDef.Name);
                    var epdRes = DetectEdgePair(matForEpd, epdDef.SearchRoi, epdDef, config.PixelsPerMm, originTeach, originFound, angleDeg, config.GetEffectivePpmX(), config.GetEffectivePpmY());
                    if (epdRes.Pass || epdRes.Found)
                    {
                        var dx = epdRes.L1P2.X - epdRes.L1P1.X; var dy = epdRes.L1P2.Y - epdRes.L1P1.Y;
                        var lr = new LineDetectResult(epdDef.Name, epdRes.L1P1, epdRes.L1P2, Math.Sqrt(dx * dx + dy * dy), Found: true);
                        foundLines[name] = lr;
                        return lr;
                    }
                }

                return null;
            }

            var foundCircles = new Dictionary<string, CircleFinderResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in result.CircleFinders) foundCircles[c.Name] = c;

            foreach (var d in (config.Diameters ?? new List<DiameterDefinition>()))
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                if (d is null || string.IsNullOrWhiteSpace(d.Name) || string.IsNullOrWhiteSpace(d.CircleRef)) continue;
                if (!foundCircles.TryGetValue(d.CircleRef, out var c) || !c.Found) { __swNode.Stop(); result.Timings.NodeTimings[d.Name] = (int)__swNode.ElapsedMilliseconds; result.Diameters.Add(new DiameterResult(d.Name, d.CircleRef, Found: false, double.NaN, d.Nominal, d.TolerancePlus, d.ToleranceMinus, Pass: false, default, 0.0)); continue; }
                var diameterPx = 2.0 * c.RadiusPx; var meanPpm = Math.Sqrt(config.GetEffectivePpmX() * config.GetEffectivePpmY()); var value = meanPpm > 0.0001 ? diameterPx / meanPpm : diameterPx; var pass = value >= (d.Nominal - d.ToleranceMinus) && value <= (d.Nominal + d.TolerancePlus);
                __swNode.Stop(); result.Timings.NodeTimings[d.Name] = (int)__swNode.ElapsedMilliseconds; result.Diameters.Add(new DiameterResult(d.Name, d.CircleRef, Found: true, value, d.Nominal, d.TolerancePlus, d.ToleranceMinus, pass, c.Center, c.RadiusPx));
            }

            var tEdgePairs0 = swTotal.ElapsedMilliseconds;
            foreach (var ep in config.EdgePairs)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                if (string.IsNullOrWhiteSpace(ep.Name) || string.IsNullOrWhiteSpace(ep.RefA) || string.IsNullOrWhiteSpace(ep.RefB)) continue;
                var la = ResolveLine(ep.RefA);
                var lb = ResolveLine(ep.RefB);
                if (la == null || lb == null || !la.Found || !lb.Found) { __swNode.Stop(); result.Timings.NodeTimings[ep.Name] = (int)__swNode.ElapsedMilliseconds; result.EdgePairs.Add(new EdgePairResult(ep.Name, ep.RefA, ep.RefB, Found: false, default, default, default, default, double.NaN, ep.Nominal, ep.TolerancePlus, ep.ToleranceMinus, Pass: false, default, default)); continue; }
                var (distPx, ca, cb) = Geometry2D.SegmentToSegmentDistance(la.P1, la.P2, lb.P1, lb.P2);
                var value = (config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(ca, cb, config.GetEffectivePpmX(), config.GetEffectivePpmY()) : (config.PixelsPerMm > 0 ? distPx / config.PixelsPerMm : distPx); var pass = value >= (ep.Nominal - ep.ToleranceMinus) && value <= (ep.Nominal + ep.TolerancePlus);
                __swNode.Stop(); result.Timings.NodeTimings[ep.Name] = (int)__swNode.ElapsedMilliseconds; result.EdgePairs.Add(new EdgePairResult(ep.Name, ep.RefA, ep.RefB, Found: true, la.P1, la.P2, lb.P1, lb.P2, value, ep.Nominal, ep.TolerancePlus, ep.ToleranceMinus, pass, ca, cb));
            }
            result.Timings.EdgePairsMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tEdgePairs0);

            static bool TryIntersectInfiniteLines(LineDetectResult a, LineDetectResult b, out Point2d inter)
            {
                var ax = a.P2.X - a.P1.X; var ay = a.P2.Y - a.P1.Y; var bx = b.P2.X - b.P1.X; var by = b.P2.Y - b.P1.Y; var denom = ax * by - ay * bx;
                if (Math.Abs(denom) < 1e-9) { inter = default; return false; }
                var cx = b.P1.X - a.P1.X; var cy = b.P1.Y - a.P1.Y; var t = (cx * by - cy * bx) / denom;
                inter = new Point2d(a.P1.X + t * ax, a.P1.Y + t * ay); return double.IsFinite(inter.X) && double.IsFinite(inter.Y);
            }

            var tAngles0 = swTotal.ElapsedMilliseconds;
            foreach (var a in config.Angles)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.LineA) || string.IsNullOrWhiteSpace(a.LineB)) continue;
                var la = ResolveLine(a.LineA);
                var lb = ResolveLine(a.LineB);
                if (la == null || lb == null || !la.Found || !lb.Found) { __swNode.Stop(); result.Timings.NodeTimings[a.Name] = (int)__swNode.ElapsedMilliseconds; result.Angles.Add(new AngleResult(a.Name, a.LineA, a.LineB, double.NaN, a.Nominal, a.TolerancePlus, a.ToleranceMinus, Pass: false, Found: false, default, default, default)); continue; }
                var v1 = new Point2d(la.P2.X - la.P1.X, la.P2.Y - la.P1.Y); var v2 = new Point2d(lb.P2.X - lb.P1.X, lb.P2.Y - lb.P1.Y); var n1 = Math.Sqrt(v1.X * v1.X + v1.Y * v1.Y); var n2 = Math.Sqrt(v2.X * v2.X + v2.Y * v2.Y);
                if (n1 < 1e-9 || n2 < 1e-9) { __swNode.Stop(); result.Timings.NodeTimings[a.Name] = (int)__swNode.ElapsedMilliseconds; result.Angles.Add(new AngleResult(a.Name, a.LineA, a.LineB, double.NaN, a.Nominal, a.TolerancePlus, a.ToleranceMinus, Pass: false, Found: false, default, default, default)); continue; }
                var dot = Math.Clamp((v1.X * v2.X + v1.Y * v2.Y) / (n1 * n2), -1.0, 1.0); var angle = Math.Acos(dot) * 180.0 / Math.PI; var pass = angle >= (a.Nominal - a.ToleranceMinus) && angle <= (a.Nominal + a.TolerancePlus);
                var found = TryIntersectInfiniteLines(la, lb, out var inter); __swNode.Stop(); result.Timings.NodeTimings[a.Name] = (int)__swNode.ElapsedMilliseconds; result.Angles.Add(new AngleResult(a.Name, a.LineA, a.LineB, angle, a.Nominal, a.TolerancePlus, a.ToleranceMinus, pass, found, inter, new Point2d(v1.X / n1, v1.Y / n1), new Point2d(v2.X / n2, v2.Y / n2)));
            }
            result.Timings.AnglesMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tAngles0);

            var tDistances0 = swTotal.ElapsedMilliseconds;
            var distanceAnchors = new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in foundPoints) distanceAnchors[kv.Key] = kv.Value;
            foreach (var c in result.CircleFinders) if (c is not null && c.Found) distanceAnchors[c.Name] = c.Center;
            foreach (var d in result.Diameters) if (d is not null && d.Found) distanceAnchors[d.Name] = d.Center;

            foreach (var d in config.Distances)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                if (!distanceAnchors.TryGetValue(d.PointA, out var a) || !distanceAnchors.TryGetValue(d.PointB, out var b)) { __swNode.Stop(); result.Timings.NodeTimings[d.Name] = (int)__swNode.ElapsedMilliseconds; result.Distances.Add(new DistanceCheckResult(d.Name, d.PointA, d.PointB, double.NaN, d.Nominal, d.TolerancePlus, d.ToleranceMinus, false)); continue; }
                var checkRes = _distanceCalculator.CheckDistance(d, a, b, config.GetEffectivePpmX(), config.GetEffectivePpmY()); __swNode.Stop(); result.Timings.NodeTimings[d.Name] = (int)__swNode.ElapsedMilliseconds; result.Distances.Add(checkRes);
            }

            foreach (var dd in config.LineToLineDistances)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                var la = ResolveLine(dd.LineA);
                var lb = ResolveLine(dd.LineB);
                if (la == null || lb == null || !la.Found || !lb.Found) { __swNode.Stop(); result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds; result.LineToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.LineA, dd.LineB, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default)); continue; }
                var (distPx, ca, cb) = CalculateLineLineDistance(la, lb, dd.Mode); var value = (config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(ca, cb, config.GetEffectivePpmX(), config.GetEffectivePpmY()) : (config.PixelsPerMm > 0 ? distPx / config.PixelsPerMm : distPx); var pass = value >= (dd.Nominal - dd.ToleranceMinus) && value <= (dd.Nominal + dd.TolerancePlus);
                __swNode.Stop(); result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds; result.LineToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.LineA, dd.LineB, value, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, pass, ca, cb));
            }

            foreach (var dd in config.PointToLineDistances)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                var l = ResolveLine(dd.Line);
                if (!foundPoints.TryGetValue(dd.Point, out var p) || l == null || !l.Found) { __swNode.Stop(); result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds; result.PointToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.Point, dd.Line, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default)); continue; }
                var (distPx, closest) = CalculatePointLineDistance(p, l, dd.Mode); var value = (config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(p, closest, config.GetEffectivePpmX(), config.GetEffectivePpmY()) : (config.PixelsPerMm > 0 ? distPx / config.PixelsPerMm : distPx); var pass = value >= (dd.Nominal - dd.ToleranceMinus) && value <= (dd.Nominal + dd.TolerancePlus);
                __swNode.Stop(); result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds; result.PointToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.Point, dd.Line, value, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, pass, p, closest));
            }
            foreach (var dd in config.SegmentLineDistances)
            {
                var __swNode = System.Diagnostics.Stopwatch.StartNew();
                string lineAName = dd.LineA;
                string lineBName = dd.LineB;

                System.Diagnostics.Debug.WriteLine($"[SLD] Processing '{dd.Name}': LineA='{dd.LineA}', LineB='{dd.LineB}', IsEmpty(A)={string.IsNullOrWhiteSpace(lineAName)}, IsEmpty(B)={string.IsNullOrWhiteSpace(lineBName)}");
                System.Diagnostics.Debug.WriteLine($"[SLD] foundLines keys: [{string.Join(", ", foundLines.Keys)}]");

                if (string.IsNullOrWhiteSpace(lineAName) || string.IsNullOrWhiteSpace(lineBName))
                {
                    System.Diagnostics.Debug.WriteLine($"[SLD] Entering edge resolution for '{dd.Name}'...");
                    var sldNode = nodesById.Values.FirstOrDefault(n => string.Equals(n.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase) && string.Equals(n.RefName, dd.Name, StringComparison.OrdinalIgnoreCase));
                    if (sldNode != null)
                    {
                        var inEdges = edges.Where(e => string.Equals(e.ToNodeId, sldNode.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                        System.Diagnostics.Debug.WriteLine($"[SLD] Found sldNode '{sldNode.Id}', inEdges count={inEdges.Count}");
                        foreach (var edge in inEdges)
                        {
                            if (nodesById.TryGetValue(edge.FromNodeId, out var fromNode))
                            {
                                var srcRef = fromNode.RefName ?? string.Empty;
                                System.Diagnostics.Debug.WriteLine($"[SLD] Edge: FromNode='{fromNode.Type}:{fromNode.RefName}', ToPort='{edge.ToPort}', srcRef='{srcRef}'");
                                if (string.Equals(edge.ToPort, "L1", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "LineA", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "InA", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "In1", StringComparison.OrdinalIgnoreCase))
                                {
                                    lineAName = srcRef;
                                }
                                else if (string.Equals(edge.ToPort, "L2", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "LineB", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "InB", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "In2", StringComparison.OrdinalIgnoreCase))
                                {
                                    lineBName = srcRef;
                                }
                                else if (string.IsNullOrWhiteSpace(lineAName))
                                {
                                    lineAName = srcRef;
                                }
                                else if (string.IsNullOrWhiteSpace(lineBName) && !string.Equals(lineAName, srcRef, StringComparison.OrdinalIgnoreCase))
                                {
                                    lineBName = srcRef;
                                }
                            }
                        }
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine($"[SLD] sldNode NOT FOUND for name='{dd.Name}'");
                    }
                    System.Diagnostics.Debug.WriteLine($"[SLD] After edge resolution: lineAName='{lineAName}', lineBName='{lineBName}'");
                }

                System.Diagnostics.Debug.WriteLine($"[SLD] Calling ResolveLine('{lineAName}')...");
                var la = ResolveLine(lineAName);
                System.Diagnostics.Debug.WriteLine($"[SLD] ResolveLine('{lineAName}') => {(la == null ? "null" : $"Found={la.Found}, P1=({la.P1.X:F1},{la.P1.Y:F1}), P2=({la.P2.X:F1},{la.P2.Y:F1})")}");
                System.Diagnostics.Debug.WriteLine($"[SLD] Calling ResolveLine('{lineBName}')...");
                var lb = ResolveLine(lineBName);
                System.Diagnostics.Debug.WriteLine($"[SLD] ResolveLine('{lineBName}') => {(lb == null ? "null" : $"Found={lb.Found}, P1=({lb.P1.X:F1},{lb.P1.Y:F1}), P2=({lb.P2.X:F1},{lb.P2.Y:F1})")}");

                if (la == null || lb == null || !la.Found || !lb.Found)
                {
                    System.Diagnostics.Debug.WriteLine($"[SLD] FAIL for '{dd.Name}': la={(la == null ? "null" : $"Found={la.Found}")}, lb={(lb == null ? "null" : $"Found={lb.Found}")}");
                    __swNode.Stop();
                    result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds;
                    result.SegmentLineDistances.Add(new SegmentDistanceResult(dd.Name, lineAName ?? dd.LineA, lineBName ?? dd.LineB, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default));
                    continue;
                }

                Roi? searchRoiA = config.Lines?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                    ?? config.Calipers?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                    ?? config.LinePairDetections?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                    ?? config.EdgePairDetections?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi;

                var (distPx, ca, cb) = CalculateSegmentLineDistance(la, lb, dd.Mode, dd.ExtensionMode, searchRoiA, originTeach, originFound, angleDeg);
                var value = (config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) ? Geometry2D.DistanceMm(ca, cb, config.GetEffectivePpmX(), config.GetEffectivePpmY()) : (config.PixelsPerMm > 0 ? distPx / config.PixelsPerMm : distPx);
                var pass = value >= (dd.Nominal - dd.ToleranceMinus) && value <= (dd.Nominal + dd.TolerancePlus);
                System.Diagnostics.Debug.WriteLine($"[SLD] OK '{dd.Name}': distPx={distPx:F3}, value={value:F3}, nominal={dd.Nominal}, tol=[{dd.Nominal - dd.ToleranceMinus},{dd.Nominal + dd.TolerancePlus}], pass={pass}");
                __swNode.Stop();
                result.Timings.NodeTimings[dd.Name] = (int)__swNode.ElapsedMilliseconds;
                result.SegmentLineDistances.Add(new SegmentDistanceResult(dd.Name, lineAName, lineBName, value, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, pass, ca, cb));
            }
            result.Timings.DistancesMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tDistances0);

            var tCond0 = swTotal.ElapsedMilliseconds;
            EvaluateConditions(config, result);
            result.Timings.ConditionsMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tCond0);

            var tDef0 = swTotal.ElapsedMilliseconds;
            var defectConfig = TransformDefectConfig(config.DefectConfig, originTeach, originFound, angleDeg);
            // Defects remain on default preprocess for now (backward compatible).
            result.Defects = _defectDetector.Detect(GetProcessedDefault(), defectConfig);
            result.Timings.DefectsMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds - tDef0);

            result.Pass = originPass
            && result.Points.All(x => x.Pass)
            && result.Distances.All(x => x.Pass)
            && result.LineToLineDistances.All(x => x.Pass)
            && result.PointToLineDistances.All(x => x.Pass)
            && result.SegmentLineDistances.All(x => x.Pass)
            && result.Angles.All(x => x.Pass)
            && result.EdgePairs.All(x => x.Pass)
            && result.EdgePairDetections.All(x => x.Pass)
            && result.LinePairDetections.All(x => x.Pass)
            && result.Diameters.All(x => x.Pass)
            && result.BlobDetections.All(x => x.Pass)
            && result.SurfaceCompares.All(x => x.Pass)
            && result.ContourCompares.All(x => x.Pass)
            && result.ObjectCountings.All(x => x.Pass)
            && result.ColorDiffs.All(x => x.Pass)
            && result.CodeDetections.All(x => x.Pass)
            && result.Ocrs.All(x => x.Pass)
            && result.Conditions.All(x => x.Pass)
            && (result.Defects?.Defects?.Count ?? 0) == 0;

            if (effectiveOptions.EnableTracking && originPass)
            {
                track.LastOriginPos = originMatch.Position;
                track.LastAngleDeg = poseAngleDeg;

                foreach (var pr in result.Points)
                {
                    if (pr.Pass)
                    {
                        track.LastPointPos[pr.Name] = pr.Position;
                    }
                }
            }

            if (!effectiveOptions.DeferPostFlowSideEffects)
            {
                ExecutePlcNodes(config, result, _plcManager);
                ExecuteDbNodes(config, result, effectiveDbManager, DbExecutionTiming.AfterFlow);
            }

            ExecuteImageOutputs(config, result, image, GetNodeOutputImage, nodesById, edges, effectiveOptions);

            result.Timings.ToolQueueWaitMs = TicksToMs(Interlocked.Read(ref toolWait.Ticks));
            result.Timings.TotalMs = (int)Math.Max(0, swTotal.ElapsedMilliseconds);

            return result;
        }
        finally
        {
            foreach (var m in matsToDispose)
            {
                m.Dispose();
            }
            flowDiagnostics.CompleteAfterCleanup();
        }
    }

    private static void PopulateOriginFailedResults(VisionConfig config, InspectionResult result)
    {
        VisionInspectionApp.Application.Tools.VisionToolExecutorRegistry.Default.PopulateAllOriginFailed(config, result);
    }
    private static bool IsObjectCountingActiveInGraph(VisionConfig config, string? name)
    {
        return VisionInspectionApp.Models.Tools.VisionToolRegistry.Default.IsToolActiveInGraph(config, "ObjectCounting", name);
    }
}

