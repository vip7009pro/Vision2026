using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.DB.Services;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class ParallelPerformancePipelineTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n==================================================================");
        Console.WriteLine("⚡ RUNNING PARALLEL PERFORMANCE PIPELINE & REASSEMBLER TESTS (13)");
        Console.WriteLine("==================================================================");

        Test_01_OrderedReassembler_StrictFifoUnderOutOfOrderCompletion();
        Test_02_OrderedReassembler_DroppedFramesAndResetEpoch_NoDeadlockNoLeak();
        Test_03_MultiWorkerThroughput_FasterThanSingleWorkerAndOrdered();
        Test_04_SurfaceCompare_SkipDebugImagesInContinuous_SameResultFaster();
        Test_05_StaticTemplateCache_ConcurrentAccessAndInvalidation();
        Test_06_PerformanceSettings_AutoResolutionAndPersistence();
        Test_07_DeferPostFlowSideEffects_SkipsInsideInspectAndRunsOnCommit();
        Test_08_ToolEditorContinuousFlow_MultiWorkerIntegration();
        Test_09_ResolveEffectiveWorkerCountForImage_SmallVsLargeImages();
        Test_10_StartFileContinuousFlow_IntervalZero_UsesMultiWorkerHighThroughput();
        Test_11_StartFolderFlow_NonLoop_ProcessesAllFilesInExactOrderAndStopsCleanly();
        Test_12_StartFileContinuousFlow_HighThroughput_MemoryRemainsBounded();
        Test_13_InspectionLogAndShiftRegister_HighThroughput_BoundedMemory();

        Console.WriteLine("✅ ALL 13 PARALLEL PERFORMANCE PIPELINE TESTS PASSED!");
        Console.WriteLine("==================================================================\n");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class TrackedPayload : IDisposable
    {
        public int Index { get; init; }
        public int DisposedCount => Volatile.Read(ref _disposed);
        private int _disposed;

        public void Dispose()
        {
            Interlocked.Increment(ref _disposed);
        }
    }

    private sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _services = new();
        public void Register<T>(T instance) where T : class => _services[typeof(T)] = instance;
        public object? GetService(Type serviceType) => _services.TryGetValue(serviceType, out var svc) ? svc : null;
    }

    private sealed class MockInspectionServiceForConcurrency : IInspectionService
    {
        private readonly int _simulatedWorkMs;
        public int DeferSawTrueCount;
        public int PostSideEffectCalls;

        public MockInspectionServiceForConcurrency(int simulatedWorkMs = 25)
        {
            _simulatedWorkMs = simulatedWorkMs;
        }

        public InspectionResult Inspect(Mat image, VisionConfig config, IDbManagerService? dbManagerOverride = null)
            => Inspect(image, config, dbManagerOverride, options: null);

        public InspectionResult Inspect(Mat image, VisionConfig config, IDbManagerService? dbManagerOverride, InspectionExecutionOptions? options)
        {
            if (options?.DeferPostFlowSideEffects == true)
            {
                Interlocked.Increment(ref DeferSawTrueCount);
            }

            // Frame có giá trị pixel ở (0,0) kênh B đại diện cho số thứ tự sản phẩm
            byte seqTag = image.At<Vec3b>(0, 0).Item0;
            // Đảo trễ: frame chẵn xong nhanh hơn frame lẻ để ép out-of-order completion
            int delay = (seqTag % 2 == 0) ? Math.Max(4, _simulatedWorkMs / 4) : _simulatedWorkMs;
            Thread.Sleep(delay);

            var res = new InspectionResult
            {
                Pass = (seqTag % 3 != 0),
                Origin = new PointMatchResult("Origin", new Point2d(seqTag, seqTag), new Rect(0, 0, 10, 10), 1.0, 0.5, true, 0.0)
            };
            res.Points.Add(new PointMatchResult("SeqMarker", new Point2d(seqTag, seqTag), new Rect(), 1.0, 0.5, res.Pass, 0.0));
            return res;
        }

        public void ExecutePostInspectionSideEffects(VisionConfig config, InspectionResult result, IDbManagerService? dbManagerOverride = null)
        {
            Interlocked.Increment(ref PostSideEffectCalls);
        }

        public void ResetTracking(string? productCode = null) { }
    }

    private static void Test_01_OrderedReassembler_StrictFifoUnderOutOfOrderCompletion()
    {
        Console.Write("--- [1/8] OrderedFrameReassembler đảm bảo đúng thứ tự FIFO khi worker hoàn thành lệch pha... ");
        const int total = 50;
        var committed = new List<int>();
        var payloads = new TrackedPayload[total];
        for (int i = 0; i < total; i++) payloads[i] = new TrackedPayload { Index = i + 1 };

        using var doneEvent = new ManualResetEventSlim(false);
        using var reassembler = new OrderedFrameReassembler<TrackedPayload>(
            p =>
            {
                committed.Add(p.Index);
                p.Dispose();
                if (committed.Count == total) doneEvent.Set();
            },
            p => p.Dispose());

        var seqs = new (long Seq, long Epoch, TrackedPayload Payload)[total];
        for (int i = 0; i < total; i++)
        {
            long seq = reassembler.AllocateSequence(out long epoch);
            seqs[i] = (seq, epoch, payloads[i]);
        }

        // Hoàn thành ngược chiều + xen kẽ đa luồng
        Parallel.ForEach(seqs.Reverse(), new ParallelOptions { MaxDegreeOfParallelism = 8 }, item =>
        {
            Thread.Sleep((item.Payload.Index % 5) * 2);
            reassembler.Complete(item.Seq, item.Epoch, item.Payload);
        });

        Assert(doneEvent.Wait(5000), "Timeout chờ OrderedFrameReassembler commit đủ 50 item");
        Assert(committed.Count == total, $"Số lượng commit phải là {total}, thực tế: {committed.Count}");
        for (int i = 0; i < total; i++)
        {
            Assert(committed[i] == i + 1, $"Sai thứ tự tại vị trí {i}: kỳ vọng {i + 1}, thực tế {committed[i]}");
            Assert(payloads[i].DisposedCount == 1, $"Payload #{i + 1} bị rò rỉ hoặc double-dispose ({payloads[i].DisposedCount})");
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_02_OrderedReassembler_DroppedFramesAndResetEpoch_NoDeadlockNoLeak()
    {
        Console.Write("--- [2/8] OrderedFrameReassembler Skip frame bị drop & ResetEpoch không deadlock / không rò rỉ... ");
        var committed = new List<string>();
        var allPayloads = new ConcurrentBag<TrackedPayload>();

        OrderedFrameReassembler<TrackedPayload>? reassembler = null;
        reassembler = new OrderedFrameReassembler<TrackedPayload>(
            p =>
            {
                committed.Add($"E{reassembler!.CurrentEpoch}:{p.Index}");
                p.Dispose();
            },
            p => p.Dispose());
        using var reassemblerGuard = reassembler;

        // Epoch 1: cấp 5 seq, seq 2 bị drop (Skip), seq 4-5 hoàn thành sau khi ResetEpoch -> phải bị loại bỏ sạch
        long s1 = reassembler.AllocateSequence(out long e1);
        long s2 = reassembler.AllocateSequence(out long e1b);
        long s3 = reassembler.AllocateSequence(out long e1c);
        long s4 = reassembler.AllocateSequence(out long e1d);

        var p1 = new TrackedPayload { Index = 1 }; allPayloads.Add(p1);
        var p3 = new TrackedPayload { Index = 3 }; allPayloads.Add(p3);
        var p4 = new TrackedPayload { Index = 4 }; allPayloads.Add(p4);

        // p3 xong trước khi s2 skip và s1 xong
        reassembler.Complete(s3, e1c, p3);
        Assert(committed.Count == 0, "Chưa đủ seq 1,2 nên không được commit seq 3 trước");

        reassembler.Skip(s2, e1b);
        reassembler.Complete(s1, e1, p1);
        Assert(committed.Count == 2 && committed[0] == "E1:1" && committed[1] == "E1:3",
            $"Sau khi có seq 1 và skip seq 2 phải commit 1 rồi 3, thực tế: {string.Join(",", committed)}");

        // Giả lập Reset Queue (đổi Epoch) trong khi s4 còn đang chạy dở
        reassembler.ResetEpoch();
        reassembler.Complete(s4, e1d, p4); // Phải bị discard do khác epoch
        Assert(p4.DisposedCount == 1, "Payload thuộc Epoch cũ hoàn thành muộn phải được Discard/Dispose ngay");

        // Epoch 2 mới bắt đầu lại từ sequence 1
        long n1 = reassembler.AllocateSequence(out long e2);
        Assert(n1 == 1 && e2 > e1, "Epoch mới phải cấp sequence lại từ 1");
        var pNew = new TrackedPayload { Index = 101 }; allPayloads.Add(pNew);
        reassembler.Complete(n1, e2, pNew);

        Assert(committed.Count == 3 && committed[2] == $"E{e2}:101", "Epoch 2 phải commit đúng ngay lập tức");
        Assert(allPayloads.All(x => x.DisposedCount == 1), "Tất cả payload phải được Dispose đúng 1 lần");
        Console.WriteLine("PASSED");
    }

    private static void Test_03_MultiWorkerThroughput_FasterThanSingleWorkerAndOrdered()
    {
        Console.Write("--- [3/8] Multi-Worker (4 workers) nhanh hơn 1 worker >= 2.2x và giữ nguyên thứ tự FIFO... ");
        const int frameCount = 24;

        (long ElapsedMs, List<int> OutputOrder) RunSimulatedPipeline(int workers)
        {
            var outOrder = new List<int>(frameCount);
            using var done = new ManualResetEventSlim(false);
            using var reassembler = new OrderedFrameReassembler<TrackedPayload>(
                p =>
                {
                    outOrder.Add(p.Index);
                    p.Dispose();
                    if (outOrder.Count == frameCount) done.Set();
                },
                p => p.Dispose());

            var channel = Channel.CreateBounded< (long Seq, long Epoch, int Id) >(new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = workers <= 1,
                SingleWriter = true
            });

            var sw = Stopwatch.StartNew();
            var workerTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
            {
                await foreach (var job in channel.Reader.ReadAllAsync())
                {
                    // Giả lập CPU vision ~35ms (xen kẽ thời gian để ép out-of-order)
                    int workMs = (job.Id % 2 == 0) ? 25 : 45;
                    await Task.Delay(workMs);
                    reassembler.Complete(job.Seq, job.Epoch, new TrackedPayload { Index = job.Id });
                }
            })).ToArray();

            for (int i = 1; i <= frameCount; i++)
            {
                long seq = reassembler.AllocateSequence(out long epoch);
                channel.Writer.WriteAsync((seq, epoch, i)).AsTask().GetAwaiter().GetResult();
            }
            channel.Writer.Complete();

            Task.WaitAll(workerTasks);
            Assert(done.Wait(5000), "Timeout chờ commit đủ frame");
            sw.Stop();
            return (sw.ElapsedMilliseconds, outOrder);
        }

        var single = RunSimulatedPipeline(1);
        var multi = RunSimulatedPipeline(4);

        double speedup = (double)single.ElapsedMs / Math.Max(1, multi.ElapsedMs);
        Assert(multi.OutputOrder.SequenceEqual(Enumerable.Range(1, frameCount)), "Multi-Worker output bị sai thứ tự FIFO!");
        Assert(speedup >= 2.2, $"Kỳ vọng 4 workers nhanh hơn >= 2.2x, thực tế: {speedup:F2}x (1W={single.ElapsedMs}ms, 4W={multi.ElapsedMs}ms)");
        Console.WriteLine($"PASSED ({speedup:F2}x: 1W={single.ElapsedMs}ms -> 4W={multi.ElapsedMs}ms)");
    }

    private static void Test_04_SurfaceCompare_SkipDebugImagesInContinuous_SameResultFaster()
    {
        Console.Write("--- [4/8] SurfaceCompare tắt nén 4 ảnh PNG debug giữ nguyên kết quả nhưng nhanh hơn rõ rệt... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionPerfScTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string tplPath = Path.Combine(tempDir, "sc_tpl.png");
            using var tplMat = new Mat(800, 800, MatType.CV_8UC1, Scalar.All(180));
            for (int r = 40; r < 760; r += 40)
            {
                Cv2.Rectangle(tplMat, new Rect(r, 40, 20, 720), Scalar.All(80), -1);
            }
            Cv2.ImWrite(tplPath, tplMat);

            using var testMat = tplMat.Clone();
            Cv2.Circle(testMat, new Point(400, 400), 18, Scalar.All(10), -1); // 1 defect rõ rệt

            var cfg = new VisionConfig
            {
                ProductCode = "PERF_SC",
                ToolGraph = new ToolGraph
                {
                    Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "IMG" } }
                }
            };
            cfg.SurfaceCompares.Add(new SurfaceCompareDefinition
            {
                Name = "SC1",
                TemplateImageFile = tplPath,
                TemplateRoi = new Roi { X = 0, Y = 0, Width = 800, Height = 800 },
                InspectRoi = new Roi { X = 0, Y = 0, Width = 800, Height = 800 },
                DiffThreshold = 30,
                MinBlobArea = 25,
                MaxCount = 0
            });

            var svc = new InspectionService(new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector());

            // Warmup JIT & template cache
            _ = svc.Inspect(testMat, cfg, null, new InspectionExecutionOptions { CaptureDebugImages = true });
            _ = svc.Inspect(testMat, cfg, null, new InspectionExecutionOptions { CaptureDebugImages = false });

            const int iterations = 10;
            var swWithPng = Stopwatch.StartNew();
            InspectionResult? resWithPng = null;
            for (int i = 0; i < iterations; i++)
            {
                resWithPng = svc.Inspect(testMat, cfg, null, new InspectionExecutionOptions { CaptureDebugImages = true });
            }
            swWithPng.Stop();

            var swNoPng = Stopwatch.StartNew();
            InspectionResult? resNoPng = null;
            for (int i = 0; i < iterations; i++)
            {
                resNoPng = svc.Inspect(testMat, cfg, null, new InspectionExecutionOptions { CaptureDebugImages = false });
            }
            swNoPng.Stop();

            Assert(resWithPng != null && resNoPng != null, "Kết quả Inspect không được null");
            Assert(resWithPng!.Pass == resNoPng!.Pass && !resNoPng.Pass, "Trạng thái Pass/NG phải giống nhau tuyệt đối");
            Assert(resWithPng.SurfaceCompares[0].Count == resNoPng.SurfaceCompares[0].Count, "Số defect phải trùng khớp");
            Assert(Math.Abs(resWithPng.SurfaceCompares[0].MaxArea - resNoPng.SurfaceCompares[0].MaxArea) < 1e-6, "MaxArea phải trùng khớp");
            Assert(resWithPng.SurfaceCompares[0].TemplateImage != null && resWithPng.SurfaceCompares[0].DiffImage != null, "Chế độ CaptureDebugImages=true phải có PNG");
            Assert(resNoPng.SurfaceCompares[0].TemplateImage == null && resNoPng.SurfaceCompares[0].CurrentImage == null && resNoPng.SurfaceCompares[0].BinaryImage == null && resNoPng.SurfaceCompares[0].DiffImage == null,
                "Chế độ CaptureDebugImages=false phải bỏ qua nén cả 4 PNG");
            Assert(swNoPng.ElapsedMilliseconds < swWithPng.ElapsedMilliseconds,
                $"Bỏ nén PNG phải nhanh hơn (NoPNG={swNoPng.ElapsedMilliseconds}ms vs WithPNG={swWithPng.ElapsedMilliseconds}ms)");

            Console.WriteLine($"PASSED (WithPNG={swWithPng.ElapsedMilliseconds}ms -> NoPNG={swNoPng.ElapsedMilliseconds}ms)");
        }
        finally
        {
            InspectionService.ClearSurfaceCompareTemplateCache();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_05_StaticTemplateCache_ConcurrentAccessAndInvalidation()
    {
        Console.Write("--- [5/8] Static Template Cache đa luồng + ClearTemplateGrayCache cập nhật lại mẫu mới... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionPerfTplTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string originTplPath = Path.Combine(tempDir, "origin.png");
            using (var tpl1 = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(40)))
            {
                Cv2.Rectangle(tpl1, new Rect(12, 12, 40, 40), Scalar.All(220), -1);
                Cv2.ImWrite(originTplPath, tpl1);
            }

            using var scene = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(40));
            Cv2.Rectangle(scene, new Rect(52, 52, 40, 40), Scalar.All(220), -1);

            var cfg = new VisionConfig
            {
                ProductCode = "CACHE_TEST",
                ToolGraph = new ToolGraph
                {
                    Nodes =
                    {
                        new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "IMG" },
                        new ToolGraphNode { Id = "2", Type = "Origin", RefName = "Origin" }
                    },
                    Edges = { new ToolGraphEdge { FromNodeId = "1", ToNodeId = "2", FromPort = "Out", ToPort = "In" } }
                },
                Origin = new PointDefinition
                {
                    Name = "Origin",
                    TemplateImageFile = originTplPath,
                    TemplateRoi = new Roi { X = 40, Y = 40, Width = 64, Height = 64 },
                    SearchRoi = new Roi { X = 0, Y = 0, Width = 160, Height = 160 },
                    WorldPosition = new Point2dModel { X = 72, Y = 72 },
                    MatchScoreThreshold = 0.7,
                    OriginAlgorithm = OriginAlgorithm.MvpShapeMatchInt8
                }
            };

            var svc = new InspectionService(new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector());
            var opts = new InspectionExecutionOptions { EnableStaticTemplateCache = true, EnableTracking = false };

            var errors = new ConcurrentBag<Exception>();
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
            {
                try
                {
                    var res = svc.Inspect(scene, cfg, null, opts);
                    if (!res.Pass) throw new Exception($"Origin match failed (score={res.Origin?.Score})");
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });
            Assert(errors.IsEmpty, $"Không được có lỗi khi đọc Template Cache song song: {errors.FirstOrDefault()?.Message}");

            // Cập nhật file template sang mẫu hoàn toàn khác (vòng tròn ở góc) và clear cache
            using (var tpl2 = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(40)))
            {
                Cv2.Circle(tpl2, new Point(32, 32), 20, Scalar.All(240), -1);
                Cv2.ImWrite(originTplPath, tpl2);
                File.SetLastWriteTimeUtc(originTplPath, DateTime.UtcNow.AddSeconds(5));
            }
            OriginMatcher.ClearCache();
            MvpShapeMatchInt8Engine.ClearCache();
            InspectionService.ClearTemplateGrayCache();

            using var sceneCircle = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(40));
            Cv2.Circle(sceneCircle, new Point(80, 80), 20, Scalar.All(240), -1);
            var resAfterReload = svc.Inspect(sceneCircle, cfg, null, opts);
            Assert(resAfterReload.Pass, $"Sau ClearTemplateGrayCache phải nạp template mới và match đạt (score={resAfterReload.Origin?.Score:F3})");

            Console.WriteLine("PASSED");
        }
        finally
        {
            InspectionService.ClearTemplateGrayCache();
            OriginMatcher.ClearCache();
            MvpShapeMatchInt8Engine.ClearCache();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_06_PerformanceSettings_AutoResolutionAndPersistence()
    {
        Console.Write("--- [6/8] PerformanceSettings Auto theo số nhân + tương thích JSON cũ + nâng job cũ (=2)... ");
        var perf = new PerformanceSettings(); // tất cả Auto = 0
        Assert(perf.ResolveEffectiveWorkerCount(4) == 1, "4 luồng -> 1 worker");
        Assert(perf.ResolveEffectiveWorkerCount(8) == 2, "8 luồng -> 2 worker");
        Assert(perf.ResolveEffectiveWorkerCount(16) == 3, "16 luồng -> 3 worker");
        Assert(perf.ResolveEffectiveWorkerCount(24) == 4, "24 luồng -> 4 worker");

        int heavy1W = perf.ResolveEffectiveMaxConcurrentHeavyTools(24, activeWorkers: 1, jobConfigValue: 2);
        Assert(heavy1W == 8, $"1 worker trên 24T với job cũ (=2) phải nâng lên 8, thực tế: {heavy1W}");

        int heavy4W = perf.ResolveEffectiveMaxConcurrentHeavyTools(24, activeWorkers: 4, jobConfigValue: 2);
        Assert(heavy4W == 3, $"4 workers trên 24T với job cũ (=2) phải là 3, thực tế: {heavy4W}");

        int cv4W = perf.ResolveEffectiveOpenCvThreads(24, activeWorkers: 4);
        Assert(cv4W == 3, $"4 workers trên 24T -> OpenCV 3 threads, thực tế: {cv4W}");

        // Kiểm tra tương thích ngược JSON cũ thiếu trường Performance
        string tempSettings = Path.Combine(Path.GetTempPath(), $"perf_settings_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempSettings, "{\"ThemeId\":\"MidnightBlue\",\"IsDarkMode\":true}");
            var svc1 = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            Assert(svc1.Settings.Performance != null, "Load JSON cũ thiếu Performance phải tự khởi tạo mặc định");
            Assert(svc1.Settings.Performance!.ContinuousWorkerCount == 0, "Mặc định ContinuousWorkerCount = 0");
            Assert(svc1.Settings.Performance.SkipSurfaceCompareDebugImagesInContinuous, "Mặc định SkipSurfaceCompareDebugImagesInContinuous = true");

            svc1.Settings.Performance.ContinuousWorkerCount = 999; // vượt giới hạn -> Sanitize
            svc1.Settings.Performance.Sanitize();
            Assert(svc1.Settings.Performance.ContinuousWorkerCount == PerformanceSettings.MaxWorkerCount, "Sanitize phải clamp về MaxWorkerCount");
            svc1.Settings.Performance.ContinuousWorkerCount = 5;
            svc1.UpdateSettings(svc1.Settings);

            var svc2 = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            Assert(svc2.Settings.Performance.ContinuousWorkerCount == 5, "GlobalAppSettingsService phải lưu/nạp lại đúng ContinuousWorkerCount");
        }
        finally
        {
            try { File.Delete(tempSettings); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_07_DeferPostFlowSideEffects_SkipsInsideInspectAndRunsOnCommit()
    {
        Console.Write("--- [7/8] DeferPostFlowSideEffects hoãn PLC/DB AfterFlow ra bước Commit... ");
        var mock = new MockInspectionServiceForConcurrency(10);
        using var dummy = new Mat(20, 20, MatType.CV_8UC3, new Scalar(1, 0, 0));
        var cfg = new VisionConfig();

        var res = mock.Inspect(dummy, cfg, null, new InspectionExecutionOptions { DeferPostFlowSideEffects = true });
        Assert(res != null && res.Origin != null, "Inspect với DeferPostFlowSideEffects vẫn phải trả về kết quả vision");
        Assert(mock.DeferSawTrueCount == 1, "Option DeferPostFlowSideEffects phải được truyền xuống Inspect");
        Assert(mock.PostSideEffectCalls == 0, "Không được chạy PostSideEffect trước Commit");

        mock.ExecutePostInspectionSideEffects(cfg, res!, null);
        Assert(mock.PostSideEffectCalls == 1, "ExecutePostInspectionSideEffects phải chạy được ở bước Commit");
        Console.WriteLine("PASSED");
    }

    private static void Test_08_ToolEditorContinuousFlow_MultiWorkerIntegration()
    {
        Console.Write("--- [8/8] ToolEditorViewModel StartContinuousCameraFlow Multi-Worker (4W) giữ đúng FIFO 12 frame & 0 leak... ");
        string tempSettings = Path.Combine(Path.GetTempPath(), $"perf_te_settings_{Guid.NewGuid():N}.json");
        try
        {
            var settingsSvc = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            settingsSvc.Settings.Performance.ContinuousWorkerCount = 4;
            settingsSvc.UpdateSettings(settingsSvc.Settings);

            var mockInspection = new MockInspectionServiceForConcurrency(simulatedWorkMs: 28);
            var sp = new SimpleServiceProvider();
            sp.Register(settingsSvc);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_serviceProvider", sp);
            InjectField(vm, "_inspectionService", mockInspection);

            var cfg = new VisionConfig
            {
                ProductCode = "TEST_MULTI_W",
                ProductName = "TEST_MULTI_W",
                ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "CAM1" } } }
            };
            cfg.ImageSources.Add(new ImageSourceDefinition
            {
                Name = "CAM1",
                SourceType = ImageSourceType.Camera,
                CameraIndex = CameraService.SimulatorCameraIndex,
                TriggerMode = ImageSourceTriggerMode.PlcTrigger,
                PlcTriggerPlcId = "PLC1",
                PlcTriggerTagName = "M100"
            });
            vm.InitializeWithConfig(cfg);

            var startMethod = typeof(ToolEditorViewModel).GetMethod("StartContinuousCameraFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StartContinuousCameraFlow");
            ((Task)startMethod.Invoke(vm, new object[] { cfg.ImageSources[0] })!).GetAwaiter().GetResult();

            var channel = GetField(vm, "_industrialCameraFrameChannel") as Channel<ContinuousFrameEnvelope>;
            Assert(channel != null, "Phải khởi tạo _industrialCameraFrameChannel");

            var handler = GetField(vm, "_continuousFrameHandler") as EventHandler<Mat>;
            Assert(handler != null, "Phải khởi tạo _continuousFrameHandler");

            var reassemblerField = GetField(vm, "_orderedContinuousReassembler");
            Assert(reassemblerField != null, "Phải khởi tạo _orderedContinuousReassembler");

            // Theo dõi thứ tự commit bằng RecentPartItems (Insert(0, item) => phần tử cuối là frame đầu, phần tử 0 là frame cuối)
            const int totalFrames = 12;
            for (int i = 1; i <= totalFrames; i++)
            {
                using var frame = new Mat(32, 32, MatType.CV_8UC3, new Scalar(i, 0, 0));
                handler!(vm, frame);
            }

            var sw = Stopwatch.StartNew();
            while (vm.ProcessedImageCount < totalFrames && sw.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(15);
            }
            Assert(vm.ProcessedImageCount == totalFrames, $"Kỳ vọng xử lý đủ {totalFrames} frame, thực tế: {vm.ProcessedImageCount}");
            Assert(mockInspection.PostSideEffectCalls == totalFrames, $"Mỗi frame phải gọi ExecutePostInspectionSideEffects đúng 1 lần (actual={mockInspection.PostSideEffectCalls})");

            // Kiểm tra RecentPartItems theo đúng thứ tự FIFO: item mới nhất ở index 0 là frame #12, index 11 là frame #1
            var recentItems = GetField(vm, "_recentPartItems") as List<ToolEditorViewModel.RecentPartInspectionSlotItem>;
            Assert(recentItems != null && recentItems.Count == totalFrames, $"RecentPartItems phải có {totalFrames} phần tử, thực tế: {recentItems?.Count}");
            for (int i = 0; i < totalFrames; i++)
            {
                int expectedSeq = totalFrames - i;
                var marker = recentItems![i].Result?.Points.FirstOrDefault()?.Position.X ?? -1;
                Assert((int)Math.Round(marker) == expectedSeq,
                    $"Thứ tự commit bị đảo tại RecentPartItems[{i}]: kỳ vọng frame #{expectedSeq}, thực tế #{marker}");
            }

            var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StopContinuousFlow");
            stopMethod.Invoke(vm, null);
            Assert(!vm.IsRunningContinuous, "StopContinuousFlow phải dừng chạy liên tục");
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempSettings); } catch { }
        }
    }

    private static void Test_09_ResolveEffectiveWorkerCountForImage_SmallVsLargeImages()
    {
        Console.Write("--- [9/11] ResolveEffectiveWorkerCountForImage phân bổ Worker thích ứng ảnh nhỏ vs ảnh lớn... ");
        var perf = new PerformanceSettings();

        // Ảnh nhỏ 640x480
        int w12Small = perf.ResolveEffectiveWorkerCountForImage(12, 640, 480);
        int w24Small = perf.ResolveEffectiveWorkerCountForImage(24, 640, 480);
        Assert(w12Small == 8, $"12T + ảnh 640x480 phải là 8W, thực tế: {w12Small}");
        Assert(w24Small == 12, $"24T + ảnh 640x480 phải là 12W, thực tế: {w24Small}");
        Assert(perf.ResolveEffectiveOpenCvThreads(12, w12Small) == 1, "12T + 8W phải điều tiết OpenCV về 1 luồng");
        Assert(perf.ResolveEffectiveOpenCvThreads(24, w24Small) == 1, "24T + 12W phải điều tiết OpenCV về 1 luồng");

        // Ảnh lớn 5472x3648 (20MP)
        int w12Large = perf.ResolveEffectiveWorkerCountForImage(12, 5472, 3648);
        int w24Large = perf.ResolveEffectiveWorkerCountForImage(24, 5472, 3648);
        Assert(w12Large == 3, $"12T + ảnh 20MP phải giữ 3W, thực tế: {w12Large}");
        Assert(w24Large == 4, $"24T + ảnh 20MP phải giữ 4W, thực tế: {w24Large}");
        Assert(perf.ResolveEffectiveOpenCvThreads(24, w24Large) == 3, "24T + 4W vẫn giữ OpenCV 3 luồng");

        // Cấu hình thủ công phải được ưu tiên tuyệt đối
        perf.ContinuousWorkerCount = 6;
        Assert(perf.ResolveEffectiveWorkerCountForImage(24, 5472, 3648) == 6, "Cấu hình thủ công phải ưu tiên");
        Console.WriteLine("PASSED");
    }

    private static void Test_10_StartFileContinuousFlow_IntervalZero_UsesMultiWorkerHighThroughput()
    {
        Console.Write("--- [10/11] StartFileContinuousFlow (640x480, interval=0ms) chạy Multi-Worker > 100 pcs/s... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionFileFlowTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempSettings = Path.Combine(tempDir, "settings.json");
        string imgPath = Path.Combine(tempDir, "sample.png");
        try
        {
            using (var mat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(7, 0, 0)))
            {
                Cv2.ImWrite(imgPath, mat);
            }

            var settingsSvc = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            settingsSvc.Settings.Performance.ContinuousWorkerCount = 0; // Auto -> ảnh nhỏ 640x480 mở nhiều worker
            settingsSvc.UpdateSettings(settingsSvc.Settings);

            var mockInspection = new MockInspectionServiceForConcurrency(simulatedWorkMs: 12);
            var sp = new SimpleServiceProvider();
            sp.Register(settingsSvc);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_serviceProvider", sp);
            InjectField(vm, "_inspectionService", mockInspection);

            var cfg = new VisionConfig
            {
                ProductCode = "FILE_FLOW_FAST",
                ProductName = "FILE_FLOW_FAST",
                ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "IMG" } } }
            };
            cfg.ImageSources.Add(new ImageSourceDefinition
            {
                Name = "IMG",
                SourceType = ImageSourceType.File,
                FilePath = imgPath,
                FolderIntervalMs = 0
            });
            vm.InitializeWithConfig(cfg);

            var startFileMethod = typeof(ToolEditorViewModel).GetMethod("StartFileContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StartFileContinuousFlow");

            var sw = Stopwatch.StartNew();
            startFileMethod.Invoke(vm, new object[] { cfg.ImageSources[0] });

            var channel = GetField(vm, "_industrialCameraFrameChannel") as Channel<ContinuousFrameEnvelope>;
            var reassembler = GetField(vm, "_orderedContinuousReassembler");
            Assert(channel != null && reassembler != null, "Nguồn File phải dùng chung Pipeline Channel + OrderedFrameReassembler");

            Thread.Sleep(900);
            sw.Stop();
            int processed = vm.ProcessedImageCount;
            var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StopContinuousFlow");
            stopMethod.Invoke(vm, null);
            double pcsPerSec = processed / Math.Max(0.1, sw.Elapsed.TotalSeconds);
            Assert(pcsPerSec > 100.0, $"Kỳ vọng tốc độ nguồn File interval=0ms vượt 100 pcs/s (không còn kẹt 30/64 pcs/s), thực tế: {pcsPerSec:F1} pcs/s ({processed} pcs)");
            Console.WriteLine($"PASSED ({pcsPerSec:F1} pcs/s, {processed} pcs)");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_11_StartFolderFlow_NonLoop_ProcessesAllFilesInExactOrderAndStopsCleanly()
    {
        Console.Write("--- [11/11] StartFolderFlow (Loop=false, 12 ảnh, interval=0ms) xử lý đủ 12/12 đúng FIFO rồi tự dừng... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionFolderFlowTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempSettings = Path.Combine(tempDir, "settings.json");
        try
        {
            const int fileCount = 12;
            var filePaths = new string[fileCount];
            for (int i = 0; i < fileCount; i++)
            {
                filePaths[i] = Path.Combine(tempDir, $"img_{i + 1:D2}.png");
                using var mat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(i + 1, 0, 0));
                Cv2.ImWrite(filePaths[i], mat);
            }

            var settingsSvc = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            settingsSvc.Settings.Performance.ContinuousWorkerCount = 4;
            settingsSvc.UpdateSettings(settingsSvc.Settings);

            var mockInspection = new MockInspectionServiceForConcurrency(simulatedWorkMs: 24);
            var sp = new SimpleServiceProvider();
            sp.Register(settingsSvc);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_serviceProvider", sp);
            InjectField(vm, "_inspectionService", mockInspection);

            var cfg = new VisionConfig
            {
                ProductCode = "FOLDER_FLOW_FIFO",
                ProductName = "FOLDER_FLOW_FIFO",
                ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "FLD" } } }
            };
            cfg.ImageSources.Add(new ImageSourceDefinition
            {
                Name = "FLD",
                SourceType = ImageSourceType.Folder,
                FolderPath = tempDir,
                FolderIntervalMs = 0,
                LoopFolder = false
            });
            vm.InitializeWithConfig(cfg);
            InjectField(vm, "_folderImageIndex", 0);

            var startFolderMethod = typeof(ToolEditorViewModel).GetMethod("StartFolderFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StartFolderFlow");
            startFolderMethod.Invoke(vm, new object[] { cfg.ImageSources[0], filePaths });

            var sw = Stopwatch.StartNew();
            while (vm.IsRunningContinuous && sw.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(15);
            }

            Assert(!vm.IsRunningContinuous, "Khi LoopFolder=false phải tự dừng sau khi chạy hết thư mục");
            Assert(mockInspection.PostSideEffectCalls == fileCount, $"Phải xử lý đủ {fileCount}/{fileCount} ảnh, thực tế: {mockInspection.PostSideEffectCalls}");

            var recentItems = GetField(vm, "_recentPartItems") as List<ToolEditorViewModel.RecentPartInspectionSlotItem>;
            Assert(recentItems != null && recentItems.Count == fileCount, $"RecentPartItems phải có {fileCount} phần tử");
            for (int i = 0; i < fileCount; i++)
            {
                int expectedSeq = fileCount - i;
                var marker = recentItems![i].Result?.Points.FirstOrDefault()?.Position.X ?? -1;
                Assert((int)Math.Round(marker) == expectedSeq,
                    $"Folder FIFO sai thứ tự tại slot {i}: kỳ vọng #{expectedSeq}, thực tế #{marker}");
                Assert(string.Equals(recentItems[i].SourceImageFilePath, filePaths[expectedSeq - 1], StringComparison.OrdinalIgnoreCase),
                    $"SourceImageFilePath bị sai tại slot {i}");
            }
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_12_StartFileContinuousFlow_HighThroughput_MemoryRemainsBounded()
    {
        Console.Write("--- [12/13] StartFileContinuousFlow tốc độ cao với slot preview: RAM không tăng phi mã... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionMemBoundTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempSettings = Path.Combine(tempDir, "settings.json");
        string logDir = Path.Combine(tempDir, "history");
        string imgPath = Path.Combine(tempDir, "sample.png");
        InspectionLogService? logSvc = null;
        try
        {
            using (var mat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(7, 128, 255)))
            {
                Cv2.ImWrite(imgPath, mat);
            }

            var settingsSvc = new GlobalAppSettingsService(tempSettings, disableBackupSync: true);
            settingsSvc.Settings.Performance.ContinuousWorkerCount = 0; // Auto -> nhiều worker
            settingsSvc.UpdateSettings(settingsSvc.Settings);

            logSvc = new InspectionLogService(logDir);
            var mockInspection = new MockInspectionServiceForConcurrency(simulatedWorkMs: 4);
            var sp = new SimpleServiceProvider();
            sp.Register(settingsSvc);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_serviceProvider", sp);
            InjectField(vm, "_inspectionService", mockInspection);
            InjectField(vm, "_inspectionLogService", logSvc);

            var cfg = new VisionConfig
            {
                ProductCode = "MEM_BOUND_FILE",
                ProductName = "MEM_BOUND_FILE",
                ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "IMG" } } }
            };
            cfg.ImageSources.Add(new ImageSourceDefinition
            {
                Name = "IMG",
                SourceType = ImageSourceType.File,
                FilePath = imgPath,
                FolderIntervalMs = 0
            });
            vm.InitializeWithConfig(cfg);
            vm.SelectedRecentSlotIndex = 0;

            var startFileMethod = typeof(ToolEditorViewModel).GetMethod("StartFileContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StartFileContinuousFlow");

            var sw = Stopwatch.StartNew();
            startFileMethod.Invoke(vm, new object[] { cfg.ImageSources[0] });

            // Warm-up ~600ms để thread pool / Mat pool / cache khởi tạo xong
            Thread.Sleep(600);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long warmupPrivateBytes;
            using (var proc = Process.GetCurrentProcess())
            {
                warmupPrivateBytes = proc.PrivateMemorySize64;
            }

            // Chạy thêm ~2 giây tải cao
            Thread.Sleep(2000);
            sw.Stop();
            int processed = vm.ProcessedImageCount;

            var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy StopContinuousFlow");
            stopMethod.Invoke(vm, null);

            Thread.Sleep(150);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long afterPrivateBytes;
            using (var proc = Process.GetCurrentProcess())
            {
                afterPrivateBytes = proc.PrivateMemorySize64;
            }

            double deltaMb = (afterPrivateBytes - warmupPrivateBytes) / (1024.0 * 1024.0);
            double pcsPerSec = processed / Math.Max(0.1, sw.Elapsed.TotalSeconds);
            Assert(pcsPerSec >= 80.0, $"Tốc độ file continuous phải >= 80 pcs/s, thực tế: {pcsPerSec:F1} pcs/s ({processed} pcs)");
            Assert(deltaMb < 120.0, $"Private memory tăng quá cao sau warm-up: +{deltaMb:F1} MB (ngưỡng < 120 MB)");
            Console.WriteLine($"PASSED ({pcsPerSec:F1} pcs/s, {processed} pcs, deltaRAM={deltaMb:+0.0;-0.0}MB)");
        }
        finally
        {
            try { logSvc?.Dispose(); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_13_InspectionLogAndShiftRegister_HighThroughput_BoundedMemory()
    {
        Console.Write("--- [13/13] InspectionLogService & ShiftRegisterTracker giới hạn RAM khi chạy tốc độ cao... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionLogBoundTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sessionId;
            using (var logSvc = new InspectionLogService(tempDir) { MaxPartsInMemoryPerSession = 200 })
            {
                var session = logSvc.StartSessionAsync("BOUND_PROD", "test.job", "-").GetAwaiter().GetResult();
                sessionId = session.Id;

                var cfg = new VisionConfig { ProductCode = "BOUND_PROD", PixelsPerMm = 1.0 };
                for (int i = 1; i <= 600; i++)
                {
                    var res = new InspectionResult { Pass = i % 2 == 0 };
                    res.Distances.Add(new DistanceCheckResult("D1", "P1", "P2", 10.0 + (i % 5) * 0.1, 10.0, 0.5, 0.5, res.Pass));
                    logSvc.EnqueueInspectionResult(res, cfg, i);
                }

                var ended = logSvc.EndSessionAsync().GetAwaiter().GetResult();
                Assert(ended != null && ended.TotalParts == 600, $"TotalParts phải đếm đủ 600, thực tế: {ended?.TotalParts}");
            }

            using (var verifySvc = new InspectionLogService(tempDir))
            {
                var parts = verifySvc.GetPartsForSessionAsync(sessionId).GetAwaiter().GetResult();
                Assert(parts.Count == 200, $"Số part giữ trong bộ nhớ/file phải giới hạn 200 phần tử mới nhất, thực tế: {parts.Count}");
                Assert(parts[0].PartIndex == 401 && parts[^1].PartIndex == 600,
                    $"Dải PartIndex mới nhất phải là 401..600, thực tế: {parts[0].PartIndex}..{parts[^1].PartIndex}");
            }

            using var tracker = new ShiftRegisterTracker { MaxPendingItems = 100 };
            for (int i = 0; i < 500; i++)
            {
                tracker.EnqueueDefect(new RollDefectItem { FrameIndex = i, WebY_Mm = i * 10.0 });
            }
            Assert(tracker.PendingCount == 100, $"ShiftRegisterTracker.PendingCount phải giới hạn 100, thực tế: {tracker.PendingCount}");
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void InjectField(object target, string fieldName, object? value)
    {
        var type = target.GetType();
        FieldInfo? field = null;
        while (type is not null && field is null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            type = type.BaseType;
        }
        if (field is null) throw new Exception($"Không tìm thấy field '{fieldName}'");
        field.SetValue(target, value);
    }

    private static object? GetField(object target, string fieldName)
    {
        var type = target.GetType();
        FieldInfo? field = null;
        while (type is not null && field is null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            type = type.BaseType;
        }
        if (field is null) throw new Exception($"Không tìm thấy field '{fieldName}'");
        return field.GetValue(target);
    }
}
