using System;
using System.Diagnostics;
using System.Threading;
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

        private OrderedFrameReassembler<CompletedContinuousFrameItem>? _orderedContinuousReassembler;
        private int _activeContinuousWorkers;
        private int _activeContinuousWorkerPoolSize = 1;
        private bool _hasOverriddenOpenCvThreads;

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
                DeferPostFlowSideEffects = workerCount > 1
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
                    if (inspectionResult != null && _handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
                    }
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

                    // Ghi nhận khuyết tật vào phiên cuộn và cập nhật cơ cấu Shift Register theo dõi vị trí Reject
                    _rollDefectManager.RecordDefectsFromInspectionResult(inspectionResult, inspectionResult.Metadata);
                    _shiftRegisterTracker.ProcessMotionUpdate(_motionSyncService.CurrentWebPositionMm);

                    // Gửi tín hiệu bắt tay PLC (PASS/NG/D240/DONE) vào hàng đợi tuần tự Single-Reader FIFO
                    if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(inspectionResult.Pass, token);
                    }

                    // ImageSource runtime chỉ đo thời gian chuẩn bị ảnh (< 1ms)
                    ApplySourceAndPreprocessTimings(inspectionResult, item.SourceNodeName, item.ImageSourceMs, item.ConfigSnapshot);

                    // Đẩy kết quả vào Background Logging Worker + thanh 20 con hàng gần nhất (gọi 1 lần)
                    PublishInspectionResult(inspectionResult, frameMat);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(item.ErrorMessage))
                    {
                        _lastRunError = item.ErrorMessage;
                    }
                    if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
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
                bool isQueueDrained = _industrialCameraFrameChannel?.Reader?.Count == 0;
                bool shouldRenderUi = (isCurrentNg || isQueueDrained || nowTick - _lastContinuousUiRenderTick >= ContinuousUiThrottleIntervalMs) &&
                                      (Interlocked.CompareExchange(ref _isUiRenderingContinuous, 1, 0) == 0);

                if (shouldRenderUi)
                {
                    _lastContinuousUiRenderTick = nowTick;
                    var currentRun = _lastRun;
                    var displayMat = PrepareDisplayImageForSharedContext(frameMat);
                    _sharedImage.SetImage(displayMat, transferOwnership: true);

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
    }
}
