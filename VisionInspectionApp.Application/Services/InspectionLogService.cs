using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Triển khai dịch vụ quản lý Lịch sử kiểm tra với Background Channel Worker (Zero-latency logging)
/// </summary>
public sealed class InspectionLogService : IInspectionLogService
{
    private static readonly string DefaultHistoryDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VisionInspectionApp", "History");

    /// <summary>
    /// Cho phép tuần tự hóa / giải tuần tự hóa <see cref="double.NaN"/>, <see cref="double.PositiveInfinity"/>,
    /// <see cref="double.NegativeInfinity"/> — các tool đo (Distance/Angle/EdgePair/LinePair/Diameter...) trả về
    /// <c>double.NaN</c> khi không tìm thấy đối tượng (NG). Thiếu tùy chọn này sẽ làm <see cref="JsonSerializer"/>
    /// ném <see cref="ArgumentException"/> khiến toàn bộ file <c>parts_&lt;sessionId&gt;.json</c> không bao giờ được ghi.
    /// </summary>
    private static readonly JsonSerializerOptions PartsJsonOptions = new()
    {
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly string _historyDir;
    private readonly string _sessionsIndexFile;

    private readonly ConcurrentDictionary<string, InspectionSessionRecord> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<InspectionPartRecord>> _partsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _dirtySessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly object _ioLock = new();

    /// <summary>
    /// Giới hạn số bản ghi con hàng giữ trong RAM cho mỗi phiên để chạy Continuous lâu dài không phình bộ nhớ.
    /// Khi chốt phiên hoặc flush định kỳ, các bản ghi mới nhất được lưu xuống đĩa.
    /// </summary>
    public int MaxPartsInMemoryPerSession { get; set; } = 20_000;

    private InspectionSessionRecord? _currentSession;
    private Channel<InspectionPartEnvelope>? _logChannel;
    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;

    /// <summary>Số thứ tự part đã được đẩy vào hàng đợi log.</summary>
    private long _enqueuedSequence;

    /// <summary>Số thứ tự part cuối cùng đã được Background Worker xử lý xong.</summary>
    private long _processedSequence;

    private DateTime _lastPeriodicFlushUtc = DateTime.UtcNow;
    private int _partsSinceLastFlush;

    public InspectionSessionRecord? CurrentSession => _currentSession;

    public event EventHandler<InspectionSessionRecord>? SessionUpdated;
    public event EventHandler<InspectionPartRecord>? PartLogged;

    public InspectionLogService() : this(DefaultHistoryDir)
    {
    }

    public InspectionLogService(string historyDir)
    {
        _historyDir = string.IsNullOrWhiteSpace(historyDir) ? DefaultHistoryDir : historyDir;
        _sessionsIndexFile = Path.Combine(_historyDir, "sessions_index.json");

        try
        {
            if (!Directory.Exists(_historyDir))
            {
                Directory.CreateDirectory(_historyDir);
            }
            LoadSessionsIndex();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Init error: {ex.Message}");
        }

        StartBackgroundWorker();
    }

    private void StartBackgroundWorker()
    {
        _workerCts = new CancellationTokenSource();
        var options = new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        };
        _logChannel = Channel.CreateBounded<InspectionPartEnvelope>(options);

        var token = _workerCts.Token;
        _workerTask = Task.Run(async () =>
        {
            if (_logChannel == null) return;
            var reader = _logChannel.Reader;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    while (await reader.WaitToReadAsync(token))
                    {
                        int lastSessionTotal = 0;
                        while (reader.TryRead(out var env))
                        {
                            try
                            {
                                lastSessionTotal = ProcessPartEnvelope(env);
                                double periodicSec = lastSessionTotal > 2000 ? 15.0 : 5.0;
                                if (_partsSinceLastFlush >= 100 && (DateTime.UtcNow - _lastPeriodicFlushUtc).TotalSeconds >= periodicSec)
                                {
                                    FlushDirtySessionsToDisk();
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[InspectionLogWorker] Process error: {ex.Message}");
                            }
                        }

                        // Khi burst vừa xả xong: flush định kỳ (mỗi 3s/15s hoặc phiên nhỏ <= 20 con hàng)
                        // để tránh mất dữ liệu chi tiết nếu ứng dụng bị tắt đột ngột giữa ca chạy.
                        double burstSec = lastSessionTotal > 2000 ? 15.0 : 3.0;
                        if (!_dirtySessions.IsEmpty &&
                            ((DateTime.UtcNow - _lastPeriodicFlushUtc).TotalSeconds >= burstSec || lastSessionTotal <= 20))
                        {
                            FlushDirtySessionsToDisk();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[InspectionLogWorker] Loop error: {ex.Message}");
                }
            }
        }, token);
    }

    private int ProcessPartEnvelope(InspectionPartEnvelope env)
    {
        int sessionTotal = 0;
        try
        {
            var session = _sessions.TryGetValue(env.SessionId, out var s) ? s : null;
            if (session == null) return 0;

            var part = env.Part;

            lock (_lock)
            {
                var list = _partsCache.GetOrAdd(env.SessionId, _ => new List<InspectionPartRecord>());
                list.Add(part);

                int maxParts = MaxPartsInMemoryPerSession;
                if (maxParts > 0 && list.Count > maxParts)
                {
                    list.RemoveRange(0, list.Count - maxParts);
                }

                session.TotalParts++;
                if (part.Pass) session.PassParts++;
                else session.FailParts++;
                sessionTotal = session.TotalParts;
            }

            _dirtySessions[env.SessionId] = 1;
            Interlocked.Increment(ref _partsSinceLastFlush);

            PartLogged?.Invoke(this, part);
            SessionUpdated?.Invoke(this, session);
        }
        finally
        {
            // Đánh dấu đã xử lý xong part này — EndSessionAsync dùng mốc này để biết
            // khi nào toàn bộ kết quả đã được ghi xong trước khi chốt phiên.
            // (Channel có SingleReader => thứ tự xử lý trùng với thứ tự enqueue.)
            Interlocked.Exchange(ref _processedSequence, env.Sequence);
        }

        return sessionTotal;
    }

    private void FlushDirtySessionsToDisk()
    {
        try
        {
            var dirtyIds = _dirtySessions.Keys.ToList();
            if (dirtyIds.Count == 0) return;

            foreach (var sessionId in dirtyIds)
            {
                _dirtySessions.TryRemove(sessionId, out _);
                SaveSessionPartsToDisk(sessionId);
            }

            SaveSessionsIndex();
            _lastPeriodicFlushUtc = DateTime.UtcNow;
            Interlocked.Exchange(ref _partsSinceLastFlush, 0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Periodic flush error: {ex.Message}");
        }
    }

    public Task<InspectionSessionRecord> StartSessionAsync(string productName, string jobFilePath, string material = "-")
    {
        // Nếu vẫn còn phiên cũ chưa chốt, lưu toàn bộ parts của phiên cũ trước khi mở phiên mới
        var previousSession = _currentSession;
        if (previousSession != null && previousSession.IsRunning)
        {
            previousSession.EndTime ??= DateTime.Now;
            previousSession.IsRunning = false;
            SaveSessionPartsToDisk(previousSession.Id);
            _dirtySessions.TryRemove(previousSession.Id, out _);
            _partsCache.TryRemove(previousSession.Id, out _);
        }

        string resolvedProdName = productName;
        if (string.IsNullOrWhiteSpace(resolvedProdName) || resolvedProdName.Equals("Chưa gán", StringComparison.OrdinalIgnoreCase) || resolvedProdName.Equals("Sản phẩm Vision", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(jobFilePath))
            {
                resolvedProdName = Path.GetFileNameWithoutExtension(jobFilePath);
            }
        }
        if (string.IsNullOrWhiteSpace(resolvedProdName))
        {
            resolvedProdName = "Job_Default";
        }

        var session = new InspectionSessionRecord
        {
            Id = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"),
            SessionCode = $"SES-{DateTime.Now:yyyyMMdd-HHmmss}",
            ProductName = resolvedProdName,
            JobFilePath = jobFilePath ?? "",
            Material = string.IsNullOrWhiteSpace(material) ? "-" : material,
            StartTime = DateTime.Now,
            IsRunning = true
        };

        _sessions[session.Id] = session;
        _partsCache[session.Id] = new List<InspectionPartRecord>();
        _currentSession = session;

        SaveSessionsIndex();
        SessionUpdated?.Invoke(this, session);

        return Task.FromResult(session);
    }

    public async Task<InspectionSessionRecord?> EndSessionAsync()
    {
        var session = _currentSession;
        if (session == null) return null;

        // ✅ FIX: Đợi Background Worker xử lý hết các part còn nằm trong hàng đợi TRƯỚC khi chốt phiên.
        // Trước đây hàm này lưu file + xoá session NGAY, nên các kết quả vừa enqueue (đặc biệt là
        // con hàng CUỐI vừa kiểm tra xong khi bấm STOP) bị mất khỏi Lịch sử kiểm tra.
        try
        {
            await DrainPendingPartsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Drain error: {ex.Message}");
        }

        session.EndTime = DateTime.Now;
        session.IsRunning = false;

        // Chỉ xoá session hiện tại nếu nó vẫn đúng là session này
        // (tránh xoá nhầm phiên mới vừa được StartSessionAsync tạo ra trong lúc đang drain).
        if (ReferenceEquals(_currentSession, session))
        {
            _currentSession = null;
        }

        // Lưu dữ liệu parts của session ra đĩa rồi giải phóng cache RAM của phiên đã kết thúc
        _dirtySessions.TryRemove(session.Id, out _);
        SaveSessionPartsToDisk(session.Id);
        _partsCache.TryRemove(session.Id, out _);
        SaveSessionsIndex();

        SessionUpdated?.Invoke(this, session);

        return session;
    }

    public void UpdateCurrentSessionPlcTiming(TimeSpan pureRunTime, TimeSpan idleTime, TimeSpan stopWithErrorTime)
    {
        var session = _currentSession;
        if (session == null) return;

        double pureSec = Math.Max(0, pureRunTime.TotalSeconds);
        double idleSec = Math.Max(0, idleTime.TotalSeconds);
        double stopSec = Math.Max(0, stopWithErrorTime.TotalSeconds);

        bool changed = false;
        lock (_lock)
        {
            if (Math.Abs(session.PureRunSeconds - pureSec) >= 0.001 ||
                Math.Abs(session.IdleSeconds - idleSec) >= 0.001 ||
                Math.Abs(session.StopWithErrorSeconds - stopSec) >= 0.001)
            {
                session.PureRunSeconds = pureSec;
                session.IdleSeconds = idleSec;
                session.StopWithErrorSeconds = stopSec;
                changed = true;
            }
        }

        if (changed)
        {
            _dirtySessions[session.Id] = 1;
            SessionUpdated?.Invoke(this, session);
        }
    }

    public void RegisterCurrentSessionImageOutputFolder(string? folderPath)
    {
        var session = _currentSession;
        if (session == null || string.IsNullOrWhiteSpace(folderPath)) return;

        if (RegisterImageFolderOnSession(session, folderPath))
        {
            _dirtySessions[session.Id] = 1;
            SaveSessionsIndex();
            SessionUpdated?.Invoke(this, session);
        }
    }

    private bool RegisterImageFolderOnSession(InspectionSessionRecord session, string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;

        string normalized = folderPath.Trim();
        bool changed = false;
        lock (_lock)
        {
            session.ImageOutputFolders ??= new List<string>();
            if (!session.ImageOutputFolders.Any(f => string.Equals(f, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                session.ImageOutputFolders.Add(normalized);
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(session.ImageOutputFolderPath))
            {
                session.ImageOutputFolderPath = normalized;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Đợi Background Worker xử lý hết toàn bộ part đã enqueue (hoặc tối đa <paramref name="timeoutMs"/> ms).
    /// Có timeout để không bao giờ treo ứng dụng khi tắt máy/thay Job.
    /// </summary>
    private async Task DrainPendingPartsAsync(int timeoutMs = 3000)
    {
        var target = Interlocked.Read(ref _enqueuedSequence);
        if (target <= 0) return;

        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(50, timeoutMs));
        while (Interlocked.Read(ref _processedSequence) < target)
        {
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    public void EnqueueInspectionResult(InspectionResult result, VisionConfig? config, int partIndex)
    {
        var session = _currentSession;
        var channel = _logChannel;
        if (session == null || channel == null || result == null) return;

        // Ghi nhận thư mục lưu ảnh của phiên (từ file đã lưu thực tế hoặc dự kiến nếu phiên chưa có ảnh NG)
        bool folderChanged = false;
        if (result.ImageOutputs is { Count: > 0 })
        {
            foreach (var ioRes in result.ImageOutputs)
            {
                if (ioRes.Saved && !string.IsNullOrWhiteSpace(ioRes.SavedFilePath))
                {
                    var dir = Path.GetDirectoryName(ioRes.SavedFilePath);
                    if (RegisterImageFolderOnSession(session, dir))
                        folderChanged = true;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(session.ImageOutputFolderPath) && config != null)
        {
            var expectedDir = ImageOutputPathHelper.ResolvePrimaryExpectedFolderForSession(config, session);
            if (RegisterImageFolderOnSession(session, expectedDir))
                folderChanged = true;
        }

        if (folderChanged)
        {
            _dirtySessions[session.Id] = 1;
        }

        // Trích xuất bản ghi gọn nhẹ ngay trước khi đẩy vào channel để tránh ghim hàng nghìn InspectionResult nặng trong RAM
        var part = ExtractPartRecord(session.Id, partIndex, result, config);
        var env = new InspectionPartEnvelope
        {
            Sequence = Interlocked.Increment(ref _enqueuedSequence),
            SessionId = session.Id,
            Part = part
        };

        // Fire-and-forget: Đẩy vào channel không đợi, zero-latency cho vision loop
        channel.Writer.TryWrite(env);
    }

    public Task<IReadOnlyList<InspectionSessionRecord>> GetAllSessionsAsync()
    {
        var list = _sessions.Values
            .OrderByDescending(s => s.StartTime)
            .ToList();
        return Task.FromResult<IReadOnlyList<InspectionSessionRecord>>(list);
    }

    public async Task<IReadOnlyList<InspectionPartRecord>> GetPartsForSessionAsync(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
            return Array.Empty<InspectionPartRecord>();

        if (_partsCache.TryGetValue(sessionId, out var cachedList))
        {
            lock (_lock)
            {
                return cachedList.ToList();
            }
        }

        // Đọc từ file đĩa trên background thread nếu chưa nạp vào cache (tránh đơ UI khi phiên lớn)
        var diskList = await Task.Run(() => LoadSessionPartsFromDisk(sessionId)).ConfigureAwait(false);
        if (diskList.Count > 0)
        {
            _partsCache[sessionId] = diskList;
        }

        return diskList.ToList();
    }

    public Task<bool> DeleteSessionAsync(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return Task.FromResult(false);

        _sessions.TryRemove(sessionId, out _);
        _partsCache.TryRemove(sessionId, out _);
        _dirtySessions.TryRemove(sessionId, out _);

        try
        {
            string sessionFile = Path.Combine(_historyDir, $"parts_{sessionId}.json");
            if (File.Exists(sessionFile))
            {
                File.Delete(sessionFile);
            }
            SaveSessionsIndex();
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Delete session error: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    public Task ClearAllHistoryAsync()
    {
        _sessions.Clear();
        _partsCache.Clear();
        _dirtySessions.Clear();

        try
        {
            lock (_ioLock)
            {
                if (Directory.Exists(_historyDir))
                {
                    Directory.Delete(_historyDir, true);
                    Directory.CreateDirectory(_historyDir);
                }
            }
            SaveSessionsIndex();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] ClearAllHistory error: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    private static InspectionPartRecord ExtractPartRecord(string sessionId, int partIndex, InspectionResult res, VisionConfig? cfg)
    {
        var isCalibrated = cfg != null && cfg.PixelsPerMm > 0 && Math.Abs(cfg.PixelsPerMm - 1.0) > 1e-6;
        var distUnit = isCalibrated ? "mm" : "px";

        var part = new InspectionPartRecord
        {
            SessionId = sessionId,
            PartIndex = partIndex,
            Timestamp = DateTime.Now,
            Pass = res.Pass
        };

        var measurements = new List<InspectionItemMeasurement>();

        if (res.Distances != null)
        {
            foreach (var d in res.Distances)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = d.Name,
                    ToolType = "Distance",
                    Nominal = d.Nominal,
                    TolPlus = d.TolPlus,
                    TolMinus = d.TolMinus,
                    MeasuredValue = d.Value,
                    Unit = distUnit,
                    Pass = d.Pass
                });
            }
        }

        if (res.LineToLineDistances != null)
        {
            foreach (var d in res.LineToLineDistances)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = d.Name,
                    ToolType = "LineLineDist",
                    Nominal = d.Nominal,
                    TolPlus = d.TolPlus,
                    TolMinus = d.TolMinus,
                    MeasuredValue = d.Value,
                    Unit = distUnit,
                    Pass = d.Pass
                });
            }
        }

        if (res.PointToLineDistances != null)
        {
            foreach (var d in res.PointToLineDistances)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = d.Name,
                    ToolType = "PointLineDist",
                    Nominal = d.Nominal,
                    TolPlus = d.TolPlus,
                    TolMinus = d.TolMinus,
                    MeasuredValue = d.Value,
                    Unit = distUnit,
                    Pass = d.Pass
                });
            }
        }

        if (res.SegmentLineDistances != null)
        {
            foreach (var d in res.SegmentLineDistances)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = d.Name,
                    ToolType = "SegmentLineDist",
                    Nominal = d.Nominal,
                    TolPlus = d.TolPlus,
                    TolMinus = d.TolMinus,
                    MeasuredValue = d.Value,
                    Unit = distUnit,
                    Pass = d.Pass
                });
            }
        }

        if (res.Angles != null)
        {
            foreach (var a in res.Angles)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = a.Name,
                    ToolType = "Angle",
                    Nominal = a.Nominal,
                    TolPlus = a.TolPlus,
                    TolMinus = a.TolMinus,
                    MeasuredValue = a.ValueDeg,
                    Unit = "°",
                    Pass = a.Pass
                });
            }
        }

        if (res.Diameters != null)
        {
            foreach (var dia in res.Diameters)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = dia.Name,
                    ToolType = "Diameter",
                    Nominal = dia.Nominal,
                    TolPlus = dia.TolPlus,
                    TolMinus = dia.TolMinus,
                    MeasuredValue = dia.Value,
                    Unit = distUnit,
                    Pass = dia.Pass
                });
            }
        }

        if (res.EdgePairs != null)
        {
            foreach (var ep in res.EdgePairs)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = ep.Name,
                    ToolType = "EdgePair",
                    Nominal = ep.Nominal,
                    TolPlus = ep.TolPlus,
                    TolMinus = ep.TolMinus,
                    MeasuredValue = ep.Value,
                    Unit = distUnit,
                    Pass = ep.Pass
                });
            }
        }

        if (res.EdgePairDetections != null)
        {
            foreach (var epd in res.EdgePairDetections)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = epd.Name,
                    ToolType = "EdgePairDetect",
                    Nominal = epd.Nominal,
                    TolPlus = epd.TolPlus,
                    TolMinus = epd.TolMinus,
                    MeasuredValue = epd.Value,
                    Unit = distUnit,
                    Pass = epd.Pass
                });
            }
        }

        if (res.LinePairDetections != null)
        {
            foreach (var lpd in res.LinePairDetections)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = lpd.Name,
                    ToolType = "LinePairDetect",
                    Nominal = lpd.Nominal,
                    TolPlus = lpd.TolPlus,
                    TolMinus = lpd.TolMinus,
                    MeasuredValue = lpd.Value,
                    Unit = distUnit,
                    Pass = lpd.Pass
                });
            }
        }

        if (res.ColorDiffs != null)
        {
            foreach (var cd in res.ColorDiffs)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = cd.Name,
                    ToolType = "ColorDiff",
                    Nominal = 0.0,
                    TolPlus = cd.MaxDeltaE,
                    TolMinus = 0.0,
                    MeasuredValue = cd.DeltaE,
                    Unit = "ΔE",
                    Pass = cd.Pass
                });
            }
        }

        if (res.Calipers != null)
        {
            foreach (var cal in res.Calipers)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = cal.Name,
                    ToolType = "Caliper",
                    Nominal = 0.0,
                    TolPlus = 0.0,
                    TolMinus = 0.0,
                    MeasuredValue = cal.Found ? 1.0 : 0.0,
                    Unit = "found",
                    Pass = cal.Found
                });
            }
        }

        if (res.CircleFinders != null)
        {
            foreach (var cf in res.CircleFinders)
            {
                measurements.Add(new InspectionItemMeasurement
                {
                    ItemName = cf.Name,
                    ToolType = "CircleFinder",
                    Nominal = 0.0,
                    TolPlus = 0.0,
                    TolMinus = 0.0,
                    MeasuredValue = cf.Found ? cf.RadiusPx * 2 : 0.0,
                    Unit = distUnit,
                    Pass = cf.Found
                });
            }
        }

        part.Measurements = measurements;

        // Trích xuất lý do lỗi
        if (!part.Pass)
        {
            var failedItems = measurements.Where(m => !m.Pass).Select(m => $"{m.ItemName} ({m.MeasuredValue:F2} ∉ [{m.Lsl:F2}..{m.Usl:F2}])");
            part.DetailedReason = string.Join(", ", failedItems);
            if (string.IsNullOrEmpty(part.DetailedReason))
            {
                part.DetailedReason = "NG (Defect or Detection Fail)";
            }
        }

        return part;
    }

    private void LoadSessionsIndex()
    {
        if (!File.Exists(_sessionsIndexFile)) return;
        try
        {
            string json = File.ReadAllText(_sessionsIndexFile);
            var list = JsonSerializer.Deserialize<List<InspectionSessionRecord>>(json, IndexJsonOptions);
            if (list != null)
            {
                foreach (var s in list)
                {
                    _sessions[s.Id] = s;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Load index error: {ex.Message}");
        }
    }

    private void SaveSessionsIndex()
    {
        try
        {
            var list = _sessions.Values.OrderByDescending(s => s.StartTime).ToList();
            string json = JsonSerializer.Serialize(list, IndexJsonOptions);
            WriteTextAtomic(_sessionsIndexFile, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Save index error: {ex.Message}");
        }
    }

    private void SaveSessionPartsToDisk(string sessionId)
    {
        if (!_partsCache.TryGetValue(sessionId, out var parts) || parts == null) return;
        try
        {
            List<InspectionPartRecord> snapshot;
            lock (_lock)
            {
                snapshot = parts.ToList();
            }

            string sessionFile = Path.Combine(_historyDir, $"parts_{sessionId}.json");
            WriteJsonAtomic(sessionFile, snapshot, PartsJsonOptions);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Save parts error ({sessionId}): {ex.Message}");
        }
    }

    private void WriteJsonAtomic<T>(string targetPath, T value, JsonSerializerOptions options)
    {
        lock (_ioLock)
        {
            if (!Directory.Exists(_historyDir))
            {
                Directory.CreateDirectory(_historyDir);
            }

            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    JsonSerializer.Serialize(fs, value, options);
                }
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch { }
            }
        }
    }

    private List<InspectionPartRecord> LoadSessionPartsFromDisk(string sessionId)
    {
        string sessionFile = Path.Combine(_historyDir, $"parts_{sessionId}.json");
        if (!File.Exists(sessionFile)) return new List<InspectionPartRecord>();
        try
        {
            string json = File.ReadAllText(sessionFile);
            return JsonSerializer.Deserialize<List<InspectionPartRecord>>(json, PartsJsonOptions) ?? new List<InspectionPartRecord>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Load parts error ({sessionId}): {ex.Message}");
            return new List<InspectionPartRecord>();
        }
    }

    private void WriteTextAtomic(string targetPath, string content)
    {
        lock (_ioLock)
        {
            if (!Directory.Exists(_historyDir))
            {
                Directory.CreateDirectory(_historyDir);
            }

            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, content);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch { }
            }
        }
    }

    public void Dispose()
    {
        // ✅ FIX: Trước khi dừng worker phải FLUSH nốt các part còn trong hàng đợi và chốt phiên,
        // nếu không các kết quả cuối cùng sẽ mất khi tắt ứng dụng.
        try
        {
            FlushPendingPartsSync(1500);
            EndCurrentSessionSync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InspectionLogService] Dispose flush error: {ex.Message}");
        }

        try
        {
            _workerCts?.Cancel();
            _workerCts?.Dispose();
        }
        catch { }
    }

    /// <summary>Bản đồng bộ của DrainPendingPartsAsync — dùng trong Dispose (không thể await).</summary>
    private void FlushPendingPartsSync(int timeoutMs)
    {
        var target = Interlocked.Read(ref _enqueuedSequence);
        if (target <= 0) return;

        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(50, timeoutMs));
        while (Interlocked.Read(ref _processedSequence) < target)
        {
            if (DateTime.UtcNow >= deadline) break;
            Thread.Sleep(5);
        }
    }

    /// <summary>Chốt phiên hiện tại một cách đồng bộ (lưu parts + index).</summary>
    private void EndCurrentSessionSync()
    {
        var session = _currentSession;
        if (session == null) return;

        session.EndTime = DateTime.Now;
        session.IsRunning = false;

        if (ReferenceEquals(_currentSession, session))
        {
            _currentSession = null;
        }

        _dirtySessions.TryRemove(session.Id, out _);
        SaveSessionPartsToDisk(session.Id);
        _partsCache.TryRemove(session.Id, out _);
        SaveSessionsIndex();
        SessionUpdated?.Invoke(this, session);
    }

    private sealed class InspectionPartEnvelope
    {
        public long Sequence { get; init; }
        public string SessionId { get; init; } = "";
        public InspectionPartRecord Part { get; init; } = null!;
    }
}
