using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.ViewModels.PLC;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử tự động cho tính năng Stop EA (Task 503):
///  1. XAML layout (StopEaInputChip/TxtJobStopEa sau StepSizeInputChip, popup StopEaReachedPopupOverlay, card trong PlcManagerWindow).
///  2. Mặc định VisionConfig.StopEa=0, IndustrialHandshakeConfig (EnableStopEa=false, tag="", duration=200), CopyFrom, JSON, tag đăng ký.
///  3. Lưu/nạp StopEa riêng từng Job (gồm > 32767) &amp; tương thích ngược job cũ không có stopEa -> không dừng máy.
///  4. Bật/tắt EnableStopEa trong Bắt tay 24/7.
///  5. End-to-End: đạt Stop EA -> popup "Cuộn đã đủ hàng" + xung đủ hàng M107 [true->false], không lặp khi OK tiếp, bấm OK -> tắt popup + reset + xung Reset Queue M106 [true->false] không echo, cuộn mới kích hoạt lại bình thường.
///  6. Trường hợp biên: PLC offline / tag rỗng vẫn hiện popup không exception; Reset Queue từ PLC chủ động tắt popup &amp; mở chốt chu kỳ mới.
/// </summary>
public static class StopEaTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("📦 RUNNING STOP EA TESTS (TASK 503)");
        Console.WriteLine("=========================================================");

        Test_01_XamlLayout_StopEaChip_Popup_And_HandshakeCard();
        Test_02_Defaults_CopyFrom_Json_And_TagRegistration();
        Test_03_JobPersistence_LargeValue_And_LegacyBackwardCompatibility();
        Test_04_EnableStopEaToggle_GatesPopupAndPulse();
        Test_05_EndToEnd_Pulse_Popup_ConfirmResetQueue_And_SecondRollAsync().GetAwaiter().GetResult();
        Test_06_EdgeCases_Offline_EmptyTag_And_PlcResetClearsPopupAsync().GetAwaiter().GetResult();

        Console.WriteLine("✅ ALL STOP EA TESTS PASSED (6/6)!");
        Console.WriteLine("=========================================================\n");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"[ASSERTION FAILED] {message}");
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
        while (type != null && field == null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            type = type.BaseType;
        }
        if (field == null) throw new MissingFieldException($"Field '{fieldName}' không tồn tại trên {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static XElement? FindByName(XDocument doc, string name)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var el in doc.Descendants())
        {
            if (el.Attribute(x + "Name")?.Value == name) return el;
        }
        return null;
    }

    private static void Test_01_XamlLayout_StopEaChip_Popup_And_HandshakeCard()
    {
        Console.Write("--- [1/6] Kiểm tra XAML ToolEditorView (StopEaInputChip & Popup) và PlcManagerWindow... ");
        string root = FindRepoRoot();
        var toolDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml"));
        var plcDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "PLC", "PlcManagerWindow.xaml"));

        var stepChip = FindByName(toolDoc, "StepSizeInputChip");
        var stopEaChip = FindByName(toolDoc, "StopEaInputChip");
        var txtStopEa = FindByName(toolDoc, "TxtJobStopEa");
        var plcChips = FindByName(toolDoc, "PlcMachineStateChipsPanel");

        Assert(stepChip != null && stopEaChip != null && txtStopEa != null && plcChips != null,
            "Thiếu StepSizeInputChip / StopEaInputChip / TxtJobStopEa / PlcMachineStateChipsPanel");
        Assert(txtStopEa!.Ancestors().Contains(stopEaChip), "TxtJobStopEa phải nằm trong StopEaInputChip");

        var siblings = stepChip!.Parent!.Elements().ToList();
        int idxStep = siblings.IndexOf(stepChip);
        int idxStopEa = siblings.IndexOf(stopEaChip!);
        int idxPlc = siblings.IndexOf(plcChips!);
        Assert(idxStopEa == idxStep + 1 && idxPlc == idxStopEa + 1,
            $"StopEaInputChip phải nằm ngay sau StepSizeInputChip và trước PlcMachineStateChipsPanel ({idxStep} -> {idxStopEa} -> {idxPlc})");

        var popup = FindByName(toolDoc, "StopEaReachedPopupOverlay");
        var popupMsg = FindByName(toolDoc, "TxtStopEaPopupMessage");
        var popupOk = FindByName(toolDoc, "BtnStopEaPopupOk");
        Assert(popup != null && popupMsg != null && popupOk != null,
            "Thiếu StopEaReachedPopupOverlay / TxtStopEaPopupMessage / BtnStopEaPopupOk");
        Assert(popupMsg!.Ancestors().Contains(popup) && popupOk!.Ancestors().Contains(popup),
            "TxtStopEaPopupMessage và BtnStopEaPopupOk phải nằm trong StopEaReachedPopupOverlay");

        Assert(FindByName(plcDoc, "ChkHandshakeEnableStopEa") != null, "Thiếu ChkHandshakeEnableStopEa trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "CmbHandshakeStopEaPulseTag") != null, "Thiếu CmbHandshakeStopEaPulseTag trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "TxtHandshakeStopEaPulseDurationMs") != null, "Thiếu TxtHandshakeStopEaPulseDurationMs trong PlcManagerWindow.xaml");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_Defaults_CopyFrom_Json_And_TagRegistration()
    {
        Console.Write("--- [2/6] Kiểm tra mặc định, CopyFrom, JSON round-trip, đăng ký tag & AvailableTagNames... ");
        var vcfg = new VisionConfig();
        Assert(vcfg.StopEa == 0 && VisionConfig.DefaultStopEa == 0, "Mặc định VisionConfig.StopEa phải là 0");

        var hcfg = new IndustrialHandshakeConfig();
        Assert(!hcfg.EnableStopEa, "Mặc định EnableStopEa phải là false");
        Assert(hcfg.StopEaPulseTagName == "", $"Mặc định StopEaPulseTagName phải rỗng, nhận '{hcfg.StopEaPulseTagName}'");
        Assert(hcfg.StopEaPulseDurationMs == 200, $"Mặc định StopEaPulseDurationMs phải là 200, nhận {hcfg.StopEaPulseDurationMs}");

        hcfg.EnableStopEa = true;
        hcfg.StopEaPulseTagName = "M107";
        hcfg.StopEaPulseDurationMs = 350;

        var copy = new IndustrialHandshakeConfig();
        copy.CopyFrom(hcfg);
        Assert(copy.EnableStopEa && copy.StopEaPulseTagName == "M107" && copy.StopEaPulseDurationMs == 350,
            "CopyFrom phải sao chép đủ EnableStopEa, StopEaPulseTagName, StopEaPulseDurationMs");

        string json = JsonSerializer.Serialize(hcfg);
        var restored = JsonSerializer.Deserialize<IndustrialHandshakeConfig>(json)!;
        Assert(restored.EnableStopEa && restored.StopEaPulseTagName == "M107" && restored.StopEaPulseDurationMs == 350,
            "JSON round-trip của IndustrialHandshakeConfig phải bảo toàn Stop EA");

        // Kiểm tra EnsureIndustrialTagsRegistered và AvailableTagNames
        string tempCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcService = new PlcManagerService(tempCfg);
            plcService.Plcs.Add(new PlcModel { Id = "PLC1", Name = "PLC1", DriverType = PlcDriverType.Mitsubishi, Enabled = true });
            plcService.IndustrialConfig.Handshake.ApplyFx5uDefaults("PLC1");
            plcService.IndustrialConfig.Handshake.EnableStopEa = true;
            plcService.IndustrialConfig.Handshake.StopEaPulseTagName = "Y6_RollFull";
            plcService.Tags.Clear();

            plcService.EnsureIndustrialTagsRegistered();
            var regTag = plcService.Tags.FirstOrDefault(t => string.Equals(t.Address, "Y6_RollFull", StringComparison.OrdinalIgnoreCase));
            Assert(regTag != null && regTag.DataType == PlcDataType.Bool,
                "EnsureIndustrialTagsRegistered phải đăng ký StopEaPulseTagName dạng Bool");

            var plcVm = new PlcManagerViewModel(plcService);
            Assert(plcVm.AvailableTagNames.Contains("M107"), "AvailableTagNames phải chứa M107");
            Assert(plcVm.AvailableTagNames.Contains("Y6_RollFull"), "AvailableTagNames phải chứa Y6_RollFull");
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
            try { File.Delete(tempCfg + ".backup"); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_03_JobPersistence_LargeValue_And_LegacyBackwardCompatibility()
    {
        Console.Write("--- [3/6] Kiểm tra lưu/nạp StopEa riêng theo từng Job (>32767) & tương thích job cũ... ");
        string rootDir = Path.Combine(Path.GetTempPath(), $"VisionStopEaTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);
        string jobAPath = Path.Combine(rootDir, "JobA.job");
        string jobBPath = Path.Combine(rootDir, "JobB.job");
        string legacyPath = Path.Combine(rootDir, "Legacy.job");
        string workA = Path.Combine(rootDir, "workA");
        string workB = Path.Combine(rootDir, "workB");
        string workLegacy = Path.Combine(rootDir, "workLegacy");
        Directory.CreateDirectory(workA);
        Directory.CreateDirectory(workB);
        Directory.CreateDirectory(workLegacy);
        var cleanupDirs = new List<string> { workA, workB, workLegacy };

        string tempPlcCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            var jobService = new JobService();
            jobService.SaveJob(new VisionConfig { ProductCode = "A", StopEa = 50000 }, workA, jobAPath);
            jobService.SaveJob(new VisionConfig { ProductCode = "B", StopEa = 120 }, workB, jobBPath);

            // Job cũ không có trường stopEa trong JSON
            File.WriteAllText(Path.Combine(workLegacy, "config.json"),
                "{\"productCode\":\"OLD\",\"productName\":\"Legacy\",\"stopPoint\":8,\"stepSize\":1,\"toolGraph\":{\"nodes\":[],\"edges\":[]}}");
            ZipFile.CreateFromDirectory(workLegacy, legacyPath);

            using var plcManager = new PlcManagerService(tempPlcCfg);
            var plc = new PlcModel { Id = "PLC1", Name = "PLC1", DriverType = PlcDriverType.Mitsubishi, Enabled = true, State = PlcConnectionState.Connected };
            plcManager.LoadConfig(new[] { plc }, Array.Empty<PlcTag>());
            ((MitsubishiDriver)plcManager.GetDriver("PLC1")!).ForceSimulationMode = true;
            using var sm = new IndustrialHandshakeStateMachine(plcManager, "PLC1")
            {
                IsEnabled = true,
                EnableStopEa = true,
                StopEaPulseTagName = "M107",
                StopEaPulseDurationMs = 40
            };
            int m107Count = 0;
            plcManager.OnTagChanged += (_, e) => { if (e.TagName == "M107") m107Count++; };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_jobService", jobService);
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);

            vm.LoadJobFromFile(jobAPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) cleanupDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.JobStopEa == 50000, $"JobA phải giữ nguyên StopEa=50000 (không bị clamp short.MaxValue), thực tế {vm.JobStopEa}");

            vm.LoadJobFromFile(jobBPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) cleanupDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.JobStopEa == 120, $"JobB phải nạp StopEa=120, thực tế {vm.JobStopEa}");

            vm.JobStopEa = 60000;
            Assert(vm.IsDirty, "Đổi JobStopEa phải đánh dấu IsDirty");
            vm.SaveJob();
            var reloadedB = jobService.LoadJob(jobBPath, out var reloadDirB);
            cleanupDirs.Add(reloadDirB);
            Assert(reloadedB.StopEa == 60000, $"JobB sau SaveJob phải lưu StopEa=60000, thực tế {reloadedB.StopEa}");

            // Nạp job cũ không có stopEa -> phải là 0 và không bao giờ kích hoạt dừng máy
            vm.LoadJobFromFile(legacyPath, autoRun: false);
            if (!string.IsNullOrWhiteSpace(vm.CurrentTempWorkingDir)) cleanupDirs.Add(vm.CurrentTempWorkingDir);
            Assert(vm.JobStopEa == 0, $"Job cũ thiếu stopEa phải mặc định 0, thực tế {vm.JobStopEa}");

            var okRes = new InspectionResult { Pass = true };
            for (int i = 0; i < 10; i++)
            {
                vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            }
            Assert(!vm.IsStopEaPopupVisible, "Job cũ (StopEa=0) tuyệt đối không được hiện popup");
            Assert(m107Count == 0, $"Job cũ (StopEa=0) tuyệt đối không được phát xung M107, thực tế {m107Count}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            foreach (var d in cleanupDirs.Distinct())
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            }
            try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            try { File.Delete(tempPlcCfg); } catch { }
            try { File.Delete(tempPlcCfg + ".backup"); } catch { }
        }
    }

    private static void Test_04_EnableStopEaToggle_GatesPopupAndPulse()
    {
        Console.Write("--- [4/6] Kiểm tra công tắc bật/tắt EnableStopEa trong Bắt tay 24/7... ");
        string tempPlcCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcManager = new PlcManagerService(tempPlcCfg);
            var plc = new PlcModel { Id = "PLC1", Name = "PLC1", DriverType = PlcDriverType.Mitsubishi, Enabled = true, State = PlcConnectionState.Connected };
            plcManager.LoadConfig(new[] { plc }, Array.Empty<PlcTag>());
            ((MitsubishiDriver)plcManager.GetDriver("PLC1")!).ForceSimulationMode = true;
            using var sm = new IndustrialHandshakeStateMachine(plcManager, "PLC1")
            {
                IsEnabled = true,
                EnableStopEa = false,
                StopEaPulseTagName = "M107",
                StopEaPulseDurationMs = 30
            };
            int m107Count = 0;
            plcManager.OnTagChanged += (_, e) => { if (e.TagName == "M107") m107Count++; };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            vm.JobStopEa = 3;

            var okRes = new InspectionResult { Pass = true };
            for (int i = 0; i < 5; i++) vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(!vm.IsStopEaPopupVisible && m107Count == 0, "Khi EnableStopEa=false không được hiện popup hoặc phát xung M107");

            // Bật EnableStopEa -> reset và chạy lại đến OK thứ 3 phải kích hoạt đúng lúc
            vm.ResetQueueAndCounters();
            sm.EnableStopEa = true;
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(!vm.IsStopEaPopupVisible, "OK #2 chưa được hiện popup khi StopEa=3");
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(vm.IsStopEaPopupVisible, "OK #3 phải hiện popup khi EnableStopEa=true và StopEa=3");
            if (vm.LastStopEaPulseTask != null) vm.LastStopEaPulseTask.GetAwaiter().GetResult();
            Assert(m107Count >= 1, "OK #3 phải phát xung M107 xuống PLC");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempPlcCfg); } catch { }
            try { File.Delete(tempPlcCfg + ".backup"); } catch { }
        }
    }

    private static async Task Test_05_EndToEnd_Pulse_Popup_ConfirmResetQueue_And_SecondRollAsync()
    {
        Console.Write("--- [5/6] Kiểm tra End-to-End: xung M107, popup 'Cuộn đã đủ hàng', bấm OK gửi M106, cuộn 2... ");
        string tempPlcCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcManager = new PlcManagerService(tempPlcCfg);
            const string plcId = "PLC_EA";
            var plc = new PlcModel
            {
                Id = plcId,
                Name = plcId,
                DriverType = PlcDriverType.Mitsubishi,
                IPAddress = "127.0.0.1",
                Port = 5009,
                Enabled = true,
                State = PlcConnectionState.Connected
            };
            var tags = new[]
            {
                new PlcTag { Id = "T1", PlcId = plcId, Name = "M106", Address = "M106", DataType = PlcDataType.Bool },
                new PlcTag { Id = "T2", PlcId = plcId, Name = "M107", Address = "M107", DataType = PlcDataType.Bool }
            };
            plcManager.LoadConfig(new[] { plc }, tags);
            ((MitsubishiDriver)plcManager.GetDriver(plcId)!).ForceSimulationMode = true;

            using var sm = new IndustrialHandshakeStateMachine(plcManager, plcId)
            {
                PlcId = plcId,
                IsEnabled = true,
                EnableStopEa = true,
                StopEaPulseTagName = "M107",
                StopEaPulseDurationMs = 40,
                ResetQueueTagName = "M106",
                ResetQueueSignalType = PlcInputSignalType.RisingEdge,
                ResetQueueDurationMs = 40,
                PulseDurationMs = 20
            };

            var m107Events = new List<bool>();
            var m106Events = new List<bool>();
            plcManager.OnTagChanged += (_, e) =>
            {
                if (!string.Equals(e.PlcId, plcId, StringComparison.OrdinalIgnoreCase)) return;
                if (e.TagName == "M107" && e.NewValue is bool b7) lock (m107Events) m107Events.Add(b7);
                if (e.TagName == "M106" && e.NewValue is bool b6) lock (m106Events) m106Events.Add(b6);
            };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            int plcResetEchoCount = 0;
            sm.OnResetQueueRequested += (_, _) =>
            {
                plcResetEchoCount++;
                vm.ResetQueueAndCounters();
            };
            sm.HandleResetQueueTagSample("M106", false);

            vm.JobStopEa = 3;
            var okRes = new InspectionResult { Pass = true };
            var ngRes = new InspectionResult { Pass = false };
            using var mat = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(120));

            // OK #1, NG #1, OK #2 -> chưa đủ
            vm.PushRecentPartInspectionResult(okRes, mat);
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            vm.PushRecentPartInspectionResult(ngRes, mat);
            vm.RecordContinuousPartCompleted(ngRes, updateStatsNow: true);
            vm.PushRecentPartInspectionResult(okRes, mat);
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(!vm.IsStopEaPopupVisible, "Mới đạt 2 OK (1 NG), chưa được hiện popup");
            lock (m107Events) Assert(m107Events.Count == 0, "Chưa đủ 3 OK không được phát M107");

            // OK #3 -> đủ hàng!
            vm.PushRecentPartInspectionResult(okRes, mat);
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(vm.IsStopEaPopupVisible, "Đạt 3 OK phải hiện popup Stop EA");
            Assert(vm.StopEaPopupMessage == "Cuộn đã đủ hàng", $"Nội dung popup sai: '{vm.StopEaPopupMessage}'");
            if (vm.LastStopEaPulseTask != null)
            {
                bool sent = await vm.LastStopEaPulseTask;
                Assert(sent, "SendStopEaPulseAsync phải trả về true");
            }

            // Chờ xung M107 tự hạ về false
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1000)
            {
                lock (m107Events)
                {
                    if (m107Events.Count >= 2 && m107Events[^1] == false) break;
                }
                await Task.Delay(15);
            }
            lock (m107Events)
            {
                Assert(m107Events.Count == 2 && m107Events[0] && !m107Events[1],
                    $"M107 phải phát đúng 1 xung [true, false], thực tế [{string.Join(", ", m107Events)}]");
            }

            // OK #4 khi popup đang mở -> không phát lặp M107
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            await Task.Delay(80);
            lock (m107Events)
            {
                Assert(m107Events.Count == 2, $"Không được phát lặp xung M107 khi popup đang mở, count={m107Events.Count}");
            }

            // Bấm OK -> tắt popup, reset bộ đếm/queue, gửi xung Reset Queue M106 không self-echo
            bool resetSent = await vm.ConfirmStopEaReachedCoreAsync();
            Assert(resetSent, "Bấm OK phải gửi được xung Reset Queue qua M106");
            Assert(!vm.IsStopEaPopupVisible, "Sau khi bấm OK phải tắt popup");
            Assert(vm.ContinuousOkCount == 0 && vm.ProcessedImageCount == 0, "Sau khi bấm OK bộ đếm OK/Tổng phải về 0");
            Assert(vm.RecentPartsTotalCount == 0, "Sau khi bấm OK hàng đợi 20 nấc phải về 0");

            sw.Restart();
            while (sw.ElapsedMilliseconds < 1000)
            {
                lock (m106Events)
                {
                    if (m106Events.Count >= 2 && m106Events[^1] == false) break;
                }
                await Task.Delay(15);
            }
            lock (m106Events)
            {
                Assert(m106Events.Count == 2 && m106Events[0] && !m106Events[1],
                    $"M106 phải phát đúng 1 xung [true, false], thực tế [{string.Join(", ", m106Events)}]");
            }
            Assert(plcResetEchoCount == 0, "Phát xung M106 khi bấm OK không được tự echo ngược lại");

            // Cuộn thứ 2: chạy OK #1, #2, #3 -> phải kích hoạt lại bình thường
            lock (m107Events) m107Events.Clear();
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(!vm.IsStopEaPopupVisible, "Cuộn 2 OK #2 chưa được kích hoạt");
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(vm.IsStopEaPopupVisible, "Cuộn 2 OK #3 phải kích hoạt lại popup");
            if (vm.LastStopEaPulseTask != null) await vm.LastStopEaPulseTask;
            lock (m107Events) Assert(m107Events.Count >= 1 && m107Events[0], "Cuộn 2 OK #3 phải phát lại xung M107");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempPlcCfg); } catch { }
            try { File.Delete(tempPlcCfg + ".backup"); } catch { }
        }
    }

    private static async Task Test_06_EdgeCases_Offline_EmptyTag_And_PlcResetClearsPopupAsync()
    {
        Console.Write("--- [6/6] Kiểm tra biên: PLC offline, tag rỗng, và PLC Reset Queue tắt popup... ");
        string tempPlcCfg = TestPlcConfigHelper.CreateIsolatedTestConfigPath();
        try
        {
            using var plcManager = new PlcManagerService(tempPlcCfg);
            var plc = new PlcModel { Id = "PLC1", Name = "PLC1", DriverType = PlcDriverType.Mitsubishi, Enabled = true, State = PlcConnectionState.Disconnected };
            plcManager.LoadConfig(new[] { plc }, Array.Empty<PlcTag>());
            using var sm = new IndustrialHandshakeStateMachine(plcManager, "PLC1")
            {
                IsEnabled = true,
                EnableStopEa = true,
                StopEaPulseTagName = "",
                StopEaPulseDurationMs = 30
            };

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcManager);
            InjectField(vm, "_handshakeStateMachine", sm);
            vm.JobStopEa = 1;

            var okRes = new InspectionResult { Pass = true };
            // Tag rỗng + PLC offline: popup vẫn hiện bình thường, không exception
            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(vm.IsStopEaPopupVisible, "Tag rỗng / PLC offline vẫn phải hiện popup khi đạt Stop EA");
            if (vm.LastStopEaPulseTask != null)
            {
                Assert(!await vm.LastStopEaPulseTask, "Tag rỗng / PLC offline thì pulse task phải trả về false");
            }

            // Reset Queue (mô phỏng từ PLC) phải tắt popup và mở lại chốt cho cuộn mới
            vm.ResetQueueAndCounters();
            Assert(!vm.IsStopEaPopupVisible, "ResetQueueAndCounters (từ PLC hoặc UI) phải tắt popup Stop EA");
            Assert(vm.ContinuousOkCount == 0, "Bộ đếm OK phải về 0 sau Reset");

            vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
            Assert(vm.IsStopEaPopupVisible, "Sau Reset từ PLC, cuộn mới đạt Stop EA phải hiện lại popup");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { File.Delete(tempPlcCfg); } catch { }
            try { File.Delete(tempPlcCfg + ".backup"); } catch { }
        }
    }
}
