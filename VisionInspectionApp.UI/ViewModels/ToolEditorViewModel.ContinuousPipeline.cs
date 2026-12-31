using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel
    {
        private sealed class CompletedContinuousFrameItem : IDisposable
        {
            public required ContinuousFrameEnvelope Envelope { get; init; }
            public InspectionResult? Result { get; init; }
            public required string SourceNodeName { get; init; }
            public int ImageSourceMs { get; init; }
            public VisionConfig? ConfigSnapshot { get; init; }
            public string? ErrorMessage { get; init; }
            public bool IsCancelled { get; init; }

            public void Dispose()
            {
                Envelope?.Dispose();
            }
        }

        private readonly object _continuousCommitResetLock = new();
        private OrderedFrameReassembler<CompletedContinuousFrameItem>? _orderedContinuousReassembler;
        private int _activeContinuousWorkers;
        private int _activeContinuousWorkerPoolSize = 1;
        private bool _hasOverriddenOpenCvThreads;
        private bool _lastContinuousUiWasNg;

        private PerformanceSettings GetEffectivePerformanceSettings()
        {
            var settingsService = _serviceProvider?.GetService(typeof(GlobalAppSettingsService)) as GlobalAppSettingsService;
            var perf = settingsService?.Settings?.Performance;
            if (perf is null)
            {
                return new PerformanceSettings();
            }

            perf.Sanitize();
            return perf;
        }

        private ImageOutputSessionContext? GetCurrentImageOutputSessionContext()
        {
            var s = _inspectionLogService?.CurrentSession;
            if (s is null) return null;
            return new ImageOutputSessionContext(s.SessionCode, s.StartTime, s.ProductName);
        }

        private InspectionExecutionOptions BuildContinuousInspectionOptions(PerformanceSettings perf, int workerCount)
        {
            int heavyLimit = perf.ResolveEffectiveMaxConcurrentHeavyTools(
                Environment.ProcessorCount,
                workerCount,
                _config?.MaxConcurrentHeavyTools ?? 2);

            return new InspectionExecutionOptions
            {
                CaptureDebugImages = !perf.SkipSurfaceCompareDebugImagesInContinuous,
                MaxConcurrentHeavyToolsOverride = heavyLimit,
                EnableStaticTemplateCache = perf.EnableStaticTemplateCache,
                EnableTracking = workerCount <= 1,
                DeferPostFlowSideEffects = workerCount > 1,
                SessionContextProvider = GetCurrentImageOutputSessionContext
            };
        }

        private void ApplyOpenCvThreadBudgetForContinuous(PerformanceSettings perf, int workerCount)
        {
            int targetThreads = perf.ResolveEffectiveOpenCvThreads(Environment.ProcessorCount, workerCount);
            if (targetThreads <= 0)
            {
                return;
            }

            try
            {
                Cv2.SetNumThreads(targetThreads);
                _hasOverriddenOpenCvThreads = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ContinuousPipeline] Cv2.SetNumThreads({targetThreads}) warning: {ex.Message}");
            }
        }

        private void RestoreOpenCvThreadBudget()
        {
            if (!_hasOverriddenOpenCvThreads)
            {
                return;
            }

            _hasOverriddenOpenCvThreads = false;
            try
            {
                var perf = GetEffectivePerformanceSettings();
                int configured = perf.OpenCvNumThreads > 0
                    ? Math.Clamp(perf.OpenCvNumThreads, 1, Math.Max(1, Environment.ProcessorCount))
                    : Math.Max(1, Environment.ProcessorCount);
                Cv2.SetNumThreads(configured);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ContinuousPipeline] Restore Cv2.SetNumThreads warning: {ex.Message}");
            }
        }

        private CompletedContinuousFrameItem InspectContinuousFrameOnWorker(
            ContinuousFrameEnvelope envelope,
            string sourceNodeName,
            VisionConfig? configSnapshot,
            InspectionExecutionOptions options,
            int workerCount,
            CancellationToken token)
        {
            var frameMat = envelope.Frame;
            if (frameMat == null || frameMat.IsDisposed || frameMat.Empty() || configSnapshot == null || !IsRunningFolderFlow || token.IsCancellationRequested)
            {
                return new CompletedContinuousFrameItem
                {
                    Envelope = envelope,
                    SourceNodeName = sourceNodeName,
                    ConfigSnapshot = configSnapshot,
                    IsCancelled = true
                };
            }

            if (workerCount <= 1)
            {
                _inspectionService.ResetTracking();
            }

            var swImg = Stopwatch.StartNew();
            swImg.Stop();
            int imageSourceMs = (int)swImg.ElapsedMilliseconds;

            bool workerCounted = false;
            try
            {
                if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                {
                    workerCounted = true;
                    if (Interlocked.Increment(ref _activeContinuousWorkers) == 1)
                    {
                        _ = _handshakeStateMachine.StartInspectionAsync(token);
                    }
                }

                var inspectionResult = _inspectionService.Inspect(frameMat, configSnapshot, _dbManagerService, options);
                return new CompletedContinuousFrameItem
                {
                    Envelope = envelope,
                    Result = inspectionResult,
                    SourceNodeName = sourceNodeName,
                    ImageSourceMs = imageSourceMs,
                    ConfigSnapshot = configSnapshot,
                    IsCancelled = !IsRunningFolderFlow || token.IsCancellationRequested
                };
            }
            catch (Exception ex)
            {
                return new CompletedContinuousFrameItem
                {
                    Envelope = envelope,
                    Result = null,
                    SourceNodeName = sourceNodeName,
                    ImageSourceMs = imageSourceMs,
                    ConfigSnapshot = configSnapshot,
                    ErrorMessage = "Lỗi khi chạy Flow: " + ex.Message,
                    IsCancelled = token.IsCancellationRequested
                };
            }
            finally
            {
                if (workerCounted)
                {
                    Interlocked.Decrement(ref _activeContinuousWorkers);
                }
            }
        }

        private void CommitContinuousFrameOrdered(
            CompletedContinuousFrameItem item,
            bool runDeferredPostFlowSideEffects,
            bool disposeEnvelopeOnCommit,
            CancellationToken token)
        {
            try
            {
                var frameMat = item.Envelope.Frame;
                var frameMeta = item.Envelope.Metadata;
                var inspectionResult = item.Result;

                if (item.IsCancelled || !IsRunningFolderFlow || token.IsCancellationRequested)
                {
                    return;
                }

                if (inspectionResult != null)
                {
                    // Gán FrameMetadata đã chốt ngay tại thời điểm chụp ảnh (Timestamp & Encoder mm)
                    inspectionResult.Metadata = frameMeta;

                    if (runDeferredPostFlowSideEffects && item.ConfigSnapshot != null)
                    {
                        _inspectionService.ExecutePostInspectionSideEffects(item.ConfigSnapshot, inspectionResult, _dbManagerService);
                    }

                    // ImageSource runtime chỉ đo thời gian chuẩn bị ảnh (< 1ms)
                    ApplySourceAndPreprocessTimings(inspectionResult, item.SourceNodeName, item.ImageSourceMs, item.ConfigSnapshot);

                    lock (_continuousCommitResetLock)
                    {
                        if (!IsRunningFolderFlow || token.IsCancellationRequested ||
                            (item.Envelope.SequenceId > 0 && _orderedContinuousReassembler != null &&
                             item.Envelope.Epoch != _orderedContinuousReassembler.CurrentEpoch))
                        {
                            return;
                        }

                        // Đẩy kết quả vào RollDefectManager (theo STT con hàng) + Background Logging Worker + thanh 20 con hàng gần nhất (gọi 1 lần)
                        PublishInspectionResult(inspectionResult, frameMat, item.Envelope.SourceFilePath);
                        _shiftRegisterTracker.ProcessMotionUpdate(_motionSyncService.CurrentWebPositionMm);

                        // Gửi tín hiệu bắt tay PLC (PASS/NG/D240/DONE + per-camera khi đa camera) vào hàng đợi tuần tự Single-Reader FIFO
                        if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                        {
                            if (inspectionResult.BranchResults.Count > 0)
                            {
                                _ = _handshakeStateMachine.CompleteHandshakeAsync(BuildPlcHandshakeOutcome(inspectionResult), token);
                            }
                            else
                            {
                                _ = _handshakeStateMachine.CompleteHandshakeAsync(inspectionResult.Pass, token);
                            }
                        }
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(item.ErrorMessage))
                    {
                        _lastRunError = item.ErrorMessage;
                    }

                    lock (_continuousCommitResetLock)
                    {
                        if (!IsRunningFolderFlow || token.IsCancellationRequested ||
                            (item.Envelope.SequenceId > 0 && _orderedContinuousReassembler != null &&
                             item.Envelope.Epoch != _orderedContinuousReassembler.CurrentEpoch))
                        {
                            return;
                        }

                        string errMsg = item.ErrorMessage ?? "Lỗi khi chạy Flow";
                        _rollDefectManager.EnsureJobName(GetEffectiveProductName());
                        _rollDefectManager.RecordErrorPart(errMsg);
                        PushRecentPartInspectionResult(
                            isOk: false,
                            savedImagePath: null,
                            currentFrame: frameMat,
                            result: null,
                            ngReason: errMsg);

                        if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                        {
                            _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
                        }
                    }
                }

                if (!IsRunningFolderFlow || token.IsCancellationRequested)
                {
                    return;
                }

                _lastRun = inspectionResult;
                RecordContinuousPartCompleted(inspectionResult, updateStatsNow: false);

                long nowTick = Environment.TickCount64;
                bool isCurrentNg = inspectionResult != null && !inspectionResult.Pass;
                bool isNewNgTransition = isCurrentNg && !_lastContinuousUiWasNg && (nowTick - _lastContinuousUiRenderTick >= 40);
                bool intervalElapsed = nowTick - _lastContinuousUiRenderTick >= ContinuousUiThrottleIntervalMs;
                bool shouldRenderUi = (isNewNgTransition || intervalElapsed) &&
                                      (Interlocked.CompareExchange(ref _isUiRenderingContinuous, 1, 0) == 0);

                if (shouldRenderUi)
                {
                    _lastContinuousUiRenderTick = nowTick;
                    _lastContinuousUiWasNg = isCurrentNg;
                    var currentRun = _lastRun;
                    if (EnableCanvasRendering || (IsPlcStopActive && IsPlcErrorActive))
                    {
                        var displayMat = PrepareDisplayImageForSharedContext(frameMat);
                        _sharedImage.SetImage(displayMat, transferOwnership: true);
                    }

                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher != null)
                    {
                        dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() =>
                            {
                                try
                                {
                                    if (!IsRunningFolderFlow) return;
                                    var alreadySameResult = ReferenceEquals(LastResult, currentRun);
                                    LastResult = currentRun;
                                    if (alreadySameResult)
                                    {
                                        RefreshInspectionDashboard(currentRun);
                                    }
                                    UpdateContinuousStats();
                                    UpdateNodeExecutionTimes();
                                    RefreshPreviews();
                                    RaiseToolPropertyPanelsChanged();
                                    OnPropertyChanged(nameof(Blob_LastRunCount));
                                    OnPropertyChanged(nameof(PixelsPerMm));
                                }
                                finally
                                {
                                    Interlocked.Exchange(ref _isUiRenderingContinuous, 0);
                                }
                            }));
                    }
                    else
                    {
                        LastResult = currentRun;
                        Interlocked.Exchange(ref _isUiRenderingContinuous, 0);
                    }
                }
            }
            finally
            {
                if (disposeEnvelopeOnCommit)
                {
                    item.Dispose();
                }
            }
        }

        private (Channel<ContinuousFrameEnvelope> Channel, OrderedFrameReassembler<CompletedContinuousFrameItem> Reassembler, int WorkerCount)
            InitializeMultiWorkerContinuousPipeline(
                string sourceNodeName,
                int imageWidth,
                int imageHeight,
                CancellationToken token,
                Action? onPipelineCompleted = null)
        {
            var perfSettings = GetEffectivePerformanceSettings();
            int workerCount = perfSettings.ResolveEffectiveWorkerCountForImage(Environment.ProcessorCount, imageWidth, imageHeight);
            _activeContinuousWorkerPoolSize = workerCount;
            _lastContinuousUiWasNg = false;
            Interlocked.Exchange(ref _activeContinuousWorkers, 0);
            ApplyOpenCvThreadBudgetForContinuous(perfSettings, workerCount);
            var continuousInspectOptions = BuildContinuousInspectionOptions(perfSettings, workerCount);
            var frozenConfigSnapshot = _config;

            var reassembler = new OrderedFrameReassembler<CompletedContinuousFrameItem>(
                item => CommitContinuousFrameOrdered(
                    item,
                    runDeferredPostFlowSideEffects: continuousInspectOptions.DeferPostFlowSideEffects,
                    disposeEnvelopeOnCommit: true,
                    token),
                item => item.Dispose());
            _orderedContinuousReassembler = reassembler;

            var channelOptions = new BoundedChannelOptions(QueueCapacity)
            {
                // Dùng Wait + Dispose tường minh để kiểm soát bộ nhớ và tránh rò rỉ native Mat
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = workerCount <= 1,
                SingleWriter = false
            };
            _industrialCameraFrameChannel = Channel.CreateBounded<ContinuousFrameEnvelope>(channelOptions);
            var channel = _industrialCameraFrameChannel;

            var workerTasks = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workerTasks[w] = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested && IsRunningFolderFlow)
                        {
                            while (channel.Reader.TryRead(out var envelope))
                            {
                                if (token.IsCancellationRequested || !IsRunningFolderFlow)
                                {
                                    reassembler.Skip(envelope.SequenceId, envelope.Epoch);
                                    envelope.Dispose();
                                    return;
                                }

                                UpdateQueueCountFromWorker(channel.Reader.Count);

                                try
                                {
                                    var completed = InspectContinuousFrameOnWorker(
                                        envelope,
                                        sourceNodeName,
                                        frozenConfigSnapshot ?? _config,
                                        continuousInspectOptions,
                                        workerCount,
                                        token);
                                    reassembler.Complete(envelope.SequenceId, envelope.Epoch, completed);
                                }
                                catch (OperationCanceledException)
                                {
                                    reassembler.Skip(envelope.SequenceId, envelope.Epoch);
                                    envelope.Dispose();
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"[Continuous Inspection Worker] Error processing frame: {ex.Message}");
                                    reassembler.Skip(envelope.SequenceId, envelope.Epoch);
                                    envelope.Dispose();
                                }
                            }

                            var waitTask = channel.Reader.WaitToReadAsync(token);
                            bool hasMore = waitTask.IsCompletedSuccessfully
                                ? waitTask.Result
                                : waitTask.AsTask().GetAwaiter().GetResult();
                            if (!hasMore)
                            {
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Continuous Inspection Worker] Exception: {ex.Message}");
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(workerTasks).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    while (channel.Reader.TryRead(out var leftover))
                    {
                        reassembler.Skip(leftover.SequenceId, leftover.Epoch);
                        leftover.Dispose();
                    }
                    reassembler.Dispose();
                    RestoreOpenCvThreadBudget();
                    try { onPipelineCompleted?.Invoke(); } catch { }

                    if (System.Windows.Application.Current?.Dispatcher != null)
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            IsRunningFolderFlow = false;
                            UpdateContinuousStats();
                        });
                    }
                    else
                    {
                        IsRunningFolderFlow = false;
                        UpdateContinuousStats();
                    }
                }
            });

            return (channel, reassembler, workerCount);
        }

        private void StartFileContinuousPipelineCore(ImageSourceDefinition sourceDef)
        {
            StopContinuousFlow();

            string filePath = sourceDef.FilePath;
            Mat? cachedMat = null;
            try
            {
                cachedMat = Cv2.ImRead(filePath);
            }
            catch
            {
                cachedMat = null;
            }

            if (cachedMat == null || cachedMat.IsDisposed || cachedMat.Empty())
            {
                cachedMat?.Dispose();
                StatusBarText = $"Không thể nạp ảnh từ tệp: {filePath}";
                return;
            }

            long myGen = Interlocked.Increment(ref _continuousStartGeneration);
            _folderFlowCts = new CancellationTokenSource();
            var token = _folderFlowCts.Token;
            IsRunningFolderFlow = true;
            _continuousStopwatch.Restart();
            StartPlcSessionTiming();
            _continuousStatsTimer?.Start();
            ResetContinuousCounters();
            _droppedContinuousFramesCount = 0;
            UpdateContinuousStats();
            EnsureInspectionLogSession();

            SyncToolGraphToConfig();
            if (_config != null)
            {
                EnsureTemplatePathsAbsolute(_config);
            }

            _ = PrepareHandshakeForContinuousStartAsync(myGen, token);

            int interval = Math.Max(0, sourceDef.FolderIntervalMs);
            var pipeline = InitializeMultiWorkerContinuousPipeline(sourceDef.Name, cachedMat.Width, cachedMat.Height, token);
            StatusBarText = interval > 0
                ? $"Đang chạy liên tục (File • {pipeline.WorkerCount}W • Chu kỳ {interval} ms)..."
                : $"Đang chạy liên tục (File • {pipeline.WorkerCount}W • Tối đa tốc độ)...";

            var channel = pipeline.Channel;
            var reassembler = pipeline.Reassembler;

            _ = Task.Factory.StartNew(() =>
            {
                DateTime lastWriteUtc = SafeGetLastWriteTimeUtc(filePath);
                long pushedCount = 0;
                var sw = new Stopwatch();

                try
                {
                    while (!token.IsCancellationRequested && IsRunningFolderFlow)
                    {
                        sw.Restart();

                        if (pushedCount > 0 && pushedCount % 100 == 0)
                        {
                            DateTime curWrite = SafeGetLastWriteTimeUtc(filePath);
                            if (curWrite != lastWriteUtc)
                            {
                                try
                                {
                                    var reloaded = Cv2.ImRead(filePath);
                                    if (reloaded != null && !reloaded.IsDisposed && !reloaded.Empty())
                                    {
                                        cachedMat.Dispose();
                                        cachedMat = reloaded;
                                        lastWriteUtc = curWrite;
                                    }
                                    else
                                    {
                                        reloaded?.Dispose();
                                    }
                                }
                                catch { }
                            }
                        }

                        var meta = _motionSyncService.CreateFrameMetadata(Volatile.Read(ref _processedImageCount));
                        long seqId = reassembler.AllocateSequence(out long epoch);
                        var envelope = new ContinuousFrameEnvelope
                        {
                            Frame = cachedMat.Clone(),
                            Metadata = meta,
                            SequenceId = seqId,
                            Epoch = epoch,
                            SourceFilePath = filePath
                        };

                        bool queued = false;
                        try
                        {
                            while (!token.IsCancellationRequested && IsRunningFolderFlow)
                            {
                                if (channel.Writer.TryWrite(envelope))
                                {
                                    queued = true;
                                    break;
                                }

                                var waitWrite = channel.Writer.WaitToWriteAsync(token);
                                bool canWrite = waitWrite.IsCompletedSuccessfully
                                    ? waitWrite.Result
                                    : waitWrite.AsTask().GetAwaiter().GetResult();
                                if (!canWrite)
                                {
                                    break;
                                }
                            }
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"StartFileContinuousPipelineCore write exception: {ex.Message}");
                        }

                        if (!queued)
                        {
                            reassembler.Skip(seqId, epoch);
                            envelope.Dispose();
                            break;
                        }

                        pushedCount++;
                        UpdateQueueCountFromWorker(channel.Reader.Count);

                        sw.Stop();
                        if (interval > 0)
                        {
                            int delayMs = Math.Max(0, interval - (int)sw.ElapsedMilliseconds);
                            if (delayMs > 0 && token.WaitHandle.WaitOne(delayMs))
                            {
                                break;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Debug.WriteLine($"StartFileContinuousPipelineCore exception: {ex.Message}");
                }
                finally
                {
                    channel.Writer.TryComplete();
                    try { cachedMat?.Dispose(); } catch { }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void StartFolderContinuousPipelineCore(ImageSourceDefinition sourceDef, string[] imageFiles)
        {
            StopContinuousFlow();

            if (imageFiles == null || imageFiles.Length == 0)
            {
                return;
            }

            // Nạp ảnh đầu tiên để xác định kích thước cho phân bổ Worker & kiểm tra ngân sách RAM cache
            Mat? firstMat = null;
            int firstValidIndex = -1;
            int startIndex = _folderImageIndex % imageFiles.Length;
            for (int offset = 0; offset < imageFiles.Length; offset++)
            {
                int idx = (startIndex + offset) % imageFiles.Length;
                try
                {
                    var m = Cv2.ImRead(imageFiles[idx]);
                    if (m != null && !m.IsDisposed && !m.Empty())
                    {
                        firstMat = m;
                        firstValidIndex = idx;
                        break;
                    }
                    m?.Dispose();
                }
                catch { }
            }

            if (firstMat == null)
            {
                StatusBarText = "Không đọc được tệp ảnh hợp lệ nào trong thư mục.";
                return;
            }

            bool useInMemoryCache = false;
            Mat?[]? folderMatCache = null;
            try
            {
                long singleFrameBytes = (long)firstMat.Rows * firstMat.Cols * firstMat.ElemSize();
                const long maxFolderCacheBytes = 128L * 1024 * 1024;
                if (imageFiles.Length <= 32 && singleFrameBytes > 0 && singleFrameBytes * imageFiles.Length <= maxFolderCacheBytes)
                {
                    useInMemoryCache = true;
                    folderMatCache = new Mat?[imageFiles.Length];
                    folderMatCache[firstValidIndex] = firstMat;
                    firstMat = null;
                }
            }
            catch
            {
                useInMemoryCache = false;
                folderMatCache = null;
            }

            int probeW = useInMemoryCache ? folderMatCache![firstValidIndex]!.Width : firstMat!.Width;
            int probeH = useInMemoryCache ? folderMatCache![firstValidIndex]!.Height : firstMat!.Height;
            firstMat?.Dispose();
            firstMat = null;

            long myGen = Interlocked.Increment(ref _continuousStartGeneration);
            _folderFlowCts = new CancellationTokenSource();
            var token = _folderFlowCts.Token;
            IsRunningFolderFlow = true;
            _continuousStopwatch.Restart();
            StartPlcSessionTiming();
            _continuousStatsTimer?.Start();
            ResetContinuousCounters();
            _droppedContinuousFramesCount = 0;
            UpdateContinuousStats();
            EnsureInspectionLogSession();

            SyncToolGraphToConfig();
            if (_config != null)
            {
                EnsureTemplatePathsAbsolute(_config);
            }

            _ = PrepareHandshakeForContinuousStartAsync(myGen, token);

            int interval = Math.Max(0, sourceDef.FolderIntervalMs);
            bool loop = sourceDef.LoopFolder;
            int currentCursor = startIndex;

            var pipeline = InitializeMultiWorkerContinuousPipeline(
                sourceDef.Name,
                probeW,
                probeH,
                token,
                onPipelineCompleted: () => _folderImageIndex = currentCursor % Math.Max(1, imageFiles.Length));

            StatusBarText = interval > 0
                ? $"Đang chạy liên tục (Thư mục: {imageFiles.Length} ảnh • {pipeline.WorkerCount}W • Chu kỳ {interval} ms)..."
                : $"Đang chạy liên tục (Thư mục: {imageFiles.Length} ảnh • {pipeline.WorkerCount}W • Tối đa tốc độ)...";

            var channel = pipeline.Channel;
            var reassembler = pipeline.Reassembler;

            _ = Task.Factory.StartNew(() =>
            {
                int index = startIndex;
                var sw = new Stopwatch();

                try
                {
                    while (!token.IsCancellationRequested && IsRunningFolderFlow)
                    {
                        if (index >= imageFiles.Length)
                        {
                            if (loop)
                            {
                                index = 0;
                            }
                            else
                            {
                                break;
                            }
                        }

                        sw.Restart();
                        string filePath = imageFiles[index];
                        currentCursor = index + 1;
                        _folderImageIndex = index;

                        Mat? frameClone = null;
                        if (useInMemoryCache && folderMatCache != null)
                        {
                            var cached = folderMatCache[index];
                            if (cached == null || cached.IsDisposed || cached.Empty())
                            {
                                try
                                {
                                    cached = Cv2.ImRead(filePath);
                                    if (cached != null && !cached.IsDisposed && !cached.Empty())
                                    {
                                        folderMatCache[index] = cached;
                                    }
                                    else
                                    {
                                        cached?.Dispose();
                                        cached = null;
                                    }
                                }
                                catch { cached = null; }
                            }
                            if (cached != null && !cached.IsDisposed && !cached.Empty())
                            {
                                frameClone = cached.Clone();
                            }
                        }
                        else
                        {
                            try
                            {
                                var loaded = Cv2.ImRead(filePath);
                                if (loaded != null && !loaded.IsDisposed && !loaded.Empty())
                                {
                                    frameClone = loaded;
                                }
                                else
                                {
                                    loaded?.Dispose();
                                }
                            }
                            catch { }
                        }

                        if (frameClone != null)
                        {
                            var meta = _motionSyncService.CreateFrameMetadata(Volatile.Read(ref _processedImageCount));
                            long seqId = reassembler.AllocateSequence(out long epoch);
                            var envelope = new ContinuousFrameEnvelope
                            {
                                Frame = frameClone,
                                Metadata = meta,
                                SequenceId = seqId,
                                Epoch = epoch,
                                SourceFilePath = filePath
                            };

                            bool queued = false;
                            try
                            {
                                while (!token.IsCancellationRequested && IsRunningFolderFlow)
                                {
                                    if (channel.Writer.TryWrite(envelope))
                                    {
                                        queued = true;
                                        break;
                                    }

                                    var waitWrite = channel.Writer.WaitToWriteAsync(token);
                                    bool canWrite = waitWrite.IsCompletedSuccessfully
                                        ? waitWrite.Result
                                        : waitWrite.AsTask().GetAwaiter().GetResult();
                                    if (!canWrite)
                                    {
                                        break;
                                    }
                                }
                            }
                            catch (OperationCanceledException) { }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"StartFolderContinuousPipelineCore write exception: {ex.Message}");
                            }

                            if (!queued)
                            {
                                reassembler.Skip(seqId, epoch);
                                envelope.Dispose();
                                break;
                            }

                            UpdateQueueCountFromWorker(channel.Reader.Count);
                        }

                        index++;

                        sw.Stop();
                        if (interval > 0)
                        {
                            int delayMs = Math.Max(0, interval - (int)sw.ElapsedMilliseconds);
                            if (delayMs > 0 && token.WaitHandle.WaitOne(delayMs))
                            {
                                break;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Debug.WriteLine($"StartFolderContinuousPipelineCore exception: {ex.Message}");
                }
                finally
                {
                    channel.Writer.TryComplete();
                    if (folderMatCache != null)
                    {
                        for (int i = 0; i < folderMatCache.Length; i++)
                        {
                            try { folderMatCache[i]?.Dispose(); } catch { }
                            folderMatCache[i] = null;
                        }
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private static DateTime SafeGetLastWriteTimeUtc(string filePath)
        {
            try
            {
                return File.GetLastWriteTimeUtc(filePath);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }
}
