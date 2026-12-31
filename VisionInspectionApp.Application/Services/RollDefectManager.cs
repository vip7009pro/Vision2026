using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Quản lý phiên cuộn và cơ sở dữ liệu vết lỗi theo số thứ tự con hàng (#1..#N),
/// đồng thời giữ tương thích ngược với tọa độ mét dài Encoder cho Shift Register.
/// </summary>
public sealed class RollDefectManager
{
    private const int MaxDefectsPerToolPerPart = 25;

    private readonly object _lock = new();
    private RollSession _currentSession = new();
    private long _partRevision;
    private long _defectRevision;
    private IReadOnlyList<RollDefectItem> _cachedDefectsSnapshot = Array.Empty<RollDefectItem>();
    private long _cachedSnapshotDefectRevision = -1;

    /// <summary>
    /// Giới hạn số vết lỗi giữ trong bộ nhớ cho mỗi phiên cuộn.
    /// Chạy Continuous 24/7 thì danh sách Defects sẽ phình vô hạn nếu không chặn
    /// => tiến trình càng chạy càng chậm. Vượt ngưỡng sẽ loại bỏ các vết lỗi CŨ NHẤT.
    /// </summary>
    public int MaxDefectsInMemory { get; set; } = 50_000;

    public long PartRevision => Interlocked.Read(ref _partRevision);
    public long DefectRevision => Interlocked.Read(ref _defectRevision);

    public RollSession CurrentSession
    {
        get
        {
            lock (_lock)
            {
                return _currentSession;
            }
        }
    }

    public event EventHandler<RollDefectItem>? OnDefectRecorded;
    public event EventHandler<RollSession>? OnSessionStarted;
    public event EventHandler<RollSession>? OnSessionEnded;

    public RollDefectManager()
    {
    }

    /// <summary>
    /// Cập nhật tên Job cho phiên hiện tại nếu đang để mặc định hoặc rỗng.
    /// </summary>
    public void EnsureJobName(string? jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName)) return;

        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(_currentSession.JobName) ||
                string.Equals(_currentSession.JobName, "DefaultJob", StringComparison.OrdinalIgnoreCase))
            {
                _currentSession.JobName = jobName.Trim();
            }
        }
    }

    /// <summary>
    /// Lấy ảnh chụp bất biến (thread-safe) của phiên cuộn hiện tại để UI render không bị lỗi sửa collection.
    /// Chỉ copy mảng Defects khi <see cref="DefectRevision"/> thay đổi.
    /// </summary>
    public RollSessionSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            long defectRev = Interlocked.Read(ref _defectRevision);
            if (_cachedSnapshotDefectRevision != defectRev)
            {
                _cachedDefectsSnapshot = _currentSession.Defects.Count == 0
                    ? Array.Empty<RollDefectItem>()
                    : _currentSession.Defects.ToArray();
                _cachedSnapshotDefectRevision = defectRev;
            }

            var s = _currentSession;
            int totalDefects = s.Defects.Count;
            int rejectCount = 0;
            int warningCount = 0;
            for (int i = 0; i < totalDefects; i++)
            {
                var sev = s.Defects[i].Severity;
                if (sev >= DefectSeverity.Reject) rejectCount++;
                else if (sev == DefectSeverity.Warning) warningCount++;
            }

            return new RollSessionSnapshot(
                SessionId: s.SessionId,
                LotNumber: s.LotNumber,
                OperatorName: s.OperatorName,
                JobName: s.JobName,
                StartTime: s.StartTime,
                EndTime: s.EndTime,
                TotalPartsInspected: s.TotalPartsInspected,
                OkPartsCount: s.OkPartsCount,
                NgPartsCount: s.NgPartsCount,
                TotalDefectsCount: totalDefects,
                RejectCount: rejectCount,
                WarningCount: warningCount,
                QualityYieldPercentage: s.QualityYieldPercentage,
                TotalLengthMeters: s.TotalLengthMeters,
                RollWidthMm: s.RollWidthMm,
                PartRevision: Interlocked.Read(ref _partRevision),
                DefectRevision: defectRev,
                Defects: _cachedDefectsSnapshot);
        }
    }

    /// <summary>
    /// Tạo bản sao an toàn đa luồng của <see cref="RollSession"/> để xuất báo cáo CSV/JSON/HTML khi máy đang chạy.
    /// </summary>
    public RollSession CreateSessionClone()
    {
        lock (_lock)
        {
            var s = _currentSession;
            return new RollSession
            {
                SessionId = s.SessionId,
                LotNumber = s.LotNumber,
                OperatorName = s.OperatorName,
                JobName = s.JobName,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                TotalPartsInspected = s.TotalPartsInspected,
                OkPartsCount = s.OkPartsCount,
                NgPartsCount = s.NgPartsCount,
                TotalLengthMeters = s.TotalLengthMeters,
                RollWidthMm = s.RollWidthMm,
                Defects = new List<RollDefectItem>(s.Defects)
            };
        }
    }

    /// <summary>
    /// Bắt đầu một phiên cuộn mới
    /// </summary>
    public RollSession StartSession(string lotNumber = "LOT-001", string operatorName = "Operator", string jobName = "DefaultJob", double rollWidthMm = 500.0)
    {
        RollSession started;
        lock (_lock)
        {
            _currentSession = new RollSession
            {
                SessionId = $"ROLL-{DateTime.Now:yyyyMMdd-HHmmss}",
                LotNumber = lotNumber,
                OperatorName = operatorName,
                JobName = string.IsNullOrWhiteSpace(jobName) ? "DefaultJob" : jobName.Trim(),
                RollWidthMm = rollWidthMm,
                StartTime = DateTime.UtcNow
            };
            InvalidateAndBumpRevisionsLocked(defectChanged: true);
            started = _currentSession;
        }

        OnSessionStarted?.Invoke(this, started);
        return started;
    }

    /// <summary>
    /// Khởi tạo lại một phiên cuộn mới (alias)
    /// </summary>
    public RollSession StartNewSession(string rollId = "LOT-001", double rollWidthMm = 500.0, double initialMeters = 0.0, string? jobName = null)
    {
        RollSession started;
        lock (_lock)
        {
            _currentSession = new RollSession
            {
                SessionId = string.IsNullOrWhiteSpace(rollId) ? $"ROLL-{DateTime.Now:yyyyMMdd-HHmmss}" : rollId,
                LotNumber = rollId,
                JobName = string.IsNullOrWhiteSpace(jobName) ? "DefaultJob" : jobName.Trim(),
                RollWidthMm = rollWidthMm,
                TotalLengthMeters = initialMeters,
                StartTime = DateTime.UtcNow
            };
            InvalidateAndBumpRevisionsLocked(defectChanged: true);
            started = _currentSession;
        }

        OnSessionStarted?.Invoke(this, started);
        return started;
    }

    /// <summary>
    /// Kết thúc phiên cuộn hiện tại
    /// </summary>
    public RollSession EndSession(double? finalLengthMeters = null)
    {
        RollSession ended;
        lock (_lock)
        {
            _currentSession.EndTime = DateTime.UtcNow;
            if (finalLengthMeters.HasValue && finalLengthMeters.Value > 0)
            {
                _currentSession.TotalLengthMeters = finalLengthMeters.Value;
            }

            Interlocked.Increment(ref _partRevision);
            ended = _currentSession;
        }

        OnSessionEnded?.Invoke(this, ended);
        return ended;
    }

    /// <summary>
    /// Ghi nhận 1 con hàng đã kiểm tra theo số thứ tự con hàng (#1, #2, ..., #N) — dùng cho máy không có encoder.
    /// Trích xuất đầy đủ lỗi từ mọi tool Vision bị NG trong <see cref="InspectionResult"/>.
    /// </summary>
    public List<RollDefectItem> RecordInspectionPart(
        InspectionResult result,
        FrameMetadata? meta = null,
        int frameWidth = 0,
        int frameHeight = 0,
        long? explicitPartIndex = null)
    {
        if (result == null) return new List<RollDefectItem>();

        var recordedItems = new List<RollDefectItem>();
        var unpositionedItems = new List<RollDefectItem>();
        DateTime timestamp = meta?.HostTimestamp ?? DateTime.UtcNow;

        lock (_lock)
        {
            long partIndex = explicitPartIndex.HasValue && explicitPartIndex.Value > 0
                ? Math.Max(_currentSession.TotalPartsInspected + 1, explicitPartIndex.Value)
                : _currentSession.TotalPartsInspected + 1;
            _currentSession.TotalPartsInspected = partIndex;

            if (meta != null && meta.WebPositionMm > 0)
            {
                double currentMeter = meta.WebPositionMm / 1000.0;
                if (currentMeter > _currentSession.TotalLengthMeters)
                {
                    _currentSession.TotalLengthMeters = currentMeter;
                }
            }

            double rollWidth = _currentSession.RollWidthMm > 0 ? _currentSession.RollWidthMm : 500.0;
            double mmPerPx = meta?.MmPerPixel ?? 0.0;

            void AddItem(
                string defectType,
                string detailMessage,
                DefectBox bbox,
                double areaPx,
                double? rawCenterX,
                double? rawCenterY,
                DefectSeverity severity = DefectSeverity.Reject)
            {
                double cx = rawCenterX ?? (bbox.Width > 0 ? bbox.X + bbox.Width / 2.0 : 0.0);
                double cy = rawCenterY ?? (bbox.Height > 0 ? bbox.Y + bbox.Height / 2.0 : 0.0);
                bool hasSpatialX = false;
                double normX = 0.5;
                double webX = 0.0;
                double webY = 0.0;

                if (meta != null && (cx > 0 || cy > 0))
                {
                    (webX, webY) = meta.ConvertToWebCoordinates(cx, cy);
                }
                else if (meta != null)
                {
                    webY = meta.WebPositionMm;
                }

                if (frameWidth > 0 && rawCenterX.HasValue && cx > 0)
                {
                    normX = Math.Clamp(cx / frameWidth, 0.03, 0.97);
                    hasSpatialX = true;
                }
                else if (meta != null && webX > 0 && rollWidth > 0)
                {
                    normX = Math.Clamp(webX / rollWidth, 0.03, 0.97);
                    hasSpatialX = true;
                }

                var item = new RollDefectItem
                {
                    RollSessionId = _currentSession.SessionId,
                    FrameIndex = meta?.FrameIndex ?? partIndex,
                    PartIndex = partIndex,
                    NormalizedX = normX,
                    DetailMessage = detailMessage,
                    Timestamp = timestamp,
                    DefectType = string.IsNullOrWhiteSpace(defectType) ? "Defect" : defectType,
                    Severity = severity,
                    WebX_Mm = webX,
                    WebY_Mm = webY,
                    Width_Mm = bbox.Width > 0 && mmPerPx > 0 ? bbox.Width * mmPerPx : 0.0,
                    Length_Mm = bbox.Height > 0 && mmPerPx > 0 ? bbox.Height * mmPerPx : 0.0,
                    Area_Mm2 = areaPx > 0 && mmPerPx > 0 ? areaPx * mmPerPx * mmPerPx : 0.0,
                    BoundingBox = bbox
                };

                if (!hasSpatialX)
                {
                    unpositionedItems.Add(item);
                }

                recordedItems.Add(item);
            }

            // 1. DefectDetectionResult
            if (result.Defects != null && result.Defects.Defects.Count > 0)
            {
                var topDefects = result.Defects.Defects
                    .OrderByDescending(d => d.Area)
                    .Take(MaxDefectsPerToolPerPart);
                foreach (var defectBlob in topDefects)
                {
                    string type = defectBlob.Type ?? "Defect";
                    var bb = defectBlob.BoundingBox;
                    double cx = bb.X + bb.Width / 2.0;
                    double cy = bb.Y + bb.Height / 2.0;
                    AddItem(
                        type,
                        $"{type} ({bb.Width}×{bb.Height} px, S={defectBlob.Area:0} px²)",
                        new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                        defectBlob.Area,
                        cx,
                        cy);
                }
            }

            // 2. BlobDetections (CHỈ ghi lỗi khi tool bị Fail/NG)
            if (result.BlobDetections != null)
            {
                foreach (var blobResult in result.BlobDetections)
                {
                    if (blobResult == null || blobResult.Pass) continue;

                    string toolType = $"Blob: {blobResult.Name}";
                    string summary = $"Số đốm {blobResult.Count} (tối đa {blobResult.MaxAllowedBlobs})";
                    if (blobResult.Blobs != null && blobResult.Blobs.Count > 0)
                    {
                        var topBlobs = blobResult.Blobs
                            .OrderByDescending(b => b.Area)
                            .Take(MaxDefectsPerToolPerPart);
                        foreach (var blob in topBlobs)
                        {
                            var bb = blob.BoundingBox;
                            AddItem(
                                toolType,
                                $"{summary} • {bb.Width}×{bb.Height} px",
                                new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                                blob.Area,
                                bb.X + bb.Width / 2.0,
                                bb.Y + bb.Height / 2.0);
                        }
                    }
                    else
                    {
                        AddItem(toolType, summary, default, 0.0, null, null);
                    }
                }
            }

            // 3. SurfaceCompares (CHỈ ghi lỗi khi tool bị Fail/NG)
            if (result.SurfaceCompares != null)
            {
                foreach (var surfResult in result.SurfaceCompares)
                {
                    if (surfResult == null || surfResult.Pass) continue;

                    string toolType = $"Surface: {surfResult.Name}";
                    string summary = $"Phát hiện {surfResult.Count} điểm lỗi (MaxArea: {surfResult.MaxArea:0} px)";
                    if (surfResult.Defects != null && surfResult.Defects.Count > 0)
                    {
                        var topDefects = surfResult.Defects
                            .OrderByDescending(d => d.Area)
                            .Take(MaxDefectsPerToolPerPart);
                        foreach (var defect in topDefects)
                        {
                            var bb = defect.BoundingBox;
                            AddItem(
                                toolType,
                                $"{summary} • {bb.Width}×{bb.Height} px",
                                new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                                defect.Area,
                                bb.X + bb.Width / 2.0,
                                bb.Y + bb.Height / 2.0);
                        }
                    }
                    else
                    {
                        AddItem(toolType, summary, default, surfResult.MaxArea, null, null);
                    }
                }
            }

            // 4. Các tool Vision khác bị NG khi !result.Pass
            if (!result.Pass)
            {
                ExtractOtherFailedTools(result, AddItem);

                // Fallback nếu !result.Pass (ví dụ MasterJudge NG) mà chưa trích xuất được lỗi cụ thể nào
                if (recordedItems.Count == 0)
                {
                    AddItem(
                        "Inspection_NG",
                        "Con hàng không đạt tiêu chí kiểm tra",
                        default,
                        0.0,
                        null,
                        null);
                }
            }

            // Rải đều NormalizedX cho các mục không có tọa độ không gian trong cùng 1 con hàng
            if (unpositionedItems.Count > 1)
            {
                for (int i = 0; i < unpositionedItems.Count; i++)
                {
                    unpositionedItems[i].NormalizedX = 0.25 + (0.5 * i / (unpositionedItems.Count - 1));
                }
            }

            bool partIsNg = !result.Pass || recordedItems.Count > 0;
            if (partIsNg) _currentSession.NgPartsCount++;
            else _currentSession.OkPartsCount++;

            for (int i = 0; i < recordedItems.Count; i++)
            {
                AddDefectLocked(recordedItems[i]);
            }

            InvalidateAndBumpRevisionsLocked(defectChanged: recordedItems.Count > 0);
        }

        for (int i = 0; i < recordedItems.Count; i++)
        {
            OnDefectRecorded?.Invoke(this, recordedItems[i]);
        }

        return recordedItems;
    }

    /// <summary>
    /// Ghi nhận 1 con hàng lỗi exception (khi không tạo được <see cref="InspectionResult"/> trong chế độ chạy liên tục).
    /// </summary>
    public RollDefectItem RecordErrorPart(string errorMessage, DateTime? timestamp = null)
    {
        RollDefectItem item;
        lock (_lock)
        {
            long partIndex = _currentSession.TotalPartsInspected + 1;
            _currentSession.TotalPartsInspected = partIndex;
            _currentSession.NgPartsCount++;

            item = new RollDefectItem
            {
                RollSessionId = _currentSession.SessionId,
                FrameIndex = partIndex,
                PartIndex = partIndex,
                NormalizedX = 0.5,
                DetailMessage = string.IsNullOrWhiteSpace(errorMessage) ? "Lỗi khi chạy Flow" : errorMessage,
                Timestamp = timestamp ?? DateTime.UtcNow,
                DefectType = "Flow_Error",
                Severity = DefectSeverity.Critical
            };

            AddDefectLocked(item);
            InvalidateAndBumpRevisionsLocked(defectChanged: true);
        }

        OnDefectRecorded?.Invoke(this, item);
        return item;
    }

    /// <summary>
    /// [Tương thích ngược cho ShiftRegister/Test cũ] Trích xuất các vết lỗi tường minh từ Defects/BlobDetections/SurfaceCompares.
    /// Không tự sinh generic NG khi !result.Pass để giữ nguyên hành vi các test Encoder & Soak Test cũ.
    /// </summary>
    public List<RollDefectItem> RecordDefectsFromInspectionResult(InspectionResult result, FrameMetadata? meta, Mat? frame = null)
    {
        if (result == null || meta == null) return new List<RollDefectItem>();

        var recordedItems = new List<RollDefectItem>();
        int frameWidth = frame != null && !frame.IsDisposed && !frame.Empty() ? frame.Width : 0;

        lock (_lock)
        {
            long partIndex = _currentSession.TotalPartsInspected + 1;
            _currentSession.TotalPartsInspected = partIndex;

            // Cập nhật mét dài hiện tại của cuộn
            double currentMeter = meta.WebPositionMm / 1000.0;
            if (currentMeter > _currentSession.TotalLengthMeters)
            {
                _currentSession.TotalLengthMeters = currentMeter;
            }

            double rollWidth = _currentSession.RollWidthMm > 0 ? _currentSession.RollWidthMm : 500.0;

            double ResolveNormX(double cx, double webX)
            {
                if (frameWidth > 0 && cx > 0) return Math.Clamp(cx / frameWidth, 0.03, 0.97);
                if (webX > 0 && rollWidth > 0) return Math.Clamp(webX / rollWidth, 0.03, 0.97);
                return 0.5;
            }

            // 1. Trích xuất từ DefectDetectionResult (White/Black Spots, Pinholes, Scratches)
            if (result.Defects != null && result.Defects.Defects.Count > 0)
            {
                foreach (var defectBlob in result.Defects.Defects)
                {
                    double centerX = defectBlob.BoundingBox.X + (defectBlob.BoundingBox.Width / 2.0);
                    double centerY = defectBlob.BoundingBox.Y + (defectBlob.BoundingBox.Height / 2.0);

                    var (webX, webY) = meta.ConvertToWebCoordinates(centerX, centerY);
                    string type = defectBlob.Type ?? "Defect";

                    var item = new RollDefectItem
                    {
                        RollSessionId = _currentSession.SessionId,
                        FrameIndex = meta.FrameIndex,
                        PartIndex = partIndex,
                        NormalizedX = ResolveNormX(centerX, webX),
                        DetailMessage = $"{type} ({defectBlob.BoundingBox.Width}×{defectBlob.BoundingBox.Height} px)",
                        Timestamp = meta.HostTimestamp,
                        DefectType = type,
                        Severity = DefectSeverity.Reject,
                        WebX_Mm = webX,
                        WebY_Mm = webY,
                        Width_Mm = defectBlob.BoundingBox.Width * meta.MmPerPixel,
                        Length_Mm = defectBlob.BoundingBox.Height * meta.MmPerPixel,
                        Area_Mm2 = defectBlob.Area * meta.MmPerPixel * meta.MmPerPixel,
                        BoundingBox = new DefectBox(defectBlob.BoundingBox.X, defectBlob.BoundingBox.Y, defectBlob.BoundingBox.Width, defectBlob.BoundingBox.Height)
                    };

                    AddDefectLocked(item);
                    recordedItems.Add(item);
                }
            }

            // 2. Trích xuất từ BlobDetections
            if (result.BlobDetections != null)
            {
                foreach (var blobResult in result.BlobDetections)
                {
                    if (blobResult.Blobs != null && blobResult.Blobs.Count > 0)
                    {
                        foreach (var blob in blobResult.Blobs)
                        {
                            double centerX = blob.BoundingBox.X + (blob.BoundingBox.Width / 2.0);
                            double centerY = blob.BoundingBox.Y + (blob.BoundingBox.Height / 2.0);
                            var (webX, webY) = meta.ConvertToWebCoordinates(centerX, centerY);
                            var item = new RollDefectItem
                            {
                                RollSessionId = _currentSession.SessionId,
                                FrameIndex = meta.FrameIndex,
                                PartIndex = partIndex,
                                NormalizedX = ResolveNormX(centerX, webX),
                                DetailMessage = $"{blobResult.Name} ({blob.BoundingBox.Width}×{blob.BoundingBox.Height} px)",
                                Timestamp = meta.HostTimestamp,
                                DefectType = $"{blobResult.Name}_Blob",
                                Severity = DefectSeverity.Reject,
                                WebX_Mm = webX,
                                WebY_Mm = webY,
                                Width_Mm = blob.BoundingBox.Width * meta.MmPerPixel,
                                Length_Mm = blob.BoundingBox.Height * meta.MmPerPixel,
                                Area_Mm2 = blob.Area * meta.MmPerPixel * meta.MmPerPixel,
                                BoundingBox = new DefectBox(blob.BoundingBox.X, blob.BoundingBox.Y, blob.BoundingBox.Width, blob.BoundingBox.Height)
                            };

                            AddDefectLocked(item);
                            recordedItems.Add(item);
                        }
                    }
                }
            }

            // 3. Trích xuất từ SurfaceCompares
            if (result.SurfaceCompares != null)
            {
                foreach (var surfResult in result.SurfaceCompares)
                {
                    if (!surfResult.Pass && surfResult.Defects != null && surfResult.Defects.Count > 0)
                    {
                        foreach (var defect in surfResult.Defects)
                        {
                            double centerX = defect.BoundingBox.X + (defect.BoundingBox.Width / 2.0);
                            double centerY = defect.BoundingBox.Y + (defect.BoundingBox.Height / 2.0);
                            var (webX, webY) = meta.ConvertToWebCoordinates(centerX, centerY);
                            var item = new RollDefectItem
                            {
                                RollSessionId = _currentSession.SessionId,
                                FrameIndex = meta.FrameIndex,
                                PartIndex = partIndex,
                                NormalizedX = ResolveNormX(centerX, webX),
                                DetailMessage = $"{surfResult.Name} ({defect.BoundingBox.Width}×{defect.BoundingBox.Height} px)",
                                Timestamp = meta.HostTimestamp,
                                DefectType = $"{surfResult.Name}_Surface",
                                Severity = DefectSeverity.Reject,
                                WebX_Mm = webX,
                                WebY_Mm = webY,
                                Width_Mm = defect.BoundingBox.Width * meta.MmPerPixel,
                                Length_Mm = defect.BoundingBox.Height * meta.MmPerPixel,
                                Area_Mm2 = defect.Area * meta.MmPerPixel * meta.MmPerPixel,
                                BoundingBox = new DefectBox(defect.BoundingBox.X, defect.BoundingBox.Y, defect.BoundingBox.Width, defect.BoundingBox.Height)
                            };

                            AddDefectLocked(item);
                            recordedItems.Add(item);
                        }
                    }
                }
            }

            if (recordedItems.Count > 0) _currentSession.NgPartsCount++;
            else _currentSession.OkPartsCount++;

            InvalidateAndBumpRevisionsLocked(defectChanged: recordedItems.Count > 0);
        }

        for (int i = 0; i < recordedItems.Count; i++)
        {
            OnDefectRecorded?.Invoke(this, recordedItems[i]);
        }

        return recordedItems;
    }

    private static void ExtractOtherFailedTools(
        InspectionResult result,
        Action<string, string, DefectBox, double, double?, double?, DefectSeverity> addItem)
    {
        if (result.OriginsByName.Count > 0)
        {
            foreach (var ori in result.OriginsByName.Values)
            {
                if (ori == null || ori.Pass) continue;
                var bb = ori.MatchRect;
                addItem(
                    $"Origin: {ori.Name}",
                    $"Score {ori.Score:F3} < Ngưỡng {ori.Threshold:F2}",
                    new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                    0.0,
                    ori.Position.X > 0 ? ori.Position.X : null,
                    ori.Position.Y > 0 ? ori.Position.Y : null,
                    DefectSeverity.Reject);
            }
        }
        else if (result.Origin != null && !result.Origin.Pass)
        {
            var ori = result.Origin;
            var bb = ori.MatchRect;
            addItem(
                $"Origin: {ori.Name}",
                $"Score {ori.Score:F3} < Ngưỡng {ori.Threshold:F2}",
                new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                0.0,
                ori.Position.X > 0 ? ori.Position.X : null,
                ori.Position.Y > 0 ? ori.Position.Y : null,
                DefectSeverity.Reject);
        }

        foreach (var p in result.Points)
        {
            if (p.Pass) continue;
            var bb = p.MatchRect;
            addItem(
                $"Point: {p.Name}",
                $"Score {p.Score:F3} < Ngưỡng {p.Threshold:F2}",
                new DefectBox(bb.X, bb.Y, bb.Width, bb.Height),
                0.0,
                p.Position.X > 0 ? p.Position.X : null,
                p.Position.Y > 0 ? p.Position.Y : null,
                DefectSeverity.Reject);
        }

        foreach (var l in result.Lines)
        {
            if (l.Found) continue;
            addItem($"Line: {l.Name}", "Không tìm thấy đủ cạnh", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var cal in result.Calipers)
        {
            if (cal.Found) continue;
            addItem($"Caliper: {cal.Name}", "Không tìm thấy đường biên", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var cf in result.CircleFinders)
        {
            if (cf.Found) continue;
            addItem($"CircleFinder: {cf.Name}", "Không tìm thấy đường tròn", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var d in result.Distances)
        {
            if (d.Pass) continue;
            addItem($"Distance: {d.Name}", $"Đo {d.Value:F3} ngoài [{d.Nominal + d.TolMinus:F3}, {d.Nominal + d.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var l2l in result.LineToLineDistances)
        {
            if (l2l.Pass) continue;
            addItem($"LineLineDist: {l2l.Name}", $"Đo {l2l.Value:F3} ngoài [{l2l.Nominal + l2l.TolMinus:F3}, {l2l.Nominal + l2l.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var p2l in result.PointToLineDistances)
        {
            if (p2l.Pass) continue;
            addItem($"PointLineDist: {p2l.Name}", $"Đo {p2l.Value:F3} ngoài [{p2l.Nominal + p2l.TolMinus:F3}, {p2l.Nominal + p2l.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var sld in result.SegmentLineDistances)
        {
            if (sld.Pass) continue;
            addItem($"SegmentLineDist: {sld.Name}", $"Đo {sld.Value:F3} ngoài [{sld.Nominal + sld.TolMinus:F3}, {sld.Nominal + sld.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var a in result.Angles)
        {
            if (a.Pass) continue;
            addItem($"Angle: {a.Name}", $"Góc {a.ValueDeg:F2}° ngoài [{a.Nominal + a.TolMinus:F2}, {a.Nominal + a.TolPlus:F2}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var ep in result.EdgePairs)
        {
            if (ep.Pass) continue;
            addItem($"EdgePair: {ep.Name}", $"Đo {ep.Value:F3} ngoài [{ep.Nominal + ep.TolMinus:F3}, {ep.Nominal + ep.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var epd in result.EdgePairDetections)
        {
            if (epd.Pass) continue;
            addItem($"EdgePairDetect: {epd.Name}", $"Đo {epd.Value:F3} ngoài [{epd.Nominal + epd.TolMinus:F3}, {epd.Nominal + epd.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var lpd in result.LinePairDetections)
        {
            if (lpd.Pass) continue;
            addItem($"LinePairDetect: {lpd.Name}", $"Đo {lpd.Value:F3} ngoài [{lpd.Nominal + lpd.TolMinus:F3}, {lpd.Nominal + lpd.TolPlus:F3}]", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var dia in result.Diameters)
        {
            if (dia.Pass) continue;
            addItem(
                $"Diameter: {dia.Name}",
                $"Đường kính {dia.Value:F3} ngoài [{dia.Nominal + dia.TolMinus:F3}, {dia.Nominal + dia.TolPlus:F3}]",
                default,
                0.0,
                dia.Center.X > 0 ? dia.Center.X : null,
                dia.Center.Y > 0 ? dia.Center.Y : null,
                DefectSeverity.Reject);
        }

        foreach (var c in result.Conditions)
        {
            if (c.Pass) continue;
            string errStr = string.IsNullOrWhiteSpace(c.Error) ? string.Empty : $" ({c.Error})";
            addItem($"Condition: {c.Name}", $"Biểu thức [{c.Expression}] sai{errStr}", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var cc in result.ContourCompares)
        {
            if (cc.Pass) continue;
            addItem($"ContourCompare: {cc.Name}", $"Score {cc.MatchScore:F3}, MaxDist {cc.MaxDistancePx:F2} px", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var oc in result.ObjectCountings)
        {
            if (oc.Pass) continue;
            addItem($"ObjectCounting: {oc.Name}", $"Đếm {oc.FoundCount} (yêu cầu {oc.MinCount}..{oc.MaxCount})", default, 0.0, null, null, DefectSeverity.Reject);
        }

        foreach (var cd in result.CodeDetections)
        {
            if (cd.Pass) continue;
            string detail = !cd.Found
                ? "Không đọc được mã (Barcode/QR)"
                : $"Mã '{cd.Text}' ≠ '{cd.ExpectedSpec}'";
            var bb = cd.BoundingBox;
            addItem(
                $"CodeDetection: {cd.Name}",
                detail,
                cd.Found ? new DefectBox(bb.X, bb.Y, bb.Width, bb.Height) : default,
                0.0,
                cd.Found && bb.Width > 0 ? bb.X + bb.Width / 2.0 : null,
                cd.Found && bb.Height > 0 ? bb.Y + bb.Height / 2.0 : null,
                DefectSeverity.Reject);
        }

        foreach (var ocr in result.Ocrs)
        {
            if (ocr.Pass) continue;
            string detail = ocr.Found
                ? $"'{ocr.RecognizedText}' ≠ '{ocr.ExpectedSpec}'"
                : $"Không đọc được ký tự (spec: '{ocr.ExpectedSpec}')";
            var bb = ocr.BoundingBox;
            addItem(
                $"OCR: {ocr.Name}",
                detail,
                ocr.Found ? new DefectBox(bb.X, bb.Y, bb.Width, bb.Height) : default,
                0.0,
                ocr.Found && bb.Width > 0 ? bb.X + bb.Width / 2.0 : null,
                ocr.Found && bb.Height > 0 ? bb.Y + bb.Height / 2.0 : null,
                DefectSeverity.Reject);
        }

        foreach (var col in result.ColorDiffs)
        {
            if (col.Pass) continue;
            addItem($"ColorDiff: {col.Name}", $"ΔE = {col.DeltaE:F2} > {col.MaxDeltaE:F2}", default, 0.0, null, null, DefectSeverity.Reject);
        }
    }

    private void InvalidateAndBumpRevisionsLocked(bool defectChanged)
    {
        Interlocked.Increment(ref _partRevision);
        if (defectChanged)
        {
            Interlocked.Increment(ref _defectRevision);
            _cachedSnapshotDefectRevision = -1;
        }
    }

    /// <summary>
    /// Thêm vết lỗi vào phiên hiện tại (đã trong lock) và dọn bớt nếu vượt ngưỡng bộ nhớ.
    /// </summary>
    private void AddDefectLocked(RollDefectItem item)
    {
        _currentSession.Defects.Add(item);

        var max = MaxDefectsInMemory;
        if (max <= 0 || _currentSession.Defects.Count <= max)
        {
            return;
        }

        // Giữ lại các vết lỗi mới nhất, loại bỏ dần các vết lỗi cũ nhất.
        int removeCount = _currentSession.Defects.Count - max;
        if (removeCount > 0)
        {
            _currentSession.Defects.RemoveRange(0, removeCount);
        }
    }
}
