using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử tự động cho Task 458:
///  1. Layout Tool Editor: Chuyển PLC Handshake chip, Time chip (pcs/s, EA/h, EA/day), RAM/CPU chip xuống StatusBar;
///     style lại ô nhập Mã SP; thêm 3 chip màu trạng thái PLC (Đang chạy / Idle / Dừng).
///  2. Cài đặt 4 tag bit RUN / IDLE / STOP / ERROR trong cửa sổ Bắt tay 24/7 (Handshake) & State Machine.
///  3. Chế độ chạy liên tục khi bỏ chọn Render Canvas:
///     - PLC STOP + ERROR ON -> preview bên trái hiển thị ảnh thay thế OK/NG đúng theo trạng thái nấc đã chọn trên thanh 20 nấc.
///     - PLC RUN + ERROR OFF -> preview bên trái hiển thị ảnh thay thế OK thời gian thực.
/// </summary>
public static class ToolEditorLayoutAndPlcStatusTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("🚦 RUNNING TOOL EDITOR LAYOUT & PLC STATUS TESTS (TASK 458)");
        Console.WriteLine("=========================================================");

        Test_01_XamlLayout_StatusBarChips_PlcStateChips_And_ProductCode();
        Test_02_HandshakeConfig_And_StateMachine_PlcStatusTags();
        Test_03_StaticNgImage_CreatedFrozenAndDistinctFromOk();
        Test_04_ContinuousNoRender_PlcStopAndError_FollowsSelectedSlotOkNg();
        Test_05_ContinuousNoRender_PlcRunNoError_ShowsStaticOkRealTime();
        Test_06_PlcMachineStateChips_ReflectConnectedPlcTags();

        Console.WriteLine("✅ ALL TOOL EDITOR LAYOUT & PLC STATUS TESTS PASSED (6/6)!");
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

    private static object? GetField(object target, string fieldName)
    {
        var type = target.GetType();
        FieldInfo? field = null;
        while (type is not null && field is null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            type = type.BaseType;
        }
        if (field is null) throw new MissingFieldException($"Field '{fieldName}' không tồn tại trên {target.GetType().Name}.");
        return field.GetValue(target);
    }

    private static void InvokeMethod(object target, string methodName, params object[] args)
    {
        var type = target.GetType();
        MethodInfo? method = null;
        while (type is not null && method is null)
        {
            method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            type = type.BaseType;
        }
        if (method is null) throw new MissingMethodException($"Method '{methodName}' không tồn tại trên {target.GetType().Name}.");
        method.Invoke(target, args);
    }

    private static void Test_01_XamlLayout_StatusBarChips_PlcStateChips_And_ProductCode()
    {
        Console.Write("--- [1/6] Kiểm tra XAML: StatusBar chứa chip PLC/Time/RAM-CPU, 3 chip PLC & Mã SP ở toolbar, 4 tag ở Handshake... ");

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

        bool IsDescendantOf(XElement? child, XElement? ancestor)
        {
            if (child == null || ancestor == null) return false;
            var cur = child.Parent;
            while (cur != null)
            {
                if (cur == ancestor) return true;
                cur = cur.Parent;
            }
            return false;
        }

        var statusBar = FindByName(toolDoc, "ToolEditorStatusBar");
        var plcHandshakeChip = FindByName(toolDoc, "PlcHandshakeStatusChip");
        var timeSpeedChip = FindByName(toolDoc, "ContinuousTimeSpeedChip");
        var sysMonChip = FindByName(toolDoc, "SystemMonitorChip");

        Assert(statusBar != null, "ToolEditorStatusBar phải tồn tại");
        Assert(IsDescendantOf(plcHandshakeChip, statusBar), "PlcHandshakeStatusChip phải nằm trong ToolEditorStatusBar");
        Assert(IsDescendantOf(timeSpeedChip, statusBar), "ContinuousTimeSpeedChip phải nằm trong ToolEditorStatusBar");
        Assert(IsDescendantOf(sysMonChip, statusBar), "SystemMonitorChip phải nằm trong ToolEditorStatusBar");

        var productChip = FindByName(toolDoc, "ProductCodeInputChip");
        var txtProduct = FindByName(toolDoc, "TxtProductCode");
        var plcStatePanel = FindByName(toolDoc, "PlcMachineStateChipsPanel");
        var runChip = FindByName(toolDoc, "PlcStateRunChip");
        var idleChip = FindByName(toolDoc, "PlcStateIdleChip");
        var stopChip = FindByName(toolDoc, "PlcStateStopChip");

        Assert(productChip != null && IsDescendantOf(txtProduct, productChip), "TxtProductCode phải nằm trong ProductCodeInputChip");
        Assert(!IsDescendantOf(productChip, statusBar), "ProductCodeInputChip phải ở toolbar phía trên");
        Assert(plcStatePanel != null && !IsDescendantOf(plcStatePanel, statusBar), "PlcMachineStateChipsPanel phải ở toolbar phía trên");
        Assert(IsDescendantOf(runChip, plcStatePanel), "PlcStateRunChip phải nằm trong PlcMachineStateChipsPanel");
        Assert(IsDescendantOf(idleChip, plcStatePanel), "PlcStateIdleChip phải nằm trong PlcMachineStateChipsPanel");
        Assert(IsDescendantOf(stopChip, plcStatePanel), "PlcStateStopChip phải nằm trong PlcMachineStateChipsPanel");

        var topButtonsPanel = FindByName(toolDoc, "ToolEditorTopButtonsPanel");
        Assert(topButtonsPanel != null, "Thiếu ToolEditorTopButtonsPanel");
        var topButtons = topButtonsPanel!.Elements().Where(e => e.Name.LocalName == "Button").ToList();
        var topCmds = topButtons.Select(b => (string?)b.Attribute("Command") ?? string.Empty).ToList();
        Assert(topCmds.Count >= 5, "Thanh button trên cùng phải có tối thiểu 5 nút đầu");
        Assert(topCmds[0].Contains("NewGraphCommand")
               && topCmds[1].Contains("OpenJobCommand")
               && topCmds[2].Contains("SaveJobCommand")
               && topCmds[3].Contains("SaveJobAsCommand")
               && topCmds[4].Contains("RunOnceCommand"),
            $"Thứ tự 5 nút đầu phải là New Job -> Open Job -> Save Job -> Save As -> Chạy 1 lần, thực tế: {string.Join(" -> ", topCmds.Take(5))}");
        Assert(!topCmds.Any(c => c.Contains("LoadPreviewImageCommand") || c.Contains("CaptureCameraImageCommand")),
            "Thanh button trên cùng phải bỏ 2 nút Tải ảnh và Chụp camera");

        var plcDoc = XDocument.Load(plcWindowXamlPath);
        Assert(FindByName(plcDoc, "CmbHandshakePlcRunTag") != null, "Thiếu CmbHandshakePlcRunTag trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "CmbHandshakePlcIdleTag") != null, "Thiếu CmbHandshakePlcIdleTag trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "CmbHandshakePlcStopTag") != null, "Thiếu CmbHandshakePlcStopTag trong PlcManagerWindow.xaml");
        Assert(FindByName(plcDoc, "CmbHandshakePlcErrorTag") != null, "Thiếu CmbHandshakePlcErrorTag trong PlcManagerWindow.xaml");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_HandshakeConfig_And_StateMachine_PlcStatusTags()
    {
        Console.Write("--- [2/6] Kiểm tra IndustrialHandshakeConfig & StateMachine lưu/đồng bộ 4 tag RUN/IDLE/STOP/ERROR... ");

        var cfg = new IndustrialHandshakeConfig
        {
            PlcRunTagName = "Y2",
            PlcIdleTagName = "Y3",
            PlcStopTagName = "M10",
            PlcErrorTagName = "Y4"
        };

        var copy = new IndustrialHandshakeConfig();
        copy.CopyFrom(cfg);

        Assert(copy.PlcRunTagName == "Y2", "CopyFrom phải sao chép PlcRunTagName");
        Assert(copy.PlcIdleTagName == "Y3", "CopyFrom phải sao chép PlcIdleTagName");
        Assert(copy.PlcStopTagName == "M10", "CopyFrom phải sao chép PlcStopTagName");
        Assert(copy.PlcErrorTagName == "Y4", "CopyFrom phải sao chép PlcErrorTagName");

        using var sm = new IndustrialHandshakeStateMachine();
        sm.ApplyConfig(cfg);
        Assert(sm.GetEffectivePlcRunTag() == "Y2", "StateMachine.GetEffectivePlcRunTag phải trả về Y2");
        Assert(sm.GetEffectivePlcIdleTag() == "Y3", "StateMachine.GetEffectivePlcIdleTag phải trả về Y3");
        Assert(sm.GetEffectivePlcStopTag() == "M10", "StateMachine.GetEffectivePlcStopTag phải trả về M10");
        Assert(sm.GetEffectivePlcErrorTag() == "Y4", "StateMachine.GetEffectivePlcErrorTag phải trả về Y4");

        sm.PlcRunTagName = "";
        Assert(sm.GetEffectivePlcRunTag() == null, "Tag rỗng phải trả về null (không fallback ép địa chỉ)");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_StaticNgImage_CreatedFrozenAndDistinctFromOk()
    {
        Console.Write("--- [3/6] Kiểm tra ảnh tĩnh thay thế NG được tạo hợp lệ, Freeze, cache và khác ảnh OK... ");

        var ng1 = ToolEditorViewModel.GetOrCreateStaticNgImage();
        var ng2 = ToolEditorViewModel.GetOrCreateStaticNgImage();
        var ok = ToolEditorViewModel.GetOrCreateStaticOkImage();

        Assert(ng1 != null, "Ảnh tĩnh NG không được null");
        Assert(ng1.IsFrozen, "Ảnh tĩnh NG phải được Freeze");
        Assert(ng1.PixelWidth == 1280 && ng1.PixelHeight == 720, $"Kích thước ảnh NG phải 1280x720, thực tế {ng1.PixelWidth}x{ng1.PixelHeight}");
        Assert(ReferenceEquals(ng1, ng2), "Ảnh tĩnh NG phải được cache tái sử dụng");
        Assert(!ReferenceEquals(ng1, ok), "Ảnh tĩnh NG phải khác ảnh tĩnh OK");

        Console.WriteLine("PASSED");
    }

    private static void Test_04_ContinuousNoRender_PlcStopAndError_FollowsSelectedSlotOkNg()
    {
        Console.Write("--- [4/6] Chạy liên tục + tắt Render Canvas + PLC STOP & ERROR ON -> ảnh thay thế OK/NG theo nấc chọn... ");

        var vm = new ToolEditorViewModel();
        vm.EnableCanvasRendering = false;
        InjectField(vm, "_isRunningFolderFlow", true);

        // Nạp 3 con hàng (Push thêm vào đầu danh sách -> index 0 = mới nhất OK, index 1 = NG, index 2 = OK)
        using var dummyMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(80, 80, 80));
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, dummyMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, dummyMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, dummyMat);

        vm.IsPlcRunActive = false;
        vm.IsPlcStopActive = true;
        vm.IsPlcErrorActive = true;

        var staticOk = ToolEditorViewModel.GetOrCreateStaticOkImage();
        var staticNg = ToolEditorViewModel.GetOrCreateStaticNgImage();

        // Chọn nấc 1 (NG) -> preview bên trái phải là ảnh thay thế NG
        vm.SelectRecentPartSlotCommand.Execute("1");
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticNg), "Chọn nấc NG khi STOP+ERROR phải hiện ảnh thay thế NG");
        Assert(ReferenceEquals(vm.FinalPreviewImage, staticNg), "FinalPreviewImage phải là ảnh thay thế NG");

        // Chọn nấc 0 (OK) -> preview bên trái phải lập tức chuyển sang ảnh thay thế OK
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticOk), "Chọn nấc OK khi STOP+ERROR phải hiện ảnh thay thế OK");

        // Chọn lại nấc 1 (NG) và gọi RefreshPreviewsCore -> vẫn giữ ảnh thay thế NG (không render canvas)
        vm.SelectRecentPartSlotCommand.Execute("1");
        InvokeMethod(vm, "RefreshPreviewsCore");
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticNg), "RefreshPreviewsCore khi STOP+ERROR & chọn nấc NG phải giữ ảnh thay thế NG");

        Console.WriteLine("PASSED");
    }

    private static void Test_05_ContinuousNoRender_PlcRunNoError_ShowsStaticOkRealTime()
    {
        Console.Write("--- [5/6] Chạy liên tục + tắt Render Canvas + PLC RUN & không lỗi -> luôn hiện ảnh thay thế OK thời gian thực... ");

        var vm = new ToolEditorViewModel();
        vm.EnableCanvasRendering = false;
        InjectField(vm, "_isRunningFolderFlow", true);

        using var dummyMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(80, 80, 80));
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, dummyMat);
        vm.SelectedRecentSlotIndex = 0;

        // Kể cả khi _lastRun là NG tạm thời trên băng tải, nếu PLC đang RUN và ERROR = OFF -> hiện ảnh thay thế OK
        InjectField(vm, "_lastRun", new InspectionResult { Pass = false });
        vm.IsPlcRunActive = true;
        vm.IsPlcStopActive = false;
        vm.IsPlcErrorActive = false;

        InvokeMethod(vm, "RefreshPreviewsCore");

        var staticOk = ToolEditorViewModel.GetOrCreateStaticOkImage();
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticOk), "Khi PLC RUN và không lỗi, preview bên trái phải hiện ảnh thay thế OK");
        Assert(vm.SelectedNodeOverlayItems == null, "Overlay phải là null khi hiển thị ảnh thay thế OK");

        Console.WriteLine("PASSED");
    }

    private static void Test_06_PlcMachineStateChips_ReflectConnectedPlcTags()
    {
        Console.Write("--- [6/6] Kiểm tra 3 chip màu trạng thái PLC (Đang chạy / Idle / Dừng) & auto-poll 4 tag... ");

        string tempCfg = Path.Combine(Path.GetTempPath(), $"plc_status_test_{Guid.NewGuid():N}.json");
        try
        {
            using var plcService = new PlcManagerService(tempCfg);
            var plc = new PlcModel
            {
                Id = "PLC_TEST",
                Name = "PLC_TEST",
                DriverType = PlcDriverType.Mitsubishi,
                IPAddress = "127.0.0.1",
                Port = 5000,
                Enabled = true,
                State = PlcConnectionState.Connected
            };
            plcService.LoadConfig(new[] { plc }, Array.Empty<PlcTag>());
            var driver = (MitsubishiDriver)plcService.GetDriver("PLC_TEST")!;
            driver.ForceSimulationMode = true;

            plcService.IndustrialConfig.Handshake.PlcId = "PLC_TEST";
            plcService.IndustrialConfig.Handshake.PlcRunTagName = "Y2";
            plcService.IndustrialConfig.Handshake.PlcIdleTagName = "Y3";
            plcService.IndustrialConfig.Handshake.PlcStopTagName = "M10";
            plcService.IndustrialConfig.Handshake.PlcErrorTagName = "Y4";

            plcService.EnsureIndustrialTagsRegistered();
            var pollTags = plcService.GetAllTagsToPoll();
            Assert(pollTags.Any(t => t.Address == "Y2"), "GetAllTagsToPoll phải tự động chứa tag RUN (Y2)");
            Assert(pollTags.Any(t => t.Address == "Y3"), "GetAllTagsToPoll phải tự động chứa tag IDLE (Y3)");
            Assert(pollTags.Any(t => t.Address == "M10"), "GetAllTagsToPoll phải tự động chứa tag STOP (M10)");
            Assert(pollTags.Any(t => t.Address == "Y4"), "GetAllTagsToPoll phải tự động chứa tag ERROR (Y4)");

            using var sm = new IndustrialHandshakeStateMachine(plcService, "PLC_TEST");
            sm.ApplyConfig(plcService.IndustrialConfig.Handshake);

            var vm = new ToolEditorViewModel();
            InjectField(vm, "_plcManagerService", plcService);
            InjectField(vm, "_handshakeStateMachine", sm);

            // 1. RUN = 1
            plcService.WriteTagValueAsync("PLC_TEST", "Y2", true).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "Y3", false).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "M10", false).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "Y4", false).GetAwaiter().GetResult();
            InvokeMethod(vm, "UpdateHandshakeUiCore");
            Assert(vm.IsPlcRunActive && !vm.IsPlcIdleActive && !vm.IsPlcStopActive && !vm.IsPlcErrorActive, "Trạng thái RUN phải active");
            Assert(vm.PlcStopChipText == "Dừng", $"PlcStopChipText phải là 'Dừng', thực tế: {vm.PlcStopChipText}");

            // 2. IDLE = 1
            plcService.WriteTagValueAsync("PLC_TEST", "Y2", false).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "Y3", true).GetAwaiter().GetResult();
            InvokeMethod(vm, "UpdateHandshakeUiCore");
            Assert(!vm.IsPlcRunActive && vm.IsPlcIdleActive && !vm.IsPlcStopActive, "Trạng thái IDLE phải active");

            // 3. STOP = 1 & ERROR = 1
            plcService.WriteTagValueAsync("PLC_TEST", "Y3", false).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "M10", true).GetAwaiter().GetResult();
            plcService.WriteTagValueAsync("PLC_TEST", "Y4", true).GetAwaiter().GetResult();
            InvokeMethod(vm, "UpdateHandshakeUiCore");
            Assert(vm.IsPlcStopActive && vm.IsPlcErrorActive, "Trạng thái STOP và ERROR phải cùng active");
            Assert(vm.PlcStopChipText == "Dừng • LỖI", $"PlcStopChipText khi STOP+ERROR phải là 'Dừng • LỖI', thực tế: {vm.PlcStopChipText}");

            // 4. PLC Disconnected -> tất cả tắt
            driver.ForceSimulationMode = false;
            plc.State = PlcConnectionState.Disconnected;
            InvokeMethod(vm, "UpdateHandshakeUiCore");
            Assert(!vm.IsPlcRunActive && !vm.IsPlcIdleActive && !vm.IsPlcStopActive && !vm.IsPlcErrorActive, "Khi PLC Offline tất cả 4 bit phải false");
            Assert(vm.PlcStopChipText == "Dừng", "Khi PLC Offline PlcStopChipText phải quay về 'Dừng'");
        }
        finally
        {
            try { if (File.Exists(tempCfg)) File.Delete(tempCfg); } catch { }
        }

        Console.WriteLine("PASSED");
    }
}
