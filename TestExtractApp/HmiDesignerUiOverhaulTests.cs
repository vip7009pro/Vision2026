using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.ViewModels.HMI;
using VisionInspectionApp.UI.Views.HMI;

namespace TestExtractApp;

public static class HmiDesignerUiOverhaulTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("==================================================================");
        Console.WriteLine(">>> BẮT ĐẦU KIỂM THỬ: HMI DESIGNER UI OVERHAUL (5 TESTS) <<<");
        Console.WriteLine("==================================================================");

        Test1_StaWpf_InstantiateAllRedesignedHmiViews_InLightAndDarkContext();
        Test2_ToolboxSearchFilter_VietnameseAndEnglish();
        Test3_CanvasControls_ZoomSnapGridCoordsAndResizeUndo();
        Test4_PlcStatusDrawerAlarmsAndLogDisposal();
        Test5_DesignerSurfaceIsolation_ToolEditorVsDesigner();

        Console.WriteLine("==================================================================");
        Console.WriteLine(">>> TẤT CẢ 5/5 BÀI TEST HMI DESIGNER UI OVERHAUL ĐÃ PASSED 100%! <<<");
        Console.WriteLine("==================================================================");
    }

    private static void Test1_StaWpf_InstantiateAllRedesignedHmiViews_InLightAndDarkContext()
    {
        Console.WriteLine("\n[1] Testing STA WPF instantiation of HmiManagerWindow, LeftDock, BottomDrawer, PropertyInspector, ControlView...");
        Exception? staEx = null;

        var thread = new Thread(() =>
        {
            try
            {
                var vm = new HmiManagerViewModel(null);
                var window = new HmiManagerWindow(vm);
                window.Measure(new Size(1440, 860));
                window.Arrange(new Rect(0, 0, 1440, 860));
                window.UpdateLayout();

                var leftDock = new HmiLeftDockView { DataContext = vm };
                leftDock.Measure(new Size(260, 760));

                var bottomDrawer = new HmiBottomDrawerView { DataContext = vm };
                bottomDrawer.Measure(new Size(800, 210));

                var inspector = new HmiPropertyInspectorView { DataContext = vm };
                inspector.Measure(new Size(320, 800));

                var ctrlView = new HmiControlView { DataContext = vm.Controls.First() };
                ctrlView.Measure(new Size(120, 100));

                // Kiểm tra bộ màu Light Industrial của HMI Designer không bị tối theo Dark Theme
                var styles = new ResourceDictionary
                {
                    Source = new Uri("/VisionInspectionApp.UI;component/Views/HMI/HmiDesignerStyles.xaml", UriKind.Relative)
                };
                var bgBrush = styles["WindowBackgroundBrush"] as SolidColorBrush;
                var primaryBrush = styles["HmiPrimaryBrush"] as SolidColorBrush;
                if (bgBrush == null || bgBrush.Color != Color.FromRgb(0xF4, 0xF6, 0xF9))
                {
                    throw new Exception("WindowBackgroundBrush trong HmiDesignerStyles.xaml phải là #F4F6F9!");
                }
                if (primaryBrush == null || primaryBrush.Color != Color.FromRgb(0x00, 0x3C, 0x90))
                {
                    throw new Exception("HmiPrimaryBrush trong HmiDesignerStyles.xaml phải là #003C90!");
                }

                window.Close();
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
            throw new Exception($"STA WPF instantiation lỗi: {staEx.Message}", staEx);
        }
        Console.WriteLine(" -> PASSED");
    }

    private static void Test2_ToolboxSearchFilter_VietnameseAndEnglish()
    {
        Console.WriteLine("\n[2] Testing Toolbox Search Filter (10 controls, Vietnamese & English keywords)...");
        var vm = new HmiManagerViewModel(null);

        int total = vm.ControlToolboxItems.Count + vm.DisplayToolboxItems.Count + vm.MechanicalToolboxItems.Count;
        AssertEqual(10, total, "Tổng số thiết bị trong 3 nhóm Toolbox phải là 10");
        AssertEqual(false, vm.HasNoToolboxMatches, "Ban đầu phải có kết quả Toolbox");

        vm.ToolboxSearchText = "nut";
        AssertEqual(true, vm.ControlToolboxItems.Any(x => x.Type == HmiControlType.Button), "Tìm 'nut' phải ra Button");

        vm.ToolboxSearchText = "xi lanh";
        AssertEqual(true, vm.MechanicalToolboxItems.Any(x => x.Type == HmiControlType.Cylinder), "Tìm 'xi lanh' phải ra Cylinder");

        vm.ToolboxSearchText = "button";
        AssertEqual(true, vm.ControlToolboxItems.Any(x => x.Type == HmiControlType.Button), "Tìm 'button' phải ra Button");

        vm.ToolboxSearchText = "xyz_khong_ton_tai";
        AssertEqual(true, vm.HasNoToolboxMatches, "Từ khóa không khớp phải bật HasNoToolboxMatches");
        AssertEqual(0, vm.ControlToolboxItems.Count + vm.DisplayToolboxItems.Count + vm.MechanicalToolboxItems.Count, "Không có item nào khớp");

        vm.ToolboxSearchText = "";
        int restored = vm.ControlToolboxItems.Count + vm.DisplayToolboxItems.Count + vm.MechanicalToolboxItems.Count;
        AssertEqual(10, restored, "Xóa từ khóa phải khôi phục đủ 10 thiết bị");

        Console.WriteLine(" -> PASSED");
    }

    private static void Test3_CanvasControls_ZoomSnapGridCoordsAndResizeUndo()
    {
        Console.WriteLine("\n[3] Testing Canvas Zoom, Snap Grid, Live Coords & Resize Undo/Redo...");
        var vm = new HmiManagerViewModel(null);
        var ctrl = vm.Controls.First();
        vm.SelectControl(ctrl);

        AssertEqual("100%", vm.CanvasZoomText, "Zoom mặc định phải là 100%");
        vm.ZoomInCommand.Execute(null);
        AssertEqual("110%", vm.CanvasZoomText, "ZoomIn phải lên 110%");
        vm.ResetZoomCommand.Execute(null);
        AssertEqual("100%", vm.CanvasZoomText, "ResetZoom phải về 100%");
        vm.ZoomOutCommand.Execute(null);
        AssertEqual("90%", vm.CanvasZoomText, "ZoomOut phải xuống 90%");

        bool initialGrid = vm.ScreenShowGrid;
        vm.ToggleSnapGridCommand.Execute(null);
        AssertEqual(!initialGrid, vm.ScreenShowGrid, "ToggleSnapGrid phải đảo trạng thái lưới");
        vm.ToggleSnapGridCommand.Execute(null);
        AssertEqual(initialGrid, vm.ScreenShowGrid, "ToggleSnapGrid lần 2 phải khôi phục trạng thái lưới");

        double oldX = ctrl.Model.X;
        double oldY = ctrl.Model.Y;
        double oldW = ctrl.Model.Width;
        double oldH = ctrl.Model.Height;

        // Resize nhỏ hơn ngưỡng min -> phải clamp tối thiểu 40x36 (snap 10px -> 40x40)
        vm.ScreenShowGrid = true;
        vm.ScreenGridSize = 10;
        vm.ApplyControlResize(ctrl, 63, 47, 20, 10);
        AssertEqual(60.0, ctrl.X, "X phải snap về 60");
        AssertEqual(50.0, ctrl.Y, "Y phải snap về 50");
        AssertEqual(40.0, ctrl.Width, "Width tối thiểu phải là 40");
        AssertEqual(40.0, ctrl.Height, "Height khi snap 10px với min 36 phải là 40");
        AssertEqual(true, vm.SelectedControlCoordsText.Contains("X: 60") && vm.SelectedControlCoordsText.Contains("W: 40"),
            "SelectedControlCoordsText phải phản ánh tọa độ & kích thước mới");

        vm.CommitControlGeometryUndoAction(new[] { (ctrl, oldX, oldY, oldW, oldH) });
        AssertEqual(true, vm.CanUndo, "Sau resize phải có thể Undo");
        vm.UndoCommand.Execute(null);
        AssertEqual(oldX, ctrl.X, "Undo phải trả lại X ban đầu");
        AssertEqual(oldW, ctrl.Width, "Undo phải trả lại Width ban đầu");
        vm.RedoCommand.Execute(null);
        AssertEqual(60.0, ctrl.X, "Redo phải áp lại X mới");

        Console.WriteLine(" -> PASSED");
    }

    private static void Test4_PlcStatusDrawerAlarmsAndLogDisposal()
    {
        Console.WriteLine("\n[4] Testing Live PLC Status, Mapped Tag Count, Shortcut Alarms & Disposal...");
        var plcService = TestPlcConfigHelper.CreateIsolatedPlcManager();
        plcService.Plcs.Clear();
        plcService.Plcs.Add(new PlcModel
        {
            Id = "PLC_01",
            Name = "PLC_01",
            CpuName = "FX5U-32MT",
            DriverType = PlcDriverType.Mitsubishi,
            IPAddress = "192.168.3.39",
            Port = 5000,
            State = PlcConnectionState.Connected,
            Enabled = true
        });

        var vm = new HmiManagerViewModel(plcService);
        vm.ScreenTargetPlcId = "PLC_01";

        AssertEqual(true, vm.IsActivePlcConnected, "IsActivePlcConnected phải là true khi PLC Connected");
        AssertEqual(true, vm.ActivePlcStatusText.Contains("PLC_01") && vm.ActivePlcStatusText.Contains("FX5U-32MT"),
            "ActivePlcStatusText phải hiển thị tên & CPU PLC");
        AssertEqual(true, vm.ActivePlcEndpointText.Contains("192.168.3.39:5000"),
            "ActivePlcEndpointText phải hiển thị IP:Port");

        int beforeMapped = vm.MappedControlsCount;
        var firstCtrl = vm.Controls.First();
        firstCtrl.ReadTagName = "M10";
        AssertEqual(beforeMapped + 1, vm.MappedControlsCount, "Gán ReadTagName phải tăng MappedControlsCount");
        AssertEqual("Đã ánh xạ", firstCtrl.MappingStatusText, "MappingStatusText phải là 'Đã ánh xạ'");

        // Kiểm tra cảnh báo trùng phím tắt
        vm.AddControlCommand.Execute(HmiControlType.Button);
        var btn2 = vm.SelectedControl!;
        vm.AssignButtonShortcut(firstCtrl, "F7");
        vm.AssignButtonShortcut(btn2, "F7");
        AssertEqual(true, vm.SystemAlarms.Any(a => a.Severity == "WARN" && a.Message.Contains("F7")),
            "SystemAlarms phải cảnh báo trùng phím tắt F7");

        // Kiểm tra Nhật ký kết nối & Dispose không rò rỉ event
        int logsBefore = vm.ConnectionLogs.Count;
        plcService.Logger.LogConnect("PLC_01", "FX5U-32MT");
        AssertEqual(logsBefore + 1, vm.ConnectionLogs.Count, "ConnectionLogs phải nhận log mới từ PlcLogger");

        vm.DisposeWorkspaceSubscriptions();
        plcService.Logger.LogDisconnect("PLC_01", "FX5U-32MT");
        AssertEqual(logsBefore + 1, vm.ConnectionLogs.Count, "Sau DisposeWorkspaceSubscriptions không được nhận thêm event");

        Console.WriteLine(" -> PASSED");
    }

    private static void Test5_DesignerSurfaceIsolation_ToolEditorVsDesigner()
    {
        Console.WriteLine("\n[5] Testing Designer Surface Isolation (Tool Editor vs HmiManagerWindow)...");

        // 1. Tool Editor mode (mặc định IsDesignerSurface = false)
        var toolEditorHmiVm = new HmiManagerViewModel(null);
        AssertEqual(false, toolEditorHmiVm.IsDesignerSurface, "Mặc định IsDesignerSurface phải là false để cô lập Tool Editor");
        var teCtrl = toolEditorHmiVm.Controls.First();
        AssertEqual(false, teCtrl.ShowDesignerChrome, "Tool Editor không được hiện designer chrome");
        AssertEqual(false, teCtrl.ShowSelectionHandles, "Tool Editor không được hiện selection handles");
        AssertEqual(false, teCtrl.ShowTagAddressBadge, "Tool Editor không được hiện tag address pill");

        // 2. HmiManagerWindow mode (IsDesignerSurface = true)
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var designerVm = new HmiManagerViewModel(null);
                var window = new HmiManagerWindow(designerVm);
                var ctrl = designerVm.Controls.First();
                ctrl.ReadTagName = "M10";
                designerVm.SelectControl(ctrl);

                AssertEqual(true, designerVm.IsDesignerSurface, "HmiManagerWindow phải bật IsDesignerSurface = true");
                AssertEqual(true, ctrl.ShowDesignerChrome, "Designer Edit mode phải bật ShowDesignerChrome");
                AssertEqual(true, ctrl.ShowSelectionHandles, "Control đang chọn ở Designer Edit mode phải hiện resize handles");
                AssertEqual(true, ctrl.ShowTagAddressBadge, "Control có tag ở Designer Edit mode phải hiện tag address pill");

                designerVm.IsRunMode = true;
                AssertEqual(false, ctrl.ShowDesignerChrome, "Khi RunMode = true phải ẩn designer chrome");
                AssertEqual(false, ctrl.ShowSelectionHandles, "Khi RunMode = true phải ẩn resize handles");
                AssertEqual(false, ctrl.ShowTagAddressBadge, "Khi RunMode = true phải ẩn tag address pill");

                designerVm.IsRunMode = false;
                AssertEqual(true, ctrl.ShowSelectionHandles, "Khi quay lại Edit mode phải hiện lại resize handles");

                window.Close();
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
            throw new Exception($"Test5 STA lỗi: {staEx.Message}", staEx);
        }

        Console.WriteLine(" -> PASSED");
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"FAIL: {message} | Kỳ vọng: '{expected}', Thực tế: '{actual}'");
        }
    }
}
