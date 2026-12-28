using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.ViewModels.PLC;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử tự động cho Task 471:
///  1. XAML ToolEditorView.xaml có ô nhập Điểm dừng & Bước nhảy ngay sau Mã SP và trước cụm chip PLC;
///     PlcManagerWindow.xaml có 2 ô cấu hình địa chỉ truyền Điểm dừng & Bước nhảy và bỏ 2 ô cũ không dùng.
///  2. Mặc định VisionConfig (StopPoint=8, StepSize=1) & IndustrialHandshakeConfig (StopPointAddress="D500", StepSizeAddress="D501").
///  3. Lưu & nạp riêng theo từng Job (.job), tương thích ngược file .job cũ không có 2 trường mới.
///  4. Khi bắt đầu Chạy liên tục, truyền đúng 1 lần giá trị Điểm dừng & Bước nhảy xuống PLC dạng Int16 trước VisionReady;
///     hỗ trợ địa chỉ tùy chỉnh / rỗng; chạy 1 lần (RunOnce) và vòng lặp từng con hàng KHÔNG gửi lại.
///  5. EnsureIndustrialTagsRegistered đăng ký D500, D501 dạng Int16 và PlcManagerViewModel.AvailableTagNames có D500, D501.
/// </summary>
public static class JobRunParametersPlcTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("🚦 RUNNING JOB STOP POINT & STEP SIZE PLC TESTS (TASK 471)");
        Console.WriteLine("=========================================================");

        Test_01_XamlLayout_ToolEditorChipsOrder_And_HandshakeAddresses();
        Test_02_Defaults_CopyFrom_And_HasConfiguredTagsCompatibility();
        Test_03_JobPersistence_SaveLoadPerJob_And_BackwardCompatibility();
        Test_04_ContinuousStart_SendsOnce_Int16_BeforeReady_And_RunOnceDoesNotSend();
        Test_05_EnsureIndustrialTagsRegistered_And_AvailableTagNames();
        Test_06_ContinuousStartAndResetQueueUiOrPlc_SelectsJobStopPointSlot();

        Console.WriteLine("✅ ALL JOB STOP POINT & STEP SIZE PLC TESTS PASSED (6/6)!");
        Console.WriteLine("=========================================================\n");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VisionInspectionApp.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Không tìm thấy thư mục gốc chứa VisionInspectionApp.slnx");
    }

    private static void InjectField(object target, string fieldName, object? value)
    {
        var type = target.GetType();
        FieldInfo? field = null;
        while (type is not null && field is null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            type = type.BaseType;
        }
        if (field is null) throw new MissingFieldException($"Field '{fieldName}' không tồn tại trên {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static void Test_01_XamlLayout_ToolEditorChipsOrder_And_HandshakeAddresses()
    {
        Console.Write("--- [1/5] Kiểm tra XAML: thứ tự Điểm dừng/Bước nhảy trên ToolEditorView & địa chỉ trong PlcManagerWindow... ");

        string root = FindRepoRoot();
        string toolEditorXamlPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        string plcWindowXamlPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "PLC", "PlcManagerWindow.xaml");

        var toolDoc = XDocument.Load(toolEditorXamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        XElement? FindByName(XDocument doc, string name)
        {
            foreach (var el in doc.Descendants())
            {
                if (el.Attribute(x + "Name")?.Value == name) return el;
            }
            return null;
        }

        var productChip = FindByName(toolDoc, "ProductCodeInputChip");
        var stopChip = FindByName(toolDoc, "StopPointInputChip");
        var stepChip = FindByName(toolDoc, "StepSizeInputChip");
        var stopEaChip = FindByName(toolDoc, "StopEaInputChip");
        var plcChipsPanel = FindByName(toolDoc, "PlcMachineStateChipsPanel");
        var txtStop = FindByName(toolDoc, "TxtJobStopPoint");
        var txtStep = FindByName(toolDoc, "TxtJobStepSize");
        var txtStopEa = FindByName(toolDoc, "TxtJobStopEa");

        Assert(productChip != null, "Thiếu ProductCodeInputChip");
        Assert(stopChip != null && txtStop != null, "Thiếu StopPointInputChip hoặc TxtJobStopPoint");
        Assert(stepChip != null && txtStep != null, "Thiếu StepSizeInputChip hoặc TxtJobStepSize");
        Assert(stopEaChip != null && txtStopEa != null, "Thiếu StopEaInputChip hoặc TxtJobStopEa");
        Assert(plcChipsPanel != null, "Thiếu PlcMachineStateChipsPanel");
        Assert(txtStop!.Ancestors().Contains(stopChip), "TxtJobStopPoint phải nằm trong StopPointInputChip");
        Assert(txtStep!.Ancestors().Contains(stepChip), "TxtJobStepSize phải nằm trong StepSizeInputChip");
        Assert(txtStopEa!.Ancestors().Contains(stopEaChip), "TxtJobStopEa phải nằm trong StopEaInputChip");

        var parent = productChip!.Parent!;
        Assert(stopChip!.Parent == parent && stepChip!.Parent == parent && stopEaChip!.Parent == parent && plcChipsPanel!.Parent == parent,
            "Mã SP, Điểm dừng, Bước nhảy, Stop EA và cụm chip PLC phải cùng nằm trực tiếp trong DockPanel Row 1");

        var children = parent.Elements().ToList();
        int idxProduct = children.IndexOf(productChip!);
        int idxStop = children.IndexOf(stopChip!);
        int idxStep = children.IndexOf(stepChip!);
        int idxStopEa = children.IndexOf(stopEaChip!);
        int idxPlc = children.IndexOf(plcChipsPanel!);

        Assert(idxProduct >= 0 && idxStop == idxProduct + 1 && idxStep == idxStop + 1 && idxStopEa == idxStep + 1 && idxPlc == idxStopEa + 1,
            $"Thứ tự các phần tử phải là Mã SP ({idxProduct}) -> Điểm dừng ({idxStop}) -> Bước nhảy ({idxStep}) -> Stop EA ({idxStopEa}) -> Chip PLC ({idxPlc})");

        var plcDoc = XDocument.Load(plcWindowXamlPath);
        Assert(FindByName(plcDoc, "CmbHandshakeStopPointAddress") != null, "Thiếu CmbHandshakeStopPointAddress trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "CmbHandshakeStepSizeAddress") != null, "Thiếu CmbHandshakeStepSizeAddress trong PlcManagerWindow.xaml");

        string plcRaw = File.ReadAllText(plcWindowXamlPath);
        Assert(!plcRaw.Contains("Handshake.TargetStopStationIndex"), "PlcManagerWindow.xaml không được còn ô Handshake.TargetStopStationIndex");
        Assert(!plcRaw.Contains("Handshake.QueueRegisterStart"), "PlcManagerWindow.xaml không được còn ô Handshake.QueueRegisterStart");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_Defaults_CopyFrom_And_HasConfiguredTagsCompatibility()
    {
        Console.Write("--- [2/5] Kiểm tra mặc định 8 / 1, D500 / D501, CopyFrom và HasConfiguredTags... ");

        var vcfg = new VisionConfig();
        Assert(vcfg.StopPoint == 8, $"Mặc định VisionConfig.StopPoint phải là 8, nhận {vcfg.StopPoint}");
        Assert(vcfg.StepSize == 1, $"Mặc định VisionConfig.StepSize phải là 1, nhận {vcfg.StepSize}");

        var hcfg = new IndustrialHandshakeConfig();
        Assert(hcfg.StopPointAddress == "D500", $"Mặc định StopPointAddress phải là D500, nhận '{hcfg.StopPointAddress}'");
        Assert(hcfg.StepSizeAddress == "D501", $"Mặc định StepSizeAddress phải là D501, nhận '{hcfg.StepSizeAddress}'");

        hcfg.StopPointAddress = "D610";
        hcfg.StepSizeAddress = "D611";
        var copy = new IndustrialHandshakeConfig();
        copy.CopyFrom(hcfg);
        Assert(copy.StopPointAddress == "D610" && copy.StepSizeAddress == "D611", "CopyFrom phải sao chép StopPointAddress & StepSizeAddress");

        copy.ApplyFx5uDefaults("PLC_FX5U");
        Assert(copy.StopPointAddress == "D500" && copy.StepSizeAddress == "D501", "ApplyFx5uDefaults phải khôi phục D500 / D501");

        copy.StopPointAddress = "D700";
        copy.StepSizeAddress = "D701";
        copy.ApplyStandardIoDefaults("PLC_IO");
        Assert(copy.StopPointAddress == "D500" && copy.StepSizeAddress == "D501", "ApplyStandardIoDefaults phải khôi phục D500 / D501");

        // Bảo toàn Safe Guard: xóa trắng các tag I/O chính thì HasConfiguredTags() phải vẫn trả về false dù còn D500/D501
        copy.ReadyTagName = "";
        copy.BusyTagName = "";
        copy.DoneTagName = "";
        copy.PassTagName = "";
        copy.NgTagName = "";
        copy.PlcAckTagName = "";
        copy.ResetQueueTagName = "";
        copy.PlcRunTagName = "";
        copy.PlcIdleTagName = "";
        copy.PlcStopTagName = "";
        copy.PlcErrorTagName = "";
        Assert(!copy.HasConfiguredTags(), "HasConfiguredTags() phải trả về false khi các tag I/O chính rỗng");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_JobPersistence_SaveLoadPerJob_And_BackwardCompatibility()
    {
        Console.Write("--- [3/5] Kiểm tra lưu/nạp Điểm dừng & Bước nhảy riêng theo từng Job + tương thích job cũ... ");

        string rootDir = Path.Combine(Path.GetTempPath(), $"VisionJobParamsTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);
        string jobAPath = Path.Combine(rootDir, "JobA.job");
        string jobBPath = Path.Combine(rootDir, "JobB.job");
        string legacyJobPath = Path.Combine(rootDir, "LegacyJob.job");
        string tempWorkA = Path.Combine(rootDir, "workA");
        string tempWorkB = Path.Combine(rootDir, "workB");
        string tempWorkLegacy = Path.Combine(rootDir, "workLegacy");
        Directory.CreateDirectory(tempWorkA);
        Directory.CreateDirectory(tempWorkB);
        Directory.CreateDirectory(tempWorkLegacy);

        var loadedDirs = new List<string> { tempWorkA, tempWorkB, tempWorkLegacy };

        try
        {
            var jobService = new JobService();

            var cfgA = new VisionConfig { ProductCode = "SP_A", StopPoint = 12, StepSize = 3 };
            var cfgB = new VisionConfig { ProductCode = "SP_B", StopPoint = 25, StepSize = 5 };
            jobService.SaveJob(cfgA, tempWorkA, jobAPath);
            jobService.SaveJob(cfgB, tempWorkB, jobBPath);

            // Tạo file job cũ không chứa trường stopPoint / stepSize trong config.json
            File.WriteAllText(Path.Combine(tempWorkLegacy, "config.json"),
                "{\"productCode\":\"SP_OLD\",\"productName\":\"Old Job\",\"toolGraph\":{\"nodes\":[],\"edges\":[]}}");
            System.IO.Compression.ZipFile.CreateFromDirectory(tempWorkLegacy, legacyJobPath);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_jobService", jobService);
            Assert(vm.JobStopPoint == 8 && vm.JobStepSize == 1, "Mặc định ToolEditorViewModel phải là 8 và 1");

            vm.LoadJobFromFile(jobAPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) loadedDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.ProductCode == "SP_A", $"JobA ProductCode phải là SP_A, nhận '{vm.ProductCode}'");
            Assert(vm.JobStopPoint == 12 && vm.JobStepSize == 3,
                $"JobA phải nạp StopPoint=12, StepSize=3, thực tế {vm.JobStopPoint}/{vm.JobStepSize}");
            Assert(!vm.IsDirty, "Ngay sau LoadJobFromFile không được đánh dấu IsDirty");

            vm.LoadJobFromFile(jobBPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) loadedDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.ProductCode == "SP_B", $"JobB ProductCode phải là SP_B, nhận '{vm.ProductCode}'");
            Assert(vm.JobStopPoint == 25 && vm.JobStepSize == 5,
                $"JobB phải nạp StopPoint=25, StepSize=5, thực tế {vm.JobStopPoint}/{vm.JobStepSize}");

            // Chỉnh sửa trực tiếp trên VM rồi lưu lại JobB
            vm.JobStopPoint = 18;
            vm.JobStepSize = 4;
            Assert(vm.IsDirty, "Đổi JobStopPoint/JobStepSize phải đánh dấu IsDirty");
            vm.SaveJob();
            Assert(!vm.IsDirty, "Sau SaveJob phải xóa IsDirty");

            var reloadedB = jobService.LoadJob(jobBPath, out var reloadDirB);
            loadedDirs.Add(reloadDirB);
            Assert(reloadedB.StopPoint == 18 && reloadedB.StepSize == 4,
                $"JobB sau SaveJob phải giữ StopPoint=18, StepSize=4, thực tế {reloadedB.StopPoint}/{reloadedB.StepSize}");

            // Nạp job cũ không có 2 trường mới -> mặc định 8 và 1
            vm.LoadJobFromFile(legacyJobPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) loadedDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.JobStopPoint == 8 && vm.JobStepSize == 1,
                $"Job cũ thiếu trường phải về mặc định 8/1, thực tế {vm.JobStopPoint}/{vm.JobStepSize}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            foreach (var d in loadedDirs.Distinct())
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            }
            try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
        }
    }

    private static void Test_04_ContinuousStart_SendsOnce_Int16_BeforeReady_And_RunOnceDoesNotSend()
    {
        Console.Write("--- [4/5] Kiểm tra Chạy liên tục gửi 1 lần Int16 trước Ready, RunOnce/Loop không gửi... ");

        string tempCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcManager = new PlcManagerService(tempCfg);
            var plc = new PlcModel
            {
                Id = "PLC1",
                Name = "PLC1",
                DriverType = PlcDriverType.Mitsubishi,
                IPAddress = "127.0.0.1",
                Port = 5007,
                Enabled = true,
                State = PlcConnectionState.Connected
            };
            plcManager.LoadConfig(new[] { plc }, Array.Empty<PlcTag>());
            var driver = (MitsubishiDriver)plcManager.GetDriver("PLC1")!;
            driver.ForceSimulationMode = true;

            plcManager.IndustrialConfig.Handshake.ApplyFx5uDefaults("PLC1");
            plcManager.IndustrialConfig.Handshake.IsEnabled = true;

            var sm = new IndustrialHandshakeStateMachine(plcManager, "PLC1");
            sm.ApplyConfig(plcManager.IndustrialConfig.Handshake);

            var events = new List<(string Tag, object? Value)>();
            plcManager.OnTagChanged += (_, e) =>
            {
                lock (events) events.Add((e.TagName, e.NewValue));
            };

            var vm = new ToolEditorViewModel();
            var inspectionService = new InspectionService(
                new ImagePreprocessor(),
                new PatternMatcher(),
                new DistanceCalculator(),
                new LineDetector(),
                new DefectDetector());
            InjectField(vm, "_inspectionService", inspectionService);
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            vm.SharedImageContext.SetImage(new Mat(32, 32, MatType.CV_8UC3, Scalar.All(100)));

            var cfg = new VisionConfig
            {
                ProductCode = "JOB_RUN_TEST",
                StopPoint = 14,
                StepSize = 3,
                ToolGraph = new ToolGraph
                {
                    Nodes = { new ToolGraphNode { Id = "1", Type = "ImageSource", RefName = "CAM1" } }
                }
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

            // A) Bấm Chạy 1 lần -> KHÔNG được gửi D500 / D501
            vm.RunFlowCommand.Execute(null);
            lock (events)
            {
                Assert(!events.Any(x => x.Tag == "D500" || x.Tag == "D501"),
                    "Chạy 1 lần (RunOnce) không được phép ghi D500/D501 xuống PLC");
            }

            // B) Bắt đầu Chạy liên tục -> phải gửi đúng 1 lần D500=14 (short) và D501=3 (short) trước Ready (M101)
            var startMethod = typeof(ToolEditorViewModel).GetMethod(
                "StartContinuousCameraFlow",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy method StartContinuousCameraFlow");

            var startTask = (Task)startMethod.Invoke(vm, new object[] { cfg.ImageSources[0] })!;
            startTask.GetAwaiter().GetResult();

            lock (events)
            {
                var d500Writes = events.Where(x => x.Tag == "D500" && x.Value is short s && s == 14).ToList();
                var d501Writes = events.Where(x => x.Tag == "D501" && x.Value is short s && s == 3).ToList();
                Assert(d500Writes.Count == 1, $"D500=14 phải được ghi đúng 1 lần khi bắt đầu, thực tế {d500Writes.Count} (all D500: {string.Join(", ", events.Where(x => x.Tag == "D500").Select(x => x.Value))})");
                Assert(d501Writes.Count == 1, $"D501=3 phải được ghi đúng 1 lần khi bắt đầu, thực tế {d501Writes.Count} (all D501: {string.Join(", ", events.Where(x => x.Tag == "D501").Select(x => x.Value))})");

                int idxD500 = events.FindIndex(x => x.Tag == "D500" && x.Value is short s && s == 14);
                int idxD501 = events.FindIndex(x => x.Tag == "D501" && x.Value is short s && s == 3);
                int idxReady = events.FindIndex(x => x.Tag == "M101" && x.Value is bool b && b);
                Assert(idxReady > idxD500 && idxReady > idxD501,
                    $"D500 ({idxD500}) & D501 ({idxD501}) phải được ghi trước khi bật VisionReady M101 ({idxReady})");
            }

            // Kiểm tra giá trị thực tế trong PLC simulation memory (đảm bảo ghi D500 không ghi đè sang D501)
            var readD500 = plcManager.ReadTagValueAsync("PLC1", "D500").GetAwaiter().GetResult();
            var readD501 = plcManager.ReadTagValueAsync("PLC1", "D501").GetAwaiter().GetResult();
            Assert(Convert.ToInt32(readD500) == 14 && Convert.ToInt32(readD501) == 3,
                $"Đọc lại từ PLC phải giữ nguyên D500=14, D501=3; thực tế {readD500}/{readD501}");

            // C) Xử lý 1 con hàng trong vòng lặp chạy liên tục -> KHÔNG được gửi lại D500 / D501
            lock (events) events.Clear();
            var processMethod = typeof(ToolEditorViewModel).GetMethod(
                "ProcessContinuousFrameAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Không tìm thấy ProcessContinuousFrameAsync");

            using (var mat = new Mat(32, 32, MatType.CV_8UC3, Scalar.All(100)))
            {
                var env = new ContinuousFrameEnvelope { Frame = mat, Metadata = new FrameMetadata { FrameIndex = 1 } };
                ((Task)processMethod.Invoke(vm, new object[] { env, "CAM1", CancellationToken.None })!).GetAwaiter().GetResult();
            }

            lock (events)
            {
                Assert(!events.Any(x => x.Tag == "D500" || x.Tag == "D501"),
                    "Xử lý từng con hàng trong vòng lặp liên tục không được phép gửi lại D500/D501");
            }

            // Dừng chạy liên tục
            var stopMethod = typeof(ToolEditorViewModel).GetMethod("StopContinuousFlow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            stopMethod.Invoke(vm, null);

            // D) Đổi sang địa chỉ tùy chỉnh D600 / D602 và giá trị mới trên Job
            lock (events) events.Clear();
            plcManager.IndustrialConfig.Handshake.StopPointAddress = "D600";
            plcManager.IndustrialConfig.Handshake.StepSizeAddress = "D602";
            vm.JobStopPoint = 22;
            vm.JobStepSize = 2;

            bool sentCustom = vm.SendJobRunParametersToPlcAsync().GetAwaiter().GetResult();
            Assert(sentCustom, "SendJobRunParametersToPlcAsync với D600/D602 phải trả true");
            lock (events)
            {
                Assert(events.Any(x => x.Tag == "D600" && x.Value is short s && s == 22), "Phải ghi D600 = 22");
                Assert(events.Any(x => x.Tag == "D602" && x.Value is short s && s == 2), "Phải ghi D602 = 2");
            }

            // E) Nếu để trống cả 2 địa chỉ -> không ghi & trả về false
            plcManager.IndustrialConfig.Handshake.StopPointAddress = "";
            plcManager.IndustrialConfig.Handshake.StepSizeAddress = "";
            bool sentEmpty = vm.SendJobRunParametersToPlcAsync().GetAwaiter().GetResult();
            Assert(!sentEmpty, "Khi cả 2 địa chỉ để trống phải trả về false");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
            try { File.Delete(tempCfg + ".backup"); } catch { }
        }
    }

    private static void Test_05_EnsureIndustrialTagsRegistered_And_AvailableTagNames()
    {
        Console.Write("--- [5/5] Kiểm tra EnsureIndustrialTagsRegistered & AvailableTagNames chứa D500, D501 (Int16)... ");

        string tempCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcService = new PlcManagerService(tempCfg);
            plcService.Plcs.Add(new PlcModel { Id = "PLC1", Name = "PLC1", DriverType = PlcDriverType.Mitsubishi, Enabled = true });
            plcService.IndustrialConfig.Handshake.ApplyFx5uDefaults("PLC1");
            plcService.Tags.Clear();

            plcService.EnsureIndustrialTagsRegistered();

            var tagD500 = plcService.Tags.FirstOrDefault(t => string.Equals(t.Address, "D500", StringComparison.OrdinalIgnoreCase));
            var tagD501 = plcService.Tags.FirstOrDefault(t => string.Equals(t.Address, "D501", StringComparison.OrdinalIgnoreCase));

            Assert(tagD500 != null && tagD500.DataType == PlcDataType.Int16, "EnsureIndustrialTagsRegistered phải đăng ký D500 kiểu Int16");
            Assert(tagD501 != null && tagD501.DataType == PlcDataType.Int16, "EnsureIndustrialTagsRegistered phải đăng ký D501 kiểu Int16");

            var vm = new PlcManagerViewModel(plcService);
            Assert(vm.AvailableTagNames.Contains("D500"), "AvailableTagNames phải chứa D500");
            Assert(vm.AvailableTagNames.Contains("D501"), "AvailableTagNames phải chứa D501");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
            try { File.Delete(tempCfg + ".backup"); } catch { }
        }
    }

    private static void Test_06_ContinuousStartAndResetQueueUiOrPlc_SelectsJobStopPointSlot()
    {
        Console.Write("--- [6/6] Khi chạy liên tục / Reset Queue (UI & PLC) phải tự chọn preview về nấc Điểm dừng của Job... ");

        var vm = new ToolEditorViewModel();
        vm.JobStopPoint = 10;

        // 1. Khi bắt đầu chạy liên tục -> tự chuyển preview về nấc #10 (index 9)
        vm.IsRunningFolderFlow = true;
        Assert(vm.SelectedRecentSlotIndex == 9,
            $"Khi bắt đầu chạy liên tục với Điểm dừng=10, SelectedRecentSlotIndex phải là 9 (nấc #10), thực tế {vm.SelectedRecentSlotIndex}");
        Assert(vm.RecentSlotPreviewTitleText.Contains("Nấc #10"),
            $"Tiêu đề preview phải hiển thị Nấc #10, thực tế '{vm.RecentSlotPreviewTitleText}'");
        Assert(!ReferenceEquals(vm.RecentPartSlot9Border, ToolEditorViewModel.EmptySlotBorder)
               && ReferenceEquals(vm.RecentPartSlot0Border, ToolEditorViewModel.EmptySlotBorder),
            "Border của nấc #10 (index 9) phải được highlight");

        // 2. Đẩy thử dữ liệu, bấm chọn nấc #1 + ghim, sau đó Reset Queue từ UI -> phải bỏ ghim và quay lại nấc #10
        using (var okMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 200, 0)))
        using (var ngMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 0, 255)))
        {
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        }
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(vm.SelectedRecentSlotIndex == 0 && vm.IsPinnedRecentSlot, "Phải đang chọn & ghim nấc #1 trước khi Reset");

        vm.ExecuteResetSessionAndQueueCoreAsync().GetAwaiter().GetResult();
        Assert(!vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == -1, "Reset Queue UI phải hủy ghim");
        Assert(vm.RecentPartsTotalCount == 0, "Reset Queue UI phải xóa sạch hàng đợi");
        Assert(vm.SelectedRecentSlotIndex == 9 && vm.RecentSlotPreviewTitleText.Contains("Nấc #10"),
            $"Sau Reset Queue UI, preview phải tự chuyển về Nấc #10 (index 9), thực tế idx={vm.SelectedRecentSlotIndex}");

        // 3. Chọn sang nấc #3 (index 2), kích tín hiệu Reset Queue từ PLC (M106) -> phải tự chuyển về nấc #10
        using (var okMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 200, 0)))
        {
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        }
        vm.SelectRecentPartSlotCommand.Execute("2");
        Assert(vm.SelectedRecentSlotIndex == 2, "Phải đang chọn nấc #3 trước khi PLC Reset");

        vm.HandshakeStateMachine.ResetQueueTagName = "M106";
        vm.HandshakeStateMachine.ResetQueueSignalType = PlcInputSignalType.RisingEdge;
        vm.HandshakeStateMachine.ResetQueueDurationMs = 20;
        vm.HandshakeStateMachine.HandleResetQueueTagSample("M106", false, DateTime.UtcNow.AddSeconds(-1));
        vm.HandshakeStateMachine.HandleResetQueueTagSample("M106", true, DateTime.UtcNow);

        Assert(vm.RecentPartsTotalCount == 0, "Reset Queue từ PLC phải xóa sạch hàng đợi");
        Assert(vm.SelectedRecentSlotIndex == 9 && vm.RecentSlotPreviewTitleText.Contains("Nấc #10"),
            $"Sau Reset Queue từ PLC, preview phải tự chuyển về Nấc #10 (index 9), thực tế idx={vm.SelectedRecentSlotIndex}");
        Assert(vm.StatusBarText.Contains("#10"),
            $"StatusBarText khi Reset từ PLC lúc chạy liên tục phải thông báo #10, thực tế '{vm.StatusBarText}'");

        // 4. Kiểm tra biên clamp (>20 -> #20, <=0 -> -1) và Reset khi KHÔNG chạy liên tục
        vm.JobStopPoint = 25;
        vm.ResetQueueAndCounters();
        Assert(vm.SelectedRecentSlotIndex == 19, $"Điểm dừng 25 phải clamp về nấc #20 (index 19), thực tế {vm.SelectedRecentSlotIndex}");

        vm.IsRunningFolderFlow = false;
        vm.SelectRecentPartSlotCommand.Execute("1");
        vm.ResetQueueAndCounters();
        Assert(vm.SelectedRecentSlotIndex == -1, $"Khi không chạy liên tục, Reset phải trả về -1, thực tế {vm.SelectedRecentSlotIndex}");

        vm.JobStopPoint = 0;
        Assert(vm.GetJobStopPointSlotIndex() == -1, "Điểm dừng = 0 phải trả về GetJobStopPointSlotIndex = -1");

        Console.WriteLine("PASSED");
    }
}
