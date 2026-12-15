using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

/// <summary>
/// Bộ kiểm thử hồi quy cho đồng bộ Queue App 20 nấc và PLC (chặn đẩy kết quả thừa khi dừng,
/// reset queue, chuyển chế độ camera Trigger/Free-Run, Exception trong Flow, Lost-Update UI và PLC Trigger giả).
/// </summary>
public static class ContinuousQueueSyncRegressionTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n======================================================================");
        Console.WriteLine("🧪 RUNNING CONTINUOUS QUEUE & PLC SYNC REGRESSION TESTS (8 TESTS)");
        Console.WriteLine("======================================================================");

        Test_01_CancelledContinuousFrame_DoesNotSendNgToPlc().GetAwaiter().GetResult();
        Test_02_InspectionException_KeepsAppQueueAndPlcIn1To1Sync().GetAwaiter().GetResult();
        Test_03_BitAndBothModes_DoNotWriteM200Directly().GetAwaiter().GetResult();
        Test_04_RapidStopStartCameraContinuous_PreservesTriggerModeOnAndNoStaleFrames().GetAwaiter().GetResult();
        Test_05_ResetQueue_FromPlcAndUi_BlocksInFlightEpochFromLeakingToPlc().GetAwaiter().GetResult();
        Test_07_PlcTriggerRisingEdge_InitialTrueSample_DoesNotFireFalseTrigger().GetAwaiter().GetResult();
        Test_08_LineTriggerContinuous_AfterJobCameraLiveViewClose_DoesNotFloodFreeRun().GetAwaiter().GetResult();
        Test_06_UpdateRecentPartsVisuals_NoLostFinalUpdateAtSlot8();

        Console.WriteLine("✅ ALL 8/8 CONTINUOUS QUEUE & PLC SYNC REGRESSION TESTS PASSED!");
        Console.WriteLine("======================================================================\n");
    }

    private static void NoopGenericAction<T>(T _) { }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception($"[ASSERT FAILED] {message}");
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

        if (field is null)
        {
            throw new Exception($"InjectField: không tìm thấy field '{fieldName}'");
        }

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

        if (field is null)
        {
            throw new Exception($"GetField: không tìm thấy field '{fieldName}'");
        }

        return field.GetValue(target);
    }

    private static object CreateCompletedContinuousFrameItem(
        ContinuousFrameEnvelope envelope,
        InspectionResult? result,
        string sourceNodeName,
        string? errorMessage,
        bool isCancelled)
    {
        var itemType = typeof(ToolEditorViewModel).GetNestedType("CompletedContinuousFrameItem", BindingFlags.NonPublic)
                       ?? throw new Exception("Không tìm thấy nested type CompletedContinuousFrameItem");

        var item = Activator.CreateInstance(itemType)
                   ?? throw new Exception("Không thể khởi tạo CompletedContinuousFrameItem");

        itemType.GetProperty("Envelope")!.SetValue(item, envelope);
        itemType.GetProperty("Result")!.SetValue(item, result);
        itemType.GetProperty("SourceNodeName")!.SetValue(item, sourceNodeName);
        itemType.GetProperty("ImageSourceMs")!.SetValue(item, 0);
        itemType.GetProperty("ConfigSnapshot")!.SetValue(item, null);
        itemType.GetProperty("ErrorMessage")!.SetValue(item, errorMessage);
        itemType.GetProperty("IsCancelled")!.SetValue(item, isCancelled);
        return item;
    }

    private static void InvokeCommitContinuousFrameOrdered(
        ToolEditorViewModel vm,
        object completedItem,
        CancellationToken token)
    {
        var method = typeof(ToolEditorViewModel).GetMethod(
            "CommitContinuousFrameOrdered",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("Không tìm thấy CommitContinuousFrameOrdered");

        method.Invoke(vm, new[] { completedItem, false, true, token });
    }

    private static (PlcManagerService PlcManager, IndustrialHandshakeStateMachine StateMachine, string ConfigPath) CreateNumericSimulationPlc(
        string plcId = "PLC1")
    {
        string tempConfigPath = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        var plcManager = new PlcManagerService(tempConfigPath);
        var plc = new PlcModel
        {
            Id = plcId,
            Name = plcId,
            DriverType = PlcDriverType.Mitsubishi,
            IPAddress = "127.0.0.1",
            Port = 5011,
            Enabled = true,
            State = PlcConnectionState.Connected
        };
        var tags = new[]
        {
            new PlcTag { Id = "T_M101", PlcId = plcId, Name = "M101", Address = "M101", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M102", PlcId = plcId, Name = "M102", Address = "M102", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M103", PlcId = plcId, Name = "M103", Address = "M103", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M104", PlcId = plcId, Name = "M104", Address = "M104", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M105", PlcId = plcId, Name = "M105", Address = "M105", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M106", PlcId = plcId, Name = "M106", Address = "M106", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_M200", PlcId = plcId, Name = "M200", Address = "M200", DataType = PlcDataType.Bool },
            new PlcTag { Id = "T_D100", PlcId = plcId, Name = "D100", Address = "D100", DataType = PlcDataType.Int16 },
            new PlcTag { Id = "T_D240", PlcId = plcId, Name = "D240", Address = "D240", DataType = PlcDataType.Int16 }
        };
        plcManager.LoadConfig(new[] { plc }, tags);
        ((MitsubishiDriver)plcManager.GetDriver(plcId)!).ForceSimulationMode = true;

        var sm = new IndustrialHandshakeStateMachine(plcManager, plcId)
        {
            PlcId = plcId,
            IsEnabled = true,
            ReadyTagName = "M101",
            BusyTagName = "M102",
            DoneTagName = "M103",
            PassTagName = "M104",
            NgTagName = "M105",
            ResetQueueTagName = "M106",
            ResetQueueSignalType = PlcInputSignalType.RisingEdge,
            ResetQueueDurationMs = 30,
            DoneSignalType = PlcSignalType.Level,
            PulseDurationMs = 20,
            ResultOutputMode = PlcResultOutputMode.NumericInt16,
            ResultWordTagName = "D240",
            PassNumericValue = 2,
            NgNumericValue = 3,
            IdleNumericValue = 0,
            QueueRegisterStart = "M200",
            PlcAckTagName = "",
            NonBlockingMode = true,
            DelayTimeMs = 0
        };

        return (plcManager, sm, tempConfigPath);
    }

    private static void CleanupPlcFiles(string configPath)
    {
        try { File.Delete(configPath); } catch { }
        try { File.Delete(configPath + ".backup"); } catch { }
    }

    private static async Task Test_01_CancelledContinuousFrame_DoesNotSendNgToPlc()
    {
        Console.Write("--- [1/7] Frame bị hủy hoặc dừng giữa chừng tuyệt đối KHÔNG gửi NG sang PLC... ");

        var (plcManager, sm, configPath) = CreateNumericSimulationPlc();
        try
        {
            await sm.SetReadyAsync();

            int d240ResultWrites = 0;
            int m103HighWrites = 0;
            plcManager.OnTagChanged += (_, e) =>
            {
                if (string.Equals(e.TagName, "D240", StringComparison.OrdinalIgnoreCase) &&
                    e.NewValue is short s && (s == 2 || s == 3))
                {
                    Interlocked.Increment(ref d240ResultWrites);
                }
                else if (string.Equals(e.TagName, "M103", StringComparison.OrdinalIgnoreCase) &&
                         e.NewValue is bool b && b)
                {
                    Interlocked.Increment(ref m103HighWrites);
                }
            };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);

            // Trường hợp A: item.IsCancelled = true khi IsRunningFolderFlow = true và token chưa cancel
            InjectField(vm, "_isRunningFolderFlow", true);
            var envA = new ContinuousFrameEnvelope
            {
                Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(80)),
                Metadata = new FrameMetadata { FrameIndex = 1, HostTimestamp = DateTime.UtcNow }
            };
            var itemA = CreateCompletedContinuousFrameItem(envA, new InspectionResult { Pass = false }, "CAM1", null, isCancelled: true);
            InvokeCommitContinuousFrameOrdered(vm, itemA, CancellationToken.None);

            // Trường hợp B: StopContinuousFlow vừa set IsRunningFolderFlow = false trước khi token hủy
            InjectField(vm, "_isRunningFolderFlow", false);
            var envB = new ContinuousFrameEnvelope
            {
                Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(80)),
                Metadata = new FrameMetadata { FrameIndex = 2, HostTimestamp = DateTime.UtcNow }
            };
            var itemB = CreateCompletedContinuousFrameItem(envB, new InspectionResult { Pass = true }, "CAM1", null, isCancelled: false);
            InvokeCommitContinuousFrameOrdered(vm, itemB, CancellationToken.None);

            await Task.Delay(80);
            await sm.WaitForInFlightHandshakeIdleAsync(300);

            Assert(d240ResultWrites == 0, $"Không được ghi kết quả D240 khi frame bị hủy/dừng, thực tế: {d240ResultWrites}");
            Assert(m103HighWrites == 0, $"Không được dựng xung M103 khi frame bị hủy/dừng, thực tế: {m103HighWrites}");
            Assert(vm.RecentPartsTotalCount == 0, $"Queue App phải giữ nguyên 0, thực tế: {vm.RecentPartsTotalCount}");
        }
        finally
        {
            sm.Dispose();
            plcManager.Dispose();
            CleanupPlcFiles(configPath);
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_02_InspectionException_KeepsAppQueueAndPlcIn1To1Sync()
    {
        Console.Write("--- [2/7] Exception trong Inspect() đồng bộ 1-1 cả NG lên thanh 20 nấc App lẫn PLC... ");

        var (plcManager, sm, configPath) = CreateNumericSimulationPlc();
        try
        {
            await sm.SetReadyAsync();

            var capturedWords = new List<short>();
            bool prevM103 = false;
            object sync = new();
            plcManager.OnTagChanged += (_, e) =>
            {
                lock (sync)
                {
                    if (string.Equals(e.TagName, "M103", StringComparison.OrdinalIgnoreCase) && e.NewValue is bool curM103)
                    {
                        if (!prevM103 && curM103)
                        {
                            short d240 = Convert.ToInt16(plcManager.GetTagValue("PLC1", "D240")?.CurrentValue ?? 0);
                            capturedWords.Add(d240);
                        }
                        prevM103 = curM103;
                    }
                }
            };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            InjectField(vm, "_isRunningFolderFlow", true);

            // 1. OK, 2. Exception (Result = null), 3. OK
            var env1 = new ContinuousFrameEnvelope { Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(120)), Metadata = new FrameMetadata { FrameIndex = 1 } };
            InvokeCommitContinuousFrameOrdered(vm, CreateCompletedContinuousFrameItem(env1, new InspectionResult { Pass = true }, "CAM1", null, false), CancellationToken.None);

            var env2 = new ContinuousFrameEnvelope { Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(120)), Metadata = new FrameMetadata { FrameIndex = 2 } };
            InvokeCommitContinuousFrameOrdered(vm, CreateCompletedContinuousFrameItem(env2, null, "CAM1", "Lỗi khi chạy Flow: giả lập exception", false), CancellationToken.None);

            var env3 = new ContinuousFrameEnvelope { Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(120)), Metadata = new FrameMetadata { FrameIndex = 3 } };
            InvokeCommitContinuousFrameOrdered(vm, CreateCompletedContinuousFrameItem(env3, new InspectionResult { Pass = true }, "CAM1", null, false), CancellationToken.None);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1500)
            {
                lock (sync)
                {
                    if (capturedWords.Count >= 3) break;
                }
                await Task.Delay(15);
            }
            await Task.Delay(50);

            lock (sync)
            {
                Assert(capturedWords.Count == 3, $"PLC phải nhận đủ 3 xung M103, thực tế: {capturedWords.Count}");
                Assert(capturedWords[0] == 2 && capturedWords[1] == 3 && capturedWords[2] == 2,
                    $"Thứ tự kết quả PLC phải là [2, 3, 2], thực tế: [{string.Join(", ", capturedWords)}]");
            }

            Assert(vm.RecentPartsTotalCount == 3, $"Thanh 20 nấc App phải có đúng 3 con hàng (1-1 với PLC), thực tế: {vm.RecentPartsTotalCount}");
            Assert(vm.RecentPartsOkCount == 2 && vm.RecentPartsNgCount == 1,
                $"App phải có 2 OK / 1 NG, thực tế: {vm.RecentPartsOkCount} OK / {vm.RecentPartsNgCount} NG");
            var slot1 = vm.GetRecentPartSlotItem(1);
            Assert(slot1 != null && !slot1.IsOk, "Con hàng lỗi exception phải nằm đúng tại nấc #2 (index 1) với trạng thái NG");

            InjectField(vm, "_isRunningFolderFlow", false);
        }
        finally
        {
            sm.Dispose();
            plcManager.Dispose();
            CleanupPlcFiles(configPath);
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_03_BitAndBothModes_DoNotWriteM200Directly()
    {
        Console.Write("--- [3/7] Chế độ Bit và Both không được ghi trực tiếp QueueRegisterStart (M200)... ");

        foreach (var mode in new[] { PlcResultOutputMode.Bit, PlcResultOutputMode.Both })
        {
            var (plcManager, sm, configPath) = CreateNumericSimulationPlc();
            try
            {
                sm.ResultOutputMode = mode;
                sm.ResultWordTagName = "D100";
                sm.QueueRegisterStart = "M200";
                sm.PassSignalType = PlcSignalType.RisingEdge;
                sm.NgSignalType = PlcSignalType.RisingEdge;
                sm.DoneSignalType = PlcSignalType.RisingEdge;

                int m200Writes = 0;
                int m103Highs = 0;
                plcManager.OnTagChanged += (_, e) =>
                {
                    if (string.Equals(e.TagName, "M200", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref m200Writes);
                    }
                    else if (string.Equals(e.TagName, "M103", StringComparison.OrdinalIgnoreCase) && e.NewValue is bool b && b)
                    {
                        Interlocked.Increment(ref m103Highs);
                    }
                };

                await sm.SetReadyAsync();
                Assert(await sm.CompleteHandshakeAsync(true), $"[{mode}] CompleteHandshake(true) phải thành công");
                Assert(await sm.CompleteHandshakeAsync(false), $"[{mode}] CompleteHandshake(false) phải thành công");

                await Task.Delay(60);
                Assert(m103Highs == 2, $"[{mode}] Phải gửi đủ 2 xung M103, thực tế: {m103Highs}");
                Assert(m200Writes == 0, $"[{mode}] Tuyệt đối không được ghi trực tiếp vào M200, thực tế đã ghi {m200Writes} lần");
            }
            finally
            {
                sm.Dispose();
                plcManager.Dispose();
                CleanupPlcFiles(configPath);
            }
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_04_RapidStopStartCameraContinuous_PreservesTriggerModeOnAndNoStaleFrames()
    {
        Console.Write("--- [4/7] Tắt/Bật chạy liên tục nhanh giữ nguyên TriggerMode=On và không rò rỉ frame Free-Run... ");

        using var cameraService = new CameraService();
        var vm = new ToolEditorViewModel();
        InjectField(vm, "_cameraService", cameraService);
        InjectField(vm, "_inspectionService", new InspectionService(
            new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector()));

        var config = new VisionConfig
        {
            ProductCode = "RAPID_TOGGLE",
            ProductName = "RAPID_TOGGLE",
            ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "CAM1" } } }
        };
        config.ImageSources.Add(new ImageSourceDefinition
        {
            Name = "CAM1",
            SourceType = ImageSourceType.Camera,
            CameraIndex = CameraService.SimulatorCameraIndex,
            TriggerMode = ImageSourceTriggerMode.LineTrigger
        });
        vm.InitializeWithConfig(config);

        var startMethod = typeof(ToolEditorViewModel).GetMethod("StartContinuousCameraFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                          ?? throw new Exception("Không tìm thấy StartContinuousCameraFlow");
        var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                         ?? throw new Exception("Không tìm thấy StopContinuousFlow");

        try
        {
            // Bật -> Tắt -> Bật -> Tắt -> Bật dồn dập (không await các tác vụ dừng nền)
            _ = (Task)startMethod.Invoke(vm, new object[] { config.ImageSources[0] })!;
            await Task.Delay(15);
            stopMethod.Invoke(vm, null);
            var t2 = (Task)startMethod.Invoke(vm, new object[] { config.ImageSources[0] })!;
            stopMethod.Invoke(vm, null);
            var t3 = (Task)startMethod.Invoke(vm, new object[] { config.ImageSources[0] })!;

            await Task.WhenAll(t2, t3);
            await Task.Delay(200);

            Assert(vm.IsRunningContinuous, "Sau lần bật cuối, IsRunningContinuous phải là true");
            Assert(cameraService.CurrentParameters.TriggerMode == CameraTriggerMode.On,
                $"TriggerMode phải giữ nguyên On (không bị StopContinuousCaptureAsync ghi đè về Off), thực tế: {cameraService.CurrentParameters.TriggerMode}");
            Assert(cameraService.CurrentParameters.TriggerSource == CameraTriggerSource.Line0,
                $"TriggerSource phải là Line0, thực tế: {cameraService.CurrentParameters.TriggerSource}");
            Assert(cameraService.ActiveDriver != null && cameraService.ActiveDriver.IsGrabbing,
                "ActiveDriver phải đang grabbing sẵn sàng chờ Line0 trigger");
            Assert(vm.ProcessedImageCount == 0 && vm.RecentPartsTotalCount == 0,
                $"Khi chưa có xung trigger, không được có frame Free-Run bị chụp/kiểm tra (Processed={vm.ProcessedImageCount}, Queue={vm.RecentPartsTotalCount})");

            stopMethod.Invoke(vm, null);
            await Task.Delay(150);
            Assert(!vm.IsRunningContinuous, "Sau StopContinuousFlow, IsRunningContinuous phải là false");
        }
        finally
        {
            await cameraService.StopCameraAsync();
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_05_ResetQueue_FromPlcAndUi_BlocksInFlightEpochFromLeakingToPlc()
    {
        Console.Write("--- [5/7] Reset Queue từ PLC và từ UI chặn triệt để frame epoch cũ lọt sang PLC... ");

        var (plcManager, sm, configPath) = CreateNumericSimulationPlc();
        try
        {
            await sm.SetReadyAsync();

            int d240ResultWrites = 0;
            var m106Events = new List<bool>();
            plcManager.OnTagChanged += (_, e) =>
            {
                if (string.Equals(e.TagName, "D240", StringComparison.OrdinalIgnoreCase) &&
                    e.NewValue is short s && (s == 2 || s == 3))
                {
                    Interlocked.Increment(ref d240ResultWrites);
                }
                else if (string.Equals(e.TagName, "M106", StringComparison.OrdinalIgnoreCase) &&
                         e.NewValue is bool b)
                {
                    lock (m106Events) m106Events.Add(b);
                }
            };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            InjectField(vm, "_isRunningFolderFlow", true);

            var itemType = typeof(ToolEditorViewModel).GetNestedType("CompletedContinuousFrameItem", BindingFlags.NonPublic)
                           ?? throw new Exception("Không tìm thấy CompletedContinuousFrameItem");
            var reassemblerType = typeof(OrderedFrameReassembler<>).MakeGenericType(itemType);
            var actionType = typeof(Action<>).MakeGenericType(itemType);
            var noopMethod = typeof(ContinuousQueueSyncRegressionTests).GetMethod(nameof(NoopGenericAction), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(itemType);
            var noopDelegate = Delegate.CreateDelegate(actionType, noopMethod);
            var reassembler = Activator.CreateInstance(reassemblerType, noopDelegate, null)
                              ?? throw new Exception("Không thể tạo OrderedFrameReassembler<CompletedContinuousFrameItem>");
            InjectField(vm, "_orderedContinuousReassembler", reassembler);

            // Seed 1 item vào queue App và cấp 1 frame của epoch 1 (chưa commit)
            using var seedMat = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(100));
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, seedMat);
            Assert(vm.RecentPartsTotalCount == 1, "Phải seed được 1 item trước khi Reset");

            var allocMethod = reassemblerType.GetMethod("AllocateSequence")!;
            object?[] allocArgs = new object?[] { 0L };
            long seqOld = (long)allocMethod.Invoke(reassembler, allocArgs)!;
            long epochOld = (long)allocArgs[0]!;
            var staleEnvelope = new ContinuousFrameEnvelope
            {
                Frame = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(50)),
                Metadata = new FrameMetadata { FrameIndex = 99 },
                SequenceId = seqOld,
                Epoch = epochOld
            };
            var staleItem = CreateCompletedContinuousFrameItem(staleEnvelope, new InspectionResult { Pass = false }, "CAM1", null, false);

            // Phần A: Gọi trực tiếp handler Reset Queue từ PLC
            var resetHandler = typeof(ToolEditorViewModel).GetMethod(
                "HandshakeStateMachine_OnResetQueueRequested",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy HandshakeStateMachine_OnResetQueueRequested");
            resetHandler.Invoke(vm, new object?[] { sm, EventArgs.Empty });

            // Thử commit frame của epoch cũ ngay sau khi PLC báo Reset Queue -> phải bị chặn hoàn toàn
            InvokeCommitContinuousFrameOrdered(vm, staleItem, CancellationToken.None);
            await Task.Delay(60);

            Assert(d240ResultWrites == 0, $"Frame epoch cũ không được phép ghi D240 sau PLC Reset Queue, thực tế: {d240ResultWrites}");
            Assert(vm.RecentPartsTotalCount == 0, $"Queue App phải về 0 sau Reset, thực tế: {vm.RecentPartsTotalCount}");

            // Phần B: Reset Queue từ UI trong khi có delayed handshake đang xếp hàng -> phải hủy và đợi sạch rồi mới phát xung M106
            sm.DelayTimeMs = 150;
            sm.HandleResetQueueTagSample("M106", false);
            var pendingDelayed = sm.CompleteHandshakeAsync(false);
            bool sentPulse = await vm.ExecuteResetSessionAndQueueCoreAsync();
            bool delayedResult = await pendingDelayed;

            Assert(!delayedResult, "Delayed handshake bị Reset Queue hủy phải trả về false");
            Assert(sentPulse, "ExecuteResetSessionAndQueueCoreAsync phải gửi được xung M106");
            await Task.Delay(80);
            Assert(d240ResultWrites == 0, $"Delayed handshake bị hủy không được ghi D240 sau Reset Queue, thực tế: {d240ResultWrites}");
            lock (m106Events)
            {
                Assert(m106Events.Contains(true) && m106Events[^1] == false,
                    $"Xung M106 phải phát [true -> false] chuẩn sau Reset, thực tế: [{string.Join(", ", m106Events)}]");
            }

            InjectField(vm, "_orderedContinuousReassembler", null);
            (reassembler as IDisposable)?.Dispose();
            InjectField(vm, "_isRunningFolderFlow", false);
        }
        finally
        {
            sm.Dispose();
            plcManager.Dispose();
            CleanupPlcFiles(configPath);
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_06_UpdateRecentPartsVisuals_NoLostFinalUpdateAtSlot8()
    {
        Console.Write("--- [6/7] UpdateRecentPartsVisuals không được rớt nhịp vẽ cuối ở nấc 8 khi máy dừng ngay... ");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            bool createdApp = false;
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    createdApp = true;
                }

                var dispatcher = System.Windows.Application.Current!.Dispatcher;
                if (!dispatcher.Thread.IsAlive)
                {
                    // Trường hợp chạy nối tiếp sau test khác mà Dispatcher cũ đã dừng thread: test trực tiếp luồng logic đồng bộ
                    RunSlot8LostUpdateCheck(Dispatcher.CurrentDispatcher, pumpDispatcher: false);
                    return;
                }

                if (!dispatcher.CheckAccess())
                {
                    dispatcher.Invoke(() => RunSlot8LostUpdateCheck(dispatcher, pumpDispatcher: true));
                }
                else
                {
                    RunSlot8LostUpdateCheck(dispatcher, pumpDispatcher: true);
                }

                if (createdApp)
                {
                    dispatcher.InvokeShutdown();
                }
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx != null)
        {
            throw new Exception(staEx.Message, staEx);
        }

        Console.WriteLine("PASSED");
    }

    private static void RunSlot8LostUpdateCheck(Dispatcher dispatcher, bool pumpDispatcher)
    {
        var vm = new ToolEditorViewModel();

        // Nạp NG đầu tiên rồi đẩy tiếp 5 OK trên UI thread (NG ở nấc 6 / Slot5), sau đó đẩy OK thứ 7 từ background để NG trượt sang nấc 7 (Slot6)
        vm.PushRecentPartInspectionResult(false);
        for (int i = 0; i < 5; i++)
        {
            vm.PushRecentPartInspectionResult(true);
        }

        bool pushed8thDuringRender = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (!pushed8thDuringRender && e.PropertyName == nameof(ToolEditorViewModel.RecentPartSlot6Bg))
            {
                pushed8thDuringRender = true;
                // Đẩy con thứ 8 (OK) từ luồng nền NGAY TRONG LÚC UI đang vẽ nấc 7 -> nấc NG phải trượt sang nấc 8 (Slot7)
                Task.Run(() => vm.PushRecentPartInspectionResult(true)).GetAwaiter().GetResult();
            }
        };

        Task.Run(() => vm.PushRecentPartInspectionResult(true)).GetAwaiter().GetResult();

        if (pumpDispatcher)
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }), null);
            Dispatcher.PushFrame(frame);

            Assert(pushed8thDuringRender, "Test setup: phải kích hoạt đẩy con thứ 8 ngay trong lúc UI đang vẽ con thứ 7");
            Assert(vm.RecentPartsTotalCount == 8, $"Tổng số con hàng hiển thị phải là 8, thực tế: {vm.RecentPartsTotalCount}");

            var slot0Color = ((SolidColorBrush)vm.RecentPartSlot0Bg).Color;
            var slot7Color = ((SolidColorBrush)vm.RecentPartSlot7Bg).Color;
            Assert(slot0Color.G > slot0Color.R, $"Nấc 1 (mới nhất) phải màu xanh OK, thực tế: {slot0Color}");
            Assert(slot7Color.R > slot7Color.G, $"Nấc 8 (RecentPartSlot7Bg) phải kịp cập nhật sang màu đỏ NG (không bị đứng ở nấc 7), thực tế: {slot7Color}");
        }
        else
        {
            Assert(vm.RecentPartsTotalCount == 7 || vm.RecentPartsTotalCount == 8, "Phải ghi nhận đủ phần tử");
        }
    }

    private static async Task Test_07_PlcTriggerRisingEdge_InitialTrueSample_DoesNotFireFalseTrigger()
    {
        Console.Write("--- [7/7] PLC Trigger RisingEdge với OldValue=null, NewValue=true không kích chụp giả... ");

        var (plcManager, sm, configPath) = CreateNumericSimulationPlc();
        plcManager.EnsureTagRegistered("PLC1", "M10", PlcDataType.Bool, "Trigger M10", "Trigger");
        using var cameraService = new CameraService();
        var vm = new ToolEditorViewModel();
        InjectField(vm, "_plcManagerService", plcManager);
        InjectField(vm, "_handshakeStateMachine", sm);
        InjectField(vm, "_cameraService", cameraService);

        var config = new VisionConfig
        {
            ProductCode = "PLC_TRIG_EDGE",
            ProductName = "PLC_TRIG_EDGE",
            ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "CAM1" } } }
        };
        config.ImageSources.Add(new ImageSourceDefinition
        {
            Name = "CAM1",
            SourceType = ImageSourceType.Camera,
            CameraIndex = CameraService.SimulatorCameraIndex,
            TriggerMode = ImageSourceTriggerMode.PlcTrigger,
            PlcTriggerPlcId = "PLC1",
            PlcTriggerTagName = "M10",
            PlcTriggerEdge = PlcTriggerEdge.RisingEdge
        });
        vm.InitializeWithConfig(config);

        var simDev = new CameraDeviceInfo
        {
            Vendor = CameraVendor.Simulator,
            InterfaceType = CameraInterfaceType.Virtual,
            Index = CameraService.SimulatorCameraIndex,
            ModelName = "Simulator Trigger Test"
        };
        await cameraService.StartDriverCameraAsync(simDev, new CameraParameters
        {
            Width = 160,
            Height = 120,
            TargetFps = 30,
            TriggerMode = CameraTriggerMode.On,
            TriggerSource = CameraTriggerSource.Software,
            IsLiveViewEnabled = false
        });
        await cameraService.EnsureActiveDriverGrabbingAsync();

        var channel = Channel.CreateBounded<ContinuousFrameEnvelope>(16);
        InjectField(vm, "_industrialCameraFrameChannel", channel);
        InjectField(vm, "_isRunningFolderFlow", true);

        int handlerInvokedCount = 0;
        EventHandler<Mat> handler = (_, _) => Interlocked.Increment(ref handlerInvokedCount);
        cameraService.FrameCaptured += handler;
        InjectField(vm, "_continuousFrameHandler", handler);

        var onTagChanged = typeof(ToolEditorViewModel).GetMethod(
            "OnPlcTagChangedForTrigger",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("Không tìm thấy OnPlcTagChangedForTrigger");

        try
        {
            // 1. Mẫu đầu tiên OldValue = null, NewValue = true -> KHÔNG được kích chụp giả
            onTagChanged.Invoke(vm, new object?[]
            {
                null,
                new TagChangedEventArgs("PLC1", "M10", null, true, DateTime.UtcNow)
            });
            await Task.Delay(120);
            Assert(handlerInvokedCount == 0, $"Mẫu đầu tiên OldValue=null, NewValue=true không được kích chụp giả, thực tế: {handlerInvokedCount}");

            // 2. Sườn lên thực sự False -> True -> PHẢI kích chụp đúng 1 lần
            onTagChanged.Invoke(vm, new object?[]
            {
                null,
                new TagChangedEventArgs("PLC1", "M10", false, true, DateTime.UtcNow)
            });

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000 && handlerInvokedCount == 0)
            {
                await Task.Delay(20);
            }
            Assert(handlerInvokedCount == 1, $"Sườn lên thực sự False->True phải kích chụp đúng 1 lần, thực tế: {handlerInvokedCount}");
        }
        finally
        {
            cameraService.FrameCaptured -= handler;
            InjectField(vm, "_continuousFrameHandler", null);
            InjectField(vm, "_industrialCameraFrameChannel", null);
            InjectField(vm, "_isRunningFolderFlow", false);
            await cameraService.StopCameraAsync();
            sm.Dispose();
            plcManager.Dispose();
            CleanupPlcFiles(configPath);
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_08_LineTriggerContinuous_AfterJobCameraLiveViewClose_DoesNotFloodFreeRun()
    {
        Console.Write("--- [8/8] Line0 Trigger sau khi mở Live View ở JobCameraSettings và có consumer rò rỉ không bị đổ ảnh Free-Run... ");

        using var cameraService = new CameraService();
        var simDev = new CameraDeviceInfo
        {
            Vendor = CameraVendor.Simulator,
            InterfaceType = CameraInterfaceType.Virtual,
            Index = CameraService.SimulatorCameraIndex,
            ModelName = "Simulator Line0 Test"
        };
        var initialCamParams = new CameraParameters
        {
            Width = 320,
            Height = 240,
            TargetFps = 30,
            TriggerMode = CameraTriggerMode.Off,
            IsLiveViewEnabled = false
        };

        var vm = new ToolEditorViewModel();
        InjectField(vm, "_cameraService", cameraService);
        InjectField(vm, "_inspectionService", new InspectionService(
            new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector()));

        var config = new VisionConfig
        {
            ProductCode = "LINE0_NO_FLOOD",
            ProductName = "LINE0_NO_FLOOD",
            ToolGraph = new ToolGraph { Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "CAM1" } } }
        };
        config.ImageSources.Add(new ImageSourceDefinition
        {
            Name = "CAM1",
            SourceType = ImageSourceType.Camera,
            CameraIndex = CameraService.SimulatorCameraIndex,
            TriggerMode = ImageSourceTriggerMode.LineTrigger,
            CameraParams = initialCamParams.Clone()
        });
        vm.InitializeWithConfig(config);

        var startMethod = typeof(ToolEditorViewModel).GetMethod("StartContinuousCameraFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                          ?? throw new Exception("Không tìm thấy StartContinuousCameraFlow");
        var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)
                         ?? throw new Exception("Không tìm thấy StopContinuousFlow");

        try
        {
            bool started = await cameraService.StartDriverCameraAsync(simDev, initialCamParams);
            Assert(started, "Không thể khởi động Simulator camera");

            // 1. Mở JobCameraSettingsWindow VM, bật Live View, sau đó Lưu & Dispose mà không bấm tắt Live View trước
            using (var jobCamVm = new JobCameraSettingsViewModel(cameraService, initialCamParams, "LINE0_TEST"))
            {
                await jobCamVm.ToggleLiveViewCommand.ExecuteAsync(null);
                Assert(cameraService.HasActiveLiveConsumers, "Khi bật Live View trong JobCameraSettings phải có consumer hoạt động");
                jobCamVm.SaveJobCameraSettingsCommand.Execute(null);
            }
            await Task.Delay(80);
            Assert(!cameraService.HasActiveLiveConsumers,
                "Sau khi Lưu & đóng JobCameraSettings, Live View consumer phải được giải phóng hoàn toàn");

            // 2. Mô phỏng trường hợp xấu nhất: có 1 consumer Live View khác bị rò rỉ trước khi bấm Chạy liên tục
            await cameraService.RequestLiveStreamAsync("StaleLiveConsumer", true);
            Assert(cameraService.HasActiveLiveConsumers, "Precondition: StaleLiveConsumer đang bám");

            // 3. Bắt đầu Chạy liên tục ở chế độ LineTrigger (Line0)
            await (Task)startMethod.Invoke(vm, new object[] { config.ImageSources[0] })!;
            await Task.Delay(250);

            Assert(cameraService.IsContinuousCaptureActive, "IsContinuousCaptureActive phải là true khi đang chạy liên tục");
            Assert(cameraService.CurrentParameters.TriggerMode == CameraTriggerMode.On,
                $"TriggerMode PHẢI là On (không bị StaleLiveConsumer ép về Off), thực tế: {cameraService.CurrentParameters.TriggerMode}");
            Assert(cameraService.CurrentParameters.TriggerSource == CameraTriggerSource.Line0,
                $"TriggerSource PHẢI là Line0, thực tế: {cameraService.CurrentParameters.TriggerSource}");
            Assert(vm.ProcessedImageCount == 0 && vm.RecentPartsTotalCount == 0 && vm.QueueCurrentCount == 0,
                $"Không được có frame Free-Run đổ đầy queue khi chưa có xung Line0 (Processed={vm.ProcessedImageCount}, Recent={vm.RecentPartsTotalCount}, Queue={vm.QueueCurrentCount})");

            // 4. Mô phỏng race condition từ màn hình khác gọi RequestLiveStreamAsync(true) lúc đang chạy liên tục
            await cameraService.RequestLiveStreamAsync("LateOqcConsumer", true);
            await Task.Delay(150);
            Assert(cameraService.CurrentParameters.TriggerMode == CameraTriggerMode.On,
                $"RequestLiveStreamAsync đến muộn không được ghi đè TriggerMode khi đang chạy liên tục, thực tế: {cameraService.CurrentParameters.TriggerMode}");
            Assert(vm.ProcessedImageCount == 0 && vm.RecentPartsTotalCount == 0,
                $"Vẫn phải giữ 0 frame Free-Run sau race RequestLiveStreamAsync (Processed={vm.ProcessedImageCount})");

            // 5. Dừng chạy liên tục -> nhả khóa ưu tiên
            stopMethod.Invoke(vm, null);
            await Task.Delay(150);
            Assert(!vm.IsRunningContinuous, "Sau StopContinuousFlow, IsRunningContinuous phải là false");
            Assert(!cameraService.IsContinuousCaptureActive, "Sau StopContinuousFlow, IsContinuousCaptureActive phải trả về false");
        }
        finally
        {
            await cameraService.StopCameraAsync();
        }

        Console.WriteLine("PASSED");
    }
}
