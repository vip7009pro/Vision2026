using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.HMI;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Views;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử cho tính năng:
///  1. Khi Chạy liên tục trên Tool Editor: chỉ hiển thị 2 cột Preview và Kết quả kiểm tra (50/50);
///     cột Kết quả kiểm tra chia đôi thành 2 hàng (hàng trên kết quả như thường, hàng dưới preview nấc được chọn).
///  2. Bấm chọn nấc trên thanh 20 nấc khi đang Chạy liên tục: giữ nguyên Live View bên Preview chính,
///     hiển thị preview của nấc được chọn ở hàng dưới cột Kết quả kiểm tra.
///  3. Nút "Ghim nấc đã chọn": dù đang Live View, nếu có ảnh NG tại nấc được chọn sẽ show ảnh output
///     lên preview mới thêm và giữ cố định không bị ảnh OK ghi đè; tự động bắt NG mới khi lọt vào nấc đang ghim.
/// </summary>
public static class ToolEditorContinuousSlotPreviewTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("📌 RUNNING TOOL EDITOR CONTINUOUS SLOT PREVIEW & PIN TESTS");
        Console.WriteLine("=========================================================");

        Test_01_DebugColumnSplitsTwoRows5050OnContinuousAndRestoresOnStop();
        Test_02_SelectingSlotDuringContinuous_KeepsLiveView_ShowsInBottomPreview();
        Test_03_SelectingSlotWhenStopped_KeepsMainHistoricalPreviewBehavior();
        Test_04_PinSelectedSlotWithNgOutputFile_ShowsOutputImageDespiteLiveView_AndHoldsAgainstOk();
        Test_05_PinSelectedSlotWithNgRamSnapshot_BuildsOutputOverlays();
        Test_06_PinSelectedSlotWhileOk_AutoCapturesAndShowsNgOutputWhenNgReachesPinnedSlot();
        Test_07_Unpin_RestoresUnpinnedLiveTracking_AndPinWithoutSelectionIsSafe();
        Test_08_ResetAndCloseJob_ClearsPinAndSlotPreviewState();
        Test_09_AutoFindNearestNgCheckbox_IsDefaultChecked_AndPicksNearestNgAfterSelectedSlot();
        Test_10_AutoFindNearestNgCheckbox_FallsBackToSelectedSlotWhenAll20AreOk();
        Test_11_AutoFindNearestNgCheckbox_IgnoresNgBeforeSelectedSlot_OnlyLooksAtOrAfter();
        Test_12_AutoFindNearestNgCheckbox_ToggleOnOff_UpdatesPreviewAndInteractsWithPin();
        Test_13_Recent20SlotsBar_Numbered1To20LeftToRight_WithReadableForeground();
        Test_14_SlotIndexDisplay_Synced1To20_ForBarTitleAndStatus();
        Test_15_ContinuousSummaryPanelAboveToolbar_LayoutCountsStatusAndTiming();
        Test_16_RightSlotPreview_DirectOverlaysMatchLeftPreview_NeverLoadsImageOutputFile();
        Test_17_RightSlotPreview_OriginalQualityCheckbox_TogglesFullResIndependently();
        Test_18_All20SlotsStoreFullResults_DetailButtonNextToPin_AndDetailWindowFilters();
        Test_19_RightSlotPreview_OkSlot_OriginalQualityShowsFullRes();
        Test_20_RightSlotPreview_LargeOkSlot_AsyncJpegCompression_OriginalQualityShowsFullRes();
        Test_21_RightSlotPreview_LargeOkSlotFromFile_OriginalQualityReloadsFromSourceFile();
        Test_22_RecentSlotOverlayBuilder_AllTools_NoConfigRois_MeaningfulRedErrorOverlays();
        Test_23_RecentSlotRenderCanvasCheckbox_StaticOkWhileRunning_RealCanvasOnPlcStopAndError();
        Test_24_ResetQueueInContinuous_AutoFitsAllImagePreviews_And_CtrlHomeShortcut();

        Console.WriteLine("✅ ALL 24 TOOL EDITOR CONTINUOUS SLOT PREVIEW & PIN TESTS PASSED!");
        Console.WriteLine("=========================================================\n");
    }

    private static void Test_01_DebugColumnSplitsTwoRows5050OnContinuousAndRestoresOnStop()
    {
        Console.Write("--- [1/15] Khi Chạy liên tục: cột 4 ẩn dòng kết quả cũ, chỉ hiện preview nấc 20 & khôi phục khi dừng... ");

        var vm = new ToolEditorViewModel();
        Assert(vm.DebugResultsRowHeight.GridUnitType == GridUnitType.Star && vm.DebugResultsRowHeight.Value == 1.0,
            "Ban đầu hàng kết quả phải chiếm trọn (1*)");
        Assert(vm.DebugResultsMinHeight >= 100, "Ban đầu DebugResultsMinHeight phải >= 100");
        Assert(vm.DebugSlotPreviewRowHeight.Value == 0,
            $"Ban đầu hàng preview nấc phải ẩn (0), thực tế: {vm.DebugSlotPreviewRowHeight.Value}");
        Assert(vm.DebugSlotPreviewMinHeight == 0, "Ban đầu DebugSlotPreviewMinHeight phải là 0");

        vm.IsRunningFolderFlow = true;

        Assert(vm.IsRunningContinuous, "IsRunningContinuous phải là true");
        Assert(!vm.IsToolboxColumnVisible && !vm.IsCanvasColumnVisible && vm.IsDebugColumnVisible,
            "Chỉ hiển thị 2 cột Preview và Kết quả kiểm tra");
        Assert(vm.PreviewColumnWidth.Value == 1.0 && vm.DebugColumnWidth.Value == 1.0,
            "2 cột Preview và Kết quả kiểm tra phải chia 50/50 (1*:1*)");
        Assert(vm.DebugResultsRowHeight.Value == 0 && vm.DebugResultsMinHeight == 0,
            $"Khi chạy liên tục hàng kết quả kiểm tra hiện tại phải ẩn về 0, thực tế Height={vm.DebugResultsRowHeight.Value}, MinHeight={vm.DebugResultsMinHeight}");
        Assert(vm.DebugSlotPreviewRowHeight.GridUnitType == GridUnitType.Star && vm.DebugSlotPreviewRowHeight.Value == 1.0,
            "Hàng preview nấc 20 phải chiếm trọn chiều cao cột 4 (1.0*)");
        Assert(vm.DebugSlotPreviewMinHeight >= 100, "DebugSlotPreviewMinHeight phải >= 100 khi chạy liên tục");

        vm.IsRunningFolderFlow = false;

        Assert(vm.IsToolboxColumnVisible && vm.IsCanvasColumnVisible, "Khi dừng phải hiện lại Cột 1 & 2");
        Assert(vm.DebugResultsRowHeight.GridUnitType == GridUnitType.Star && vm.DebugResultsRowHeight.Value == 1.0,
            "Khi dừng hàng kết quả phải khôi phục về 1.0*");
        Assert(vm.DebugResultsMinHeight >= 100, "Khi dừng DebugResultsMinHeight phải >= 100");
        Assert(vm.DebugSlotPreviewRowHeight.Value == 0,
            $"Khi dừng hàng preview nấc phải thu về 0, thực tế: {vm.DebugSlotPreviewRowHeight.Value}");
        Assert(vm.DebugSlotPreviewMinHeight == 0, "Khi dừng DebugSlotPreviewMinHeight phải về 0");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_SelectingSlotDuringContinuous_KeepsLiveView_ShowsInBottomPreview()
    {
        Console.Write("--- [2/8] Chọn nấc khi đang Chạy liên tục: giữ Live View bên trái, hiện preview nấc ở hàng dưới... ");

        var vm = new ToolEditorViewModel();
        vm.EnableCanvasRendering = false;
        vm.IsRunningFolderFlow = true;

        var staticOk = ToolEditorViewModel.GetOrCreateStaticOkImage();
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticOk), "Preview chính phải đang ở Live View (Static OK)");

        bool autoFitFired = false;
        vm.RequestAutoFitRecentSlotPreview += () => autoFitFired = true;

        using var okMat = new Mat(240, 320, MatType.CV_8UC3, new Scalar(30, 180, 30));
        var okResult = new InspectionResult { Pass = true };
        vm.PushRecentPartInspectionResult(okResult, okMat);

        vm.SelectRecentPartSlotCommand.Execute("0");

        Assert(!vm.IsViewingHistoricalRecentPart,
            "Chọn nấc khi đang Chạy liên tục KHÔNG được tắt Live View ở Preview chính");
        Assert(ReferenceEquals(vm.SelectedNodePreviewImage, staticOk),
            "Preview chính phải tiếp tục giữ nguyên Live View");
        Assert(vm.SelectedRecentSlotIndex == 0, "SelectedRecentSlotIndex phải là 0");
        Assert(autoFitFired, "RequestAutoFitRecentSlotPreview phải được phát");
        Assert(vm.RecentSlotPreviewImage is BitmapSource bmp && bmp.PixelWidth == 320 && bmp.PixelHeight == 240,
            "Preview mới thêm ở hàng dưới phải hiển thị ảnh của nấc #0");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_SelectingSlotWhenStopped_KeepsMainHistoricalPreviewBehavior()
    {
        Console.Write("--- [3/8] Chọn nấc khi KHÔNG chạy liên tục: giữ nguyên hành vi xem lịch sử trên Preview chính... ");

        var vm = new ToolEditorViewModel();
        Assert(!vm.IsRunningContinuous, "Ban đầu không chạy liên tục");

        using var ngMat = new Mat(200, 300, MatType.CV_8UC3, new Scalar(20, 20, 220));
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);

        vm.SelectRecentPartSlotCommand.Execute("0");

        Assert(vm.IsViewingHistoricalRecentPart, "Khi dừng máy, chọn nấc phải bật IsViewingHistoricalRecentPart như cũ");
        Assert(vm.SelectedNodePreviewImage is BitmapSource bmp && bmp.PixelWidth == 300 && bmp.PixelHeight == 200,
            "Preview chính phải hiển thị ảnh nấc #0 khi không chạy liên tục");

        Console.WriteLine("PASSED");
    }

    private static void Test_04_PinSelectedSlotWithNgOutputFile_ShowsOutputImageDespiteLiveView_AndHoldsAgainstOk()
    {
        Console.Write("--- [4/18] Ghim nấc đã chọn (có file ImageOutput trên đĩa): vẫn dựng overlay trực tiếp trên ảnh gốc RAM & giữ SavedImagePath... ");

        var tempFile = Path.Combine(Path.GetTempPath(), $"vision_pin_test_{Guid.NewGuid():N}.png");
        try
        {
            // File đĩa cố tình có kích thước khác (640x420) để chứng minh preview phải dùng ảnh RAM snapshot (320x240) + overlay trực tiếp
            using (var outputMat = new Mat(420, 640, MatType.CV_8UC3, new Scalar(0, 0, 255)))
            {
                Cv2.PutText(outputMat, "NG OUTPUT", new OpenCvSharp.Point(40, 200), HersheyFonts.HersheySimplex, 1.5, Scalar.White, 3);
                Cv2.ImWrite(tempFile, outputMat);
            }

            var vm = new ToolEditorViewModel();
            vm.EnableCanvasRendering = false;
            vm.IsRunningFolderFlow = true;

            using var rawNgMat = new Mat(240, 320, MatType.CV_8UC3, new Scalar(10, 10, 10));
            var ngResult = new InspectionResult { Pass = false };
            ngResult.Points.Add(new PointMatchResult(
                "P1", new Point2d(100, 120), new OpenCvSharp.Rect(80, 100, 40, 40), 0.35, 0.7, false, 0.0));
            ngResult.ImageOutputs.Add(new ImageOutputResult("IO_NG", true, tempFile, ""));
            vm.PushRecentPartInspectionResult(ngResult, rawNgMat);

            // Chọn nấc #0 và bấm Ghim khi Live View vẫn đang chạy
            vm.SelectRecentPartSlotCommand.Execute("0");
            vm.TogglePinRecentSlotCommand.Execute(null);

            Assert(vm.IsPinnedRecentSlot, "IsPinnedRecentSlot phải là true");
            Assert(vm.PinnedRecentSlotIndex == 0, "PinnedRecentSlotIndex phải là 0");
            Assert(!vm.IsViewingHistoricalRecentPart, "Preview chính vẫn phải ở chế độ Live View");
            Assert(vm.RecentSlotPreviewImage is BitmapSource outBmp && outBmp.PixelWidth == 320 && outBmp.PixelHeight == 240,
                $"Preview 20 nấc phải hiển thị trực tiếp ảnh chụp RAM (320x240) thay vì file đĩa ImageOutput (640x420)");
            Assert(vm.RecentSlotOverlayItems != null && vm.RecentSlotOverlayItems.Count > 0,
                "Preview 20 nấc phải dựng overlay vector trực tiếp lên ảnh");
            Assert(string.Equals(vm.GetRecentPartSlotItem(0)?.SavedImagePath, tempFile, StringComparison.OrdinalIgnoreCase),
                "Vẫn phải giữ SavedImagePath để nút Mở ảnh duyệt tới file đã lưu trên máy");

            // Đẩy tiếp nhiều sản phẩm OK trong Live View -> ảnh NG đang ghim KHÔNG bị ghi đè bởi OK
            using var okMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 200, 0));
            for (int i = 0; i < 5; i++)
            {
                vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            }

            Assert(vm.RecentSlotPreviewImage is BitmapSource heldBmp && heldBmp.PixelWidth == 320 && heldBmp.PixelHeight == 240,
                "Sau khi Live View đẩy thêm 5 con OK, ảnh NG đang ghim vẫn phải được giữ nguyên!");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_05_PinSelectedSlotWithNgRamSnapshot_BuildsOutputOverlays()
    {
        Console.Write("--- [5/8] Ghim nấc NG khi không có file đĩa (RAM snapshot): tự dựng overlay output đầy đủ... ");

        var vm = new ToolEditorViewModel();
        vm.ShowResultOverlay = false; // Kể cả khi tắt overlay ở preview chính, preview ghim vẫn dựng overlay kết quả
        vm.IsRunningFolderFlow = true;

        using var ngMat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(40, 40, 40));
        var ngResult = new InspectionResult { Pass = false };
        ngResult.Points.Add(new PointMatchResult(
            "P1", new Point2d(120, 150), new OpenCvSharp.Rect(100, 130, 40, 40), 0.42, 0.7, false, 0.0));

        vm.PushRecentPartInspectionResult(ngResult, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.TogglePinRecentSlotCommand.Execute(null);

        Assert(vm.IsPinnedRecentSlot, "IsPinnedRecentSlot phải là true");
        Assert(vm.RecentSlotPreviewImage is BitmapSource bmp && bmp.PixelWidth == 640 && bmp.PixelHeight == 480,
            "Phải hiển thị ảnh NG từ RAM snapshot");
        Assert(vm.RecentSlotOverlayItems != null && vm.RecentSlotOverlayItems.Count > 0,
            "Phải dựng sẵn OverlayItems kết quả kiểm tra cho ảnh output NG");

        Console.WriteLine("PASSED");
    }

    private static void Test_06_PinSelectedSlotWhileOk_AutoCapturesAndShowsNgOutputWhenNgReachesPinnedSlot()
    {
        Console.Write("--- [6/18] Ghim nấc #2 khi đang OK -> tự động show ảnh RAM + overlay ngay khi NG trượt tới nấc #2... ");

        var tempNg1 = Path.Combine(Path.GetTempPath(), $"vision_pin_ng1_{Guid.NewGuid():N}.png");
        var tempNg2 = Path.Combine(Path.GetTempPath(), $"vision_pin_ng2_{Guid.NewGuid():N}.png");
        try
        {
            using (var m1 = new Mat(300, 500, MatType.CV_8UC3, new Scalar(0, 0, 200))) Cv2.ImWrite(tempNg1, m1);
            using (var m2 = new Mat(360, 520, MatType.CV_8UC3, new Scalar(0, 0, 255))) Cv2.ImWrite(tempNg2, m2);

            var vm = new ToolEditorViewModel();
            vm.IsRunningFolderFlow = true;

            using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
            using var rawNgMat1 = new Mat(240, 320, MatType.CV_8UC3, new Scalar(20, 20, 20));
            using var rawNgMat2 = new Mat(360, 440, MatType.CV_8UC3, new Scalar(30, 30, 30));

            // Ban đầu có 3 con OK -> chọn nấc #2 và bấm Ghim (lúc này nấc #2 đang OK)
            for (int i = 0; i < 3; i++) vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

            vm.SelectRecentPartSlotCommand.Execute("2");
            vm.TogglePinRecentSlotCommand.Execute(null);

            Assert(vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == 2, "Phải đang ghim nấc #2");
            Assert(vm.RecentSlotPreviewImage is BitmapSource b0 && b0.PixelWidth == 240, "Ban đầu đang hiện OK #2");

            // Đẩy 1 con NG #1 vào #0 (lúc này NG #1 ở #0, nấc #2 vẫn OK)
            var ng1 = new InspectionResult { Pass = false };
            ng1.Points.Add(new PointMatchResult("P1", new Point2d(80, 90), new OpenCvSharp.Rect(60, 70, 40, 40), 0.3, 0.7, false, 0.0));
            ng1.ImageOutputs.Add(new ImageOutputResult("IO", true, tempNg1, ""));
            vm.PushRecentPartInspectionResult(ng1, rawNgMat1);
            Assert(vm.RecentSlotPreviewImage is BitmapSource b1 && b1.PixelWidth == 240,
                "NG chưa tới nấc #2 nên chưa thay ảnh NG");

            // Đẩy 1 con OK -> NG #1 ở #1, nấc #2 vẫn OK
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            Assert(vm.RecentSlotPreviewImage is BitmapSource b2 && b2.PixelWidth == 240,
                "NG đang ở #1 nên nấc #2 vẫn chưa có NG");

            // Đẩy thêm 1 con OK -> NG #1 trượt đúng vào nấc #2!
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            Assert(vm.RecentSlotPreviewImage is BitmapSource b3 && b3.PixelWidth == 320 && b3.PixelHeight == 240,
                "Khi NG #1 trượt tới nấc #2 đang ghim, phải tự động show ảnh RAM 320x240 (không đọc file 500x300)!");
            Assert(vm.RecentSlotOverlayItems != null && vm.RecentSlotOverlayItems.Count > 0,
                "Ảnh NG #1 khi trượt tới nấc #2 phải có overlay trực tiếp");

            // Đẩy thêm nhiều OK nữa -> ảnh NG #1 vẫn giữ cố định
            for (int i = 0; i < 4; i++) vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            Assert(vm.RecentSlotPreviewImage is BitmapSource b4 && b4.PixelWidth == 320 && b4.PixelHeight == 240,
                "Các con OK tiếp theo không được làm mất ảnh NG #1 đang ghim");

            // Đẩy NG #2 vào #0 rồi thêm 2 OK để NG #2 trượt tới nấc #2 -> cập nhật sang NG #2
            var ng2 = new InspectionResult { Pass = false };
            ng2.Points.Add(new PointMatchResult("P2", new Point2d(120, 140), new OpenCvSharp.Rect(100, 120, 40, 40), 0.2, 0.7, false, 0.0));
            ng2.ImageOutputs.Add(new ImageOutputResult("IO", true, tempNg2, ""));
            vm.PushRecentPartInspectionResult(ng2, rawNgMat2);
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

            Assert(vm.RecentSlotPreviewImage is BitmapSource b5 && b5.PixelWidth == 440 && b5.PixelHeight == 360,
                "Khi có ảnh NG #2 mới tại nấc #2, preview ghim phải cập nhật sang ảnh RAM NG #2 (440x360)");
        }
        finally
        {
            try { if (File.Exists(tempNg1)) File.Delete(tempNg1); } catch { }
            try { if (File.Exists(tempNg2)) File.Delete(tempNg2); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_07_Unpin_RestoresUnpinnedLiveTracking_AndPinWithoutSelectionIsSafe()
    {
        Console.Write("--- [7/8] Bỏ ghim quay lại theo dõi live nấc chọn & bấm ghim khi chưa chọn nấc an toàn... ");

        var vm = new ToolEditorViewModel();
        vm.IsRunningFolderFlow = true;

        // Chưa chọn nấc nào -> bấm ghim phải an toàn, không bật IsPinnedRecentSlot
        vm.SelectedRecentSlotIndex = -1;
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(!vm.IsPinnedRecentSlot, "Khi chưa chọn nấc nào, IsPinnedRecentSlot phải giữ false");
        Assert(vm.PinnedRecentSlotIndex == -1, "PinnedRecentSlotIndex phải là -1");

        // Chọn nấc #0 đang NG -> ghim -> sau đó đẩy OK -> bỏ ghim -> phải cập nhật về OK đang ở #0
        using var ngMat = new Mat(240, 320, MatType.CV_8UC3, new Scalar(0, 0, 255));
        using var okMat = new Mat(150, 200, MatType.CV_8UC3, new Scalar(0, 255, 0));

        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(vm.IsPinnedRecentSlot, "Phải ghim thành công");

        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        Assert(vm.RecentSlotPreviewImage is BitmapSource pinnedBmp && pinnedBmp.PixelWidth == 320,
            "Khi đang ghim vẫn phải giữ ảnh NG 320px");

        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(!vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == -1, "Sau khi bỏ ghim, cờ ghim phải tắt");
        // Khi bật mặc định tìm NG sau nấc chọn, #1 đang có NG nên preview hiển thị NG gần nhất (#1)
        Assert(vm.RecentSlotPreviewImage is BitmapSource nearestNgBmp && nearestNgBmp.PixelWidth == 320,
            "Khi bỏ ghim với checkbox bật, #1 vẫn đang NG nên preview hiển thị nấc #1 (320px)");

        // Khi tắt checkbox tìm NG sau nấc chọn -> quay về đúng ảnh OK 200px tại nấc #0
        vm.AutoFindNearestNgAfterSelectedSlot = false;
        Assert(vm.RecentSlotPreviewImage is BitmapSource liveBmp && liveBmp.PixelWidth == 200,
            "Khi tắt checkbox tìm NG sau nấc chọn, preview nấc #0 phải hiển thị đúng ảnh OK 200px tại #0");

        Console.WriteLine("PASSED");
    }

    private static void Test_08_ResetAndCloseJob_ClearsPinAndSlotPreviewState()
    {
        Console.Write("--- [8/8] Reset hàng đợi & CloseJob xóa sạch trạng thái ghim và preview nấc... ");

        var vm = new ToolEditorViewModel();
        vm.IsRunningFolderFlow = true;

        using var ngMat = new Mat(240, 320, MatType.CV_8UC3, new Scalar(0, 0, 255));
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.TogglePinRecentSlotCommand.Execute(null);

        Assert(vm.IsPinnedRecentSlot && vm.RecentSlotPreviewImage != null, "Phải có ảnh & ghim trước khi Reset");

        vm.ResetQueueAndCounters();
        Assert(!vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == -1, "Reset phải tắt ghim");
        Assert(vm.SelectedRecentSlotIndex == vm.GetJobStopPointSlotIndex(),
            $"Reset khi đang Chạy liên tục phải chọn về nấc Điểm dừng của Job ({vm.GetJobStopPointSlotIndex()}), thực tế {vm.SelectedRecentSlotIndex}");
        Assert(vm.RecentSlotPreviewImage == null, "Reset phải xóa RecentSlotPreviewImage");

        // Khi KHÔNG chạy liên tục -> Reset phải đặt SelectedRecentSlotIndex = -1
        vm.IsRunningFolderFlow = false;
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.ResetQueueAndCounters();
        Assert(vm.SelectedRecentSlotIndex == -1, "Reset khi không Chạy liên tục phải đặt SelectedRecentSlotIndex = -1");

        // Test CloseJob
        vm.IsRunningFolderFlow = true;
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(vm.IsPinnedRecentSlot && vm.RecentSlotPreviewImage != null, "Phải có ảnh & ghim trước khi CloseJob");

        vm.CloseJob();
        Assert(!vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == -1, "CloseJob phải tắt ghim");
        Assert(vm.SelectedRecentSlotIndex == -1, "CloseJob phải đặt SelectedRecentSlotIndex = -1");
        Assert(vm.RecentSlotPreviewImage == null, "CloseJob phải xóa RecentSlotPreviewImage");

        Console.WriteLine("PASSED");
    }

    private static void Test_09_AutoFindNearestNgCheckbox_IsDefaultChecked_AndPicksNearestNgAfterSelectedSlot()
    {
        Console.Write("--- [9/12] Checkbox mặc định Checked: chọn nấc OK nhưng có NG sau đó -> hiển thị nấc NG gần nhất... ");

        var vm = new ToolEditorViewModel();
        Assert(vm.AutoFindNearestNgAfterSelectedSlot, "Checkbox tìm NG sau nấc chọn phải mặc định là Checked (true)");
        vm.IsRunningFolderFlow = true;

        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
        using var ngOlderMat = new Mat(300, 410, MatType.CV_8UC3, new Scalar(0, 0, 220));
        using var ngNearerMat = new Mat(320, 460, MatType.CV_8UC3, new Scalar(0, 0, 255));

        // Đẩy vào luồng để có: #0=OK, #1=OK, #2=NG(460px), #3=OK, #4=NG(410px)
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngOlderMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngNearerMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

        // Chọn nấc 1 (index 0, hiện đang OK)
        vm.SelectRecentPartSlotCommand.Execute("0");

        Assert(vm.RecentSlotPreviewImage is BitmapSource bmp && bmp.PixelWidth == 460 && bmp.PixelHeight == 320,
            "Khi nấc #1 (index 0) đang OK, phải tự động lấy ảnh của nấc NG gần nhất sau #1 là nấc #3 (index 2, 460x320)");
        Assert(vm.RecentSlotPreviewTitleText.Contains("#3") && vm.RecentSlotPreviewTitleText.Contains("#1"),
            $"Tiêu đề preview phải ghi rõ đang hiển thị nấc #3 (NG sau #1), thực tế: '{vm.RecentSlotPreviewTitleText}'");

        // Đẩy thêm 1 con OK -> nấc #3 (index 2) trượt sang #4 (index 3), preview vẫn bám theo nấc NG gần nhất đó (#4)
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        Assert(vm.RecentSlotPreviewImage is BitmapSource bmpShifted && bmpShifted.PixelWidth == 460,
            "Khi nấc NG trượt sang #4 (index 3), preview vẫn giữ hiển thị ảnh NG gần nhất đó");
        Assert(vm.RecentSlotPreviewTitleText.Contains("#4"),
            $"Tiêu đề preview phải cập nhật sang #4, thực tế: '{vm.RecentSlotPreviewTitleText}'");

        Console.WriteLine("PASSED");
    }

    private static void Test_10_AutoFindNearestNgCheckbox_FallsBackToSelectedSlotWhenAll20AreOk()
    {
        Console.Write("--- [10/12] Khi cả 20 nấc đều đang OK -> quay về hiển thị preview của nấc được chọn... ");

        var vm = new ToolEditorViewModel();
        vm.IsRunningFolderFlow = true;

        using var ngMat = new Mat(300, 440, MatType.CV_8UC3, new Scalar(0, 0, 255));
        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));

        // Đẩy 1 NG rồi chọn nấc #0
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(vm.RecentSlotPreviewImage is BitmapSource ngBmp && ngBmp.PixelWidth == 440,
            "Ban đầu phải đang hiện NG 440px");

        // Đẩy 19 con OK -> con NG ở #19 (nấc cuối cùng), vẫn còn NG trong 20 nấc nên vẫn hiện NG 440px
        for (int i = 0; i < 19; i++)
        {
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        }
        Assert(vm.RecentSlotPreviewImage is BitmapSource stillNgBmp && stillNgBmp.PixelWidth == 440,
            "Khi NG vẫn còn ở nấc #19, preview vẫn phải hiển thị NG đó");

        // Đẩy con OK thứ 20 -> toàn bộ 20 nấc đều là OK! Phải quay về preview OK của nấc được chọn (#0, 240px)
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        Assert(vm.RecentPartsNgCount == 0 && vm.RecentPartsOkCount == 20, "Cả 20 nấc đều phải là OK");
        Assert(vm.RecentSlotPreviewImage is BitmapSource okBmp && okBmp.PixelWidth == 240 && okBmp.PixelHeight == 180,
            "Khi cả 20 nấc đều OK, phải quay lại hiển thị preview của nấc được chọn #0 (240x180)");

        Console.WriteLine("PASSED");
    }

    private static void Test_11_AutoFindNearestNgCheckbox_IgnoresNgBeforeSelectedSlot_OnlyLooksAtOrAfter()
    {
        Console.Write("--- [11/12] Chỉ xét nấc được chọn hoặc các nấc SAU nấc được chọn (bỏ qua NG ở nấc trước đó)... ");

        var vm = new ToolEditorViewModel();
        vm.IsRunningFolderFlow = true;

        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
        using var ngBeforeMat = new Mat(300, 480, MatType.CV_8UC3, new Scalar(0, 0, 255));
        using var ngAfterMat = new Mat(340, 520, MatType.CV_8UC3, new Scalar(0, 0, 200));

        // Đẩy để có: #0=OK, #1=NG_before(480px), #2=OK, #3=OK, #4=OK
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngBeforeMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

        // Chọn nấc #3 (các nấc #3, #4 đều OK; chỉ #1 trước #3 là NG)
        vm.SelectRecentPartSlotCommand.Execute("3");
        Assert(vm.RecentSlotPreviewImage is BitmapSource okAt3 && okAt3.PixelWidth == 240,
            "Khi chỉ có NG trước nấc #3 (#1) và từ #3 trở về sau đều OK, phải hiển thị đúng preview nấc #3 (240px)");

        // Đẩy thêm để có NG_after(520px) ở nấc #5 (sau nấc #3):
        // Tạo trực tiếp trạng thái: push NG_after rồi đẩy 5 OK cho trượt tới #5
        vm.ResetRecentPartsHistory();
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngAfterMat);
        for (int i = 0; i < 5; i++) vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        // Lúc này #0..#4=OK, #5=NG_after(520px)
        vm.SelectRecentPartSlotCommand.Execute("3");
        Assert(vm.RecentSlotPreviewImage is BitmapSource ngAt5 && ngAt5.PixelWidth == 520,
            "Khi có NG ở nấc #5 (sau nấc #3), phải tự động hiển thị ảnh NG tại nấc #5 (520px)");

        Console.WriteLine("PASSED");
    }

    private static void Test_12_AutoFindNearestNgCheckbox_ToggleOnOff_UpdatesPreviewAndInteractsWithPin()
    {
        Console.Write("--- [12/12] Bật/Tắt checkbox cập nhật preview tức thì & kết hợp chuẩn với nút Ghim... ");

        var vm = new ToolEditorViewModel();
        vm.IsRunningFolderFlow = true;

        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
        using var ngMat = new Mat(310, 470, MatType.CV_8UC3, new Scalar(0, 0, 255));

        // #0=OK, #1=OK, #2=NG(470px)
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(vm.RecentSlotPreviewImage is BitmapSource bOn && bOn.PixelWidth == 470,
            "Checkbox bật -> chọn #0 phải thấy NG ở #2 (470px)");

        // Tắt checkbox -> lập tức chuyển về đúng con hàng OK tại #0 (240px)
        vm.AutoFindNearestNgAfterSelectedSlot = false;
        Assert(vm.RecentSlotPreviewImage is BitmapSource bOff && bOff.PixelWidth == 240,
            "Tắt checkbox -> phải lập tức chỉ hiển thị đúng con hàng ở nấc #0 (240px)");

        // Bật lại checkbox -> lập tức tìm lại NG gần nhất ở #2 (470px)
        vm.AutoFindNearestNgAfterSelectedSlot = true;
        Assert(vm.RecentSlotPreviewImage is BitmapSource bReOn && bReOn.PixelWidth == 470,
            "Bật lại checkbox -> phải lập tức hiển thị lại NG ở #2 (470px)");

        // Bấm Ghim nấc #0 khi đang hiển thị NG #2 -> giữ chặt ảnh NG 470px kể cả sau khi đẩy 25 con OK (all 20 OK)
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == 0, "Phải ghim được nấc #0");
        for (int i = 0; i < 25; i++) vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

        Assert(vm.RecentPartsNgCount == 0, "Toàn bộ 20 nấc đã toàn OK");
        Assert(vm.RecentSlotPreviewImage is BitmapSource bPinned && bPinned.PixelWidth == 470,
            "Vì đã bấm Ghim, ảnh NG 470px vẫn phải được giữ cố định dù 20 nấc đã toàn OK!");

        Console.WriteLine("PASSED");
    }

    private static void Test_13_Recent20SlotsBar_Numbered1To20LeftToRight_WithReadableForeground()
    {
        Console.Write("--- [13/13] Thanh 20 nấc đánh số 1..20 từ trái sang phải, màu chữ tương phản theo trạng thái... ");

        string xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        var styleElement = doc.Descendants()
            .FirstOrDefault(el => el.Name.LocalName == "Style" && string.Equals((string?)el.Attribute(xNs + "Key"), "RecentSlotButtonStyle", StringComparison.Ordinal));
        Assert(styleElement is not null, "Phải tìm thấy RecentSlotButtonStyle trong ToolEditorView.xaml");

        var slotButtonElements = doc.Descendants()
            .Where(el => el.Name.LocalName == "Button"
                         && string.Equals((string?)el.Attribute("Style"), "{StaticResource RecentSlotButtonStyle}", StringComparison.Ordinal))
            .ToList();
        Assert(slotButtonElements.Count == 20, $"ToolEditorView.xaml phải có đúng 20 nút nấc, thực tế: {slotButtonElements.Count}");

        for (int i = 0; i < 20; i++)
        {
            var el = slotButtonElements[i];
            Assert(string.Equals((string?)el.Attribute("Content"), (i + 1).ToString(), StringComparison.Ordinal),
                $"XAML nấc thứ {i} phải có Content='{i + 1}', thực tế: '{(string?)el.Attribute("Content")}'");
            Assert(string.Equals((string?)el.Attribute("CommandParameter"), i.ToString(), StringComparison.Ordinal),
                $"XAML nấc {i + 1} phải giữ CommandParameter='{i}', thực tế: '{(string?)el.Attribute("CommandParameter")}'");
        }

        // Dựng live Style từ ToolEditorView.xaml + bind với ToolEditorViewModel thật trên STA Window để kiểm chứng Foreground & Trigger
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var styleXml = new XElement(styleElement!);
                styleXml.SetAttributeValue("xmlns", "http://schemas.microsoft.com/winfx/2006/xaml/presentation");
                styleXml.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
                styleXml.SetAttributeValue(XNamespace.Xmlns + "vm", "clr-namespace:VisionInspectionApp.UI.ViewModels;assembly=VisionInspectionApp.UI");
                styleXml.Attribute(xNs + "Key")?.Remove();

                var liveStyle = (Style)XamlReader.Parse(styleXml.ToString());

                var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };
                var mutedBrush = new SolidColorBrush(Color.FromRgb(120, 120, 120));
                mutedBrush.Freeze();

                var panel = new StackPanel { Orientation = Orientation.Horizontal };
                panel.Resources["TextMutedBrush"] = mutedBrush;

                var buttons = new List<Button>(20);
                for (int i = 0; i < 20; i++)
                {
                    var btn = new Button
                    {
                        Content = (string?)slotButtonElements[i].Attribute("Content"),
                        CommandParameter = (string?)slotButtonElements[i].Attribute("CommandParameter"),
                        Style = liveStyle
                    };
                    btn.SetBinding(Button.BackgroundProperty, new Binding($"RecentPartSlot{i}Bg"));
                    btn.SetBinding(Button.BorderBrushProperty, new Binding($"RecentPartSlot{i}Border"));
                    btn.SetBinding(FrameworkElement.ToolTipProperty, new Binding($"RecentPartSlot{i}ToolTip"));
                    btn.SetBinding(System.Windows.Controls.Primitives.ButtonBase.CommandProperty, new Binding(nameof(ToolEditorViewModel.SelectRecentPartSlotCommand)));
                    panel.Children.Add(btn);
                    buttons.Add(btn);
                }

                var win = new System.Windows.Window
                {
                    DataContext = vm,
                    Content = panel,
                    Width = 480,
                    Height = 80,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None
                };
                win.Show();
                try
                {
                    for (int i = 0; i < 20; i++)
                    {
                        var btn = buttons[i];
                        Assert(Equals(btn.Content?.ToString(), (i + 1).ToString()), $"Nấc {i} phải hiển thị '{i + 1}'");
                        Assert(btn.Width >= 17, $"Nấc {i + 1} phải đủ rộng cho 2 chữ số (Width >= 17), thực tế: {btn.Width}");
                        Assert(ReferenceEquals(btn.Background, ToolEditorViewModel.EmptySlotBrush), $"Ban đầu nấc {i + 1} phải là EmptySlotBrush");
                        Assert(Equals(btn.Foreground, mutedBrush), $"Nấc trống {i + 1} phải dùng TextMutedBrush");
                    }

                    // Đẩy 1 NG rồi 1 OK -> mới nhất (nấc 1) = OK, nấc 2 = NG, nấc 3 = Empty
                    using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
                    using var ngMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 0, 255));
                    vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
                    vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);

                    Assert(ReferenceEquals(buttons[0].Background, ToolEditorViewModel.OkSlotBrush), "Nấc 1 phải có nền OK");
                    Assert(Equals(buttons[0].Foreground, Brushes.White), "Nấc 1 (OK) phải có chữ trắng tương phản cao");
                    Assert(ReferenceEquals(buttons[1].Background, ToolEditorViewModel.NgSlotBrush), "Nấc 2 phải có nền NG");
                    Assert(Equals(buttons[1].Foreground, Brushes.White), "Nấc 2 (NG) phải có chữ trắng tương phản cao");
                    Assert(ReferenceEquals(buttons[2].Background, ToolEditorViewModel.EmptySlotBrush), "Nấc 3 vẫn trống");
                    Assert(Equals(buttons[2].Foreground, mutedBrush), "Nấc 3 trống phải giữ chữ TextMutedBrush");

                    // Click nút số "2" (CommandParameter="1") phải chọn đúng index 1
                    buttons[1].Command.Execute(buttons[1].CommandParameter);
                    Assert(vm.SelectedRecentSlotIndex == 1, $"Click nút số 2 phải chọn index 1, thực tế: {vm.SelectedRecentSlotIndex}");

                    Assert(vm.RecentPartSlot0ToolTip.Contains("Nấc 1"), $"Tooltip nấc 0 phải ghi 'Nấc 1', thực tế: {vm.RecentPartSlot0ToolTip}");
                    Assert(vm.RecentPartSlot1ToolTip.Contains("Nấc 2"), $"Tooltip nấc 1 phải ghi 'Nấc 2', thực tế: {vm.RecentPartSlot1ToolTip}");
                    Assert(vm.RecentPartSlot19ToolTip.Contains("Nấc 20"), $"Tooltip nấc 19 phải ghi 'Nấc 20', thực tế: {vm.RecentPartSlot19ToolTip}");
                }
                finally
                {
                    win.Close();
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

        if (staEx is not null)
            throw new Exception(staEx.Message, staEx);

        Console.WriteLine("PASSED");
    }

    private static void Test_14_SlotIndexDisplay_Synced1To20_ForBarTitleAndStatus()
    {
        Console.Write("--- [14/14] Đồng bộ đánh số 1..20 giữa thanh nấc và tiêu đề/trạng thái hiển thị (#1..#20)... ");

        var vm = new ToolEditorViewModel();
        Assert(vm.RecentSlotEmptyHintText.Contains("1–20") && !vm.RecentSlotEmptyHintText.Contains("0–19"),
            $"Gợi ý ban đầu phải ghi (1–20), thực tế: '{vm.RecentSlotEmptyHintText}'");
        vm.IsRunningFolderFlow = true;
        Assert(vm.SelectedRecentSlotIndex == 7 && vm.RecentSlotPreviewTitleText.Contains("Nấc #8"),
            $"Khi bắt đầu chạy liên tục mặc định Điểm dừng=8, preview phải tự chọn Nấc #8, thực tế: idx={vm.SelectedRecentSlotIndex}, title='{vm.RecentSlotPreviewTitleText}'");

        // 1. Khi chưa có dữ liệu: click nút số 1 (param "0") và nút số 12 (param "11")
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(vm.RecentSlotPreviewTitleText.Contains("Nấc #1") && !vm.RecentSlotPreviewTitleText.Contains("#0"),
            $"Click nấc 1 trống phải hiện #1 (không hiện #0), thực tế: '{vm.RecentSlotPreviewTitleText}'");
        Assert(vm.RecentSlotEmptyHintText.Contains("#1") && !vm.RecentSlotEmptyHintText.Contains("#0"),
            $"EmptyHint nấc 1 phải hiện #1, thực tế: '{vm.RecentSlotEmptyHintText}'");
        Assert(vm.StatusBarText.Contains("#1") && !vm.StatusBarText.Contains("#0"),
            $"StatusBar nấc 1 phải hiện #1, thực tế: '{vm.StatusBarText}'");

        vm.SelectRecentPartSlotCommand.Execute("11");
        Assert(vm.RecentSlotPreviewTitleText.Contains("Nấc #12") && !vm.RecentSlotPreviewTitleText.Contains("#11"),
            $"Click nấc 12 trống phải hiện #12 (không hiện #11), thực tế: '{vm.RecentSlotPreviewTitleText}'");
        Assert(vm.RecentSlotEmptyHintText.Contains("#12") && !vm.RecentSlotEmptyHintText.Contains("#11"),
            $"EmptyHint nấc 12 phải hiện #12, thực tế: '{vm.RecentSlotEmptyHintText}'");

        // 2. Khi có 1 NG ở index 14 (nấc #15) và các nấc còn lại đến #1..#14 là OK
        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
        using var ngMat = new Mat(300, 420, MatType.CV_8UC3, new Scalar(0, 0, 255));
        vm.PushRecentPartInspectionResult(new InspectionResult { Pass = false }, ngMat);
        for (int i = 0; i < 14; i++)
        {
            vm.PushRecentPartInspectionResult(new InspectionResult { Pass = true }, okMat);
        }

        // Tắt tự tìm NG để kiểm tra đúng từng nấc 1 và nấc 12
        vm.AutoFindNearestNgAfterSelectedSlot = false;
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(vm.RecentSlotPreviewTitleText.Contains("Nấc #1 ") && !vm.RecentSlotPreviewTitleText.Contains("#0"),
            $"Click nấc 1 có dữ liệu phải hiện Nấc #1, thực tế: '{vm.RecentSlotPreviewTitleText}'");
        Assert(vm.StatusBarText.Contains("#1") && !vm.StatusBarText.Contains("#0"),
            $"StatusBar khi xem nấc 1 phải hiện #1, thực tế: '{vm.StatusBarText}'");

        vm.SelectRecentPartSlotCommand.Execute("11");
        Assert(vm.RecentSlotPreviewTitleText.Contains("Nấc #12 ") && !vm.RecentSlotPreviewTitleText.Contains("#11"),
            $"Click nấc 12 có dữ liệu phải hiện Nấc #12, thực tế: '{vm.RecentSlotPreviewTitleText}'");
        Assert(vm.StatusBarText.Contains("#12") && !vm.StatusBarText.Contains("#11"),
            $"StatusBar khi xem nấc 12 phải hiện #12, thực tế: '{vm.StatusBarText}'");

        // 3. Bật lại tìm NG sau nấc & ghim nấc 12 (NG đang ở index 14 => nấc #15)
        vm.AutoFindNearestNgAfterSelectedSlot = true;
        vm.TogglePinRecentSlotCommand.Execute(null);
        Assert(vm.RecentSlotPreviewTitleText.Contains("#12") && vm.RecentSlotPreviewTitleText.Contains("#15")
               && !vm.RecentSlotPreviewTitleText.Contains("#11") && !vm.RecentSlotPreviewTitleText.Contains("#14"),
            $"Ghim nấc 12 với NG ở 15 phải hiện #12 -> #15, thực tế: '{vm.RecentSlotPreviewTitleText}'");
        Assert(vm.StatusBarText.Contains("#12") && vm.StatusBarText.Contains("#15")
               && !vm.StatusBarText.Contains("#11") && !vm.StatusBarText.Contains("#14"),
            $"StatusBar khi ghim nấc 12 phải hiện #12 và #15, thực tế: '{vm.StatusBarText}'");

        // 4. Chế độ dừng máy (xem lịch sử ở preview chính) cũng phải đồng bộ #1..#20
        vm.IsRunningFolderFlow = false;
        vm.SelectRecentPartSlotCommand.Execute("19"); // nấc 20 đang trống
        Assert(vm.StatusBarText.Contains("#20") && !vm.StatusBarText.Contains("#19"),
            $"Khi dừng, click nấc 20 trống phải hiện #20, thực tế: '{vm.StatusBarText}'");

        vm.SelectRecentPartSlotCommand.Execute("11"); // nấc 12 có dữ liệu
        Assert(vm.HistoricalViewingStatusText.Contains("#12") && !vm.HistoricalViewingStatusText.Contains("#11"),
            $"HistoricalViewingStatusText nấc 12 phải hiện #12, thực tế: '{vm.HistoricalViewingStatusText}'");
        Assert(vm.StatusBarText.Contains("#12") && !vm.StatusBarText.Contains("#11"),
            $"StatusBarText khi xem lại nấc 12 phải hiện #12, thực tế: '{vm.StatusBarText}'");

        Console.WriteLine("PASSED");
    }

    private static void Test_15_ContinuousSummaryPanelAboveToolbar_LayoutCountsStatusAndTiming()
    {
        Console.Write("--- [15/15] Khối 1/10 trên toolbar preview: ẩn dòng kết quả cũ & đủ OK/NG to, Tổng kiểm/OK/NG, tốc độ, tổng ms... ");

        // 1. Kiểm tra XAML layout của cột 4
        string xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        var rowDebugResults = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "RowDefinition" && string.Equals((string?)el.Attribute(xNs + "Name"), "RowDebugResults", StringComparison.Ordinal));
        Assert(rowDebugResults is not null, "Phải tìm thấy RowDebugResults trong ToolEditorView.xaml");
        Assert(string.Equals((string?)rowDebugResults!.Attribute("MinHeight"), "{Binding DebugResultsMinHeight}", StringComparison.Ordinal),
            "RowDebugResults phải bind MinHeight='{Binding DebugResultsMinHeight}' để ẩn hoàn toàn về 0 khi chạy liên tục");

        var splitterDebugRows = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "GridSplitter" && string.Equals((string?)el.Attribute(xNs + "Name"), "SplitterDebugRows", StringComparison.Ordinal));
        Assert(splitterDebugRows is not null && string.Equals((string?)splitterDebugRows.Attribute("Visibility"), "Collapsed", StringComparison.Ordinal),
            "SplitterDebugRows phải ẩn (Collapsed) vì không còn chia đôi 2 hàng");

        var summaryPanel = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "Border" && string.Equals((string?)el.Attribute(xNs + "Name"), "ContinuousSlotSummaryPanel", StringComparison.Ordinal));
        Assert(summaryPanel is not null, "Phải có khối ContinuousSlotSummaryPanel trong cột 4");
        Assert(string.Equals((string?)summaryPanel!.Attribute("Grid.Row"), "0", StringComparison.Ordinal),
            "Khối ContinuousSlotSummaryPanel phải nằm ở Grid.Row='0' (trên toolbar)");

        var rowSummaryDef = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "RowDefinition" && string.Equals((string?)el.Attribute(xNs + "Name"), "RowSlotSummaryPanel", StringComparison.Ordinal));
        var rowImageDef = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "RowDefinition" && string.Equals((string?)el.Attribute(xNs + "Name"), "RowSlotPreviewImage", StringComparison.Ordinal));
        Assert(rowSummaryDef is not null && string.Equals((string?)rowSummaryDef.Attribute("Height"), "1*", StringComparison.Ordinal),
            "RowSlotSummaryPanel phải có Height='1*' (tỉ lệ 1/10)");
        Assert(rowImageDef is not null && string.Equals((string?)rowImageDef.Attribute("Height"), "9*", StringComparison.Ordinal),
            "RowSlotPreviewImage phải có Height='9*' (tỉ lệ 9/10)");

        string rawXaml = File.ReadAllText(xamlPath);
        Assert(rawXaml.Contains("RecentSlotSummaryStatusText"), "XAML phải bind RecentSlotSummaryStatusText");
        Assert(rawXaml.Contains("ProcessedImageCount"), "XAML phải bind ProcessedImageCount (Tổng kiểm)");
        Assert(rawXaml.Contains("ContinuousOkCount"), "XAML phải bind ContinuousOkCount (Tổng OK)");
        Assert(rawXaml.Contains("ContinuousNgCount"), "XAML phải bind ContinuousNgCount (Tổng NG)");
        Assert(rawXaml.Contains("ContinuousNgRateText"), "XAML phải bind ContinuousNgRateText (Tỷ lệ NG)");
        Assert(rawXaml.Contains("InstantaneousSpeedText"), "XAML phải bind InstantaneousSpeedText (Tốc độ tức thời)");
        Assert(rawXaml.Contains("LatestContinuousTotalTimeMsText"), "XAML phải bind LatestContinuousTotalTimeMsText (Thời gian ms)");

        var statusTxtEl = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "TextBlock" && string.Equals((string?)el.Attribute(xNs + "Name"), "TxtContinuousSlotStatus", StringComparison.Ordinal));
        Assert(statusTxtEl is not null && double.TryParse((string?)statusTxtEl.Attribute("FontSize"), out double statusFs) && statusFs >= 30,
            "TxtContinuousSlotStatus phải hiển thị thật to (FontSize >= 30)");

        // 2. Kiểm tra runtime ViewModel: OK/NG của nấc chọn + bộ đếm Tổng kiểm / Tổng OK / Tổng NG / Tỷ lệ NG + thời gian ms gần nhất + tốc độ
        var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };
        Assert(vm.RecentSlotSummaryStatusText == "--", $"Ban đầu chưa chọn nấc phải là '--', thực tế: '{vm.RecentSlotSummaryStatusText}'");
        Assert(vm.ProcessedImageCount == 0 && vm.ContinuousOkCount == 0 && vm.ContinuousNgCount == 0,
            "Ban đầu bộ đếm Tổng kiểm / OK / NG phải bằng 0");
        Assert(vm.ContinuousNgRateText == "0.0%",
            $"Ban đầu ContinuousNgRateText phải là '0.0%', thực tế: '{vm.ContinuousNgRateText}'");
        Assert(vm.LatestContinuousTotalTimeMsText == "0.0",
            $"Ban đầu LatestContinuousTotalTimeMsText phải là '0.0', thực tế: '{vm.LatestContinuousTotalTimeMsText}'");

        using var okMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(0, 200, 0));
        using var ngMat = new Mat(220, 320, MatType.CV_8UC3, new Scalar(0, 0, 255));

        void PushContinuous(bool pass, int totalMs)
        {
            var res = new InspectionResult { Pass = pass };
            res.Timings.TotalMs = totalMs;
            vm.PushRecentPartInspectionResult(res, pass ? okMat : ngMat);
            vm.RecordContinuousPartCompleted(res, updateStatsNow: true);
        }

        // Đẩy theo thứ tự: NG(24), OK(12), OK(15), OK(18), NG(31)
        // Thanh 20 nấc (mới nhất ở trái #1 = index 0): #1=NG(31), #2=OK(18), #3=OK(15), #4=OK(12), #5=NG(24)
        PushContinuous(false, 24);
        Thread.Sleep(5);
        PushContinuous(true, 12);
        Thread.Sleep(5);
        PushContinuous(true, 15);
        Thread.Sleep(5);
        PushContinuous(true, 18);
        Thread.Sleep(5);
        PushContinuous(false, 31);

        Assert(vm.ProcessedImageCount == 5, $"Tổng kiểm phải bằng 5, thực tế: {vm.ProcessedImageCount}");
        Assert(vm.ContinuousOkCount == 3, $"Tổng OK phải bằng 3, thực tế: {vm.ContinuousOkCount}");
        Assert(vm.ContinuousNgCount == 2, $"Tổng NG phải bằng 2, thực tế: {vm.ContinuousNgCount}");
        Assert(vm.ContinuousNgRateText == "40.0%",
            $"Tỷ lệ NG (2/5) phải là '40.0%', thực tế: '{vm.ContinuousNgRateText}'");
        Assert(vm.LatestContinuousTotalTimeMsText == "31.0",
            $"Thời gian kiểm tra tổng của con hàng gần nhất phải là '31.0', thực tế: '{vm.LatestContinuousTotalTimeMsText}'");
        Assert(vm.InstantaneousSpeedText != "0.0",
            $"Tốc độ tức thời phải > 0 khi liên tục có hàng hoàn thành, thực tế: '{vm.InstantaneousSpeedText}'");

        // Chọn nấc 1 (index 0) -> con hàng NG vừa chạy
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(vm.RecentSlotSummaryStatusText == "NG", $"Nấc #1 phải hiện 'NG', thực tế: '{vm.RecentSlotSummaryStatusText}'");
        Assert(ReferenceEquals(vm.RecentSlotSummaryForegroundBrush, ToolEditorViewModel.NgSlotBrush),
            "Nấc #1 (NG) phải dùng NgSlotBrush");

        // Tắt tự tìm NG & chọn nấc 3 (index 2, OK) -> phải hiện OK màu xanh
        vm.AutoFindNearestNgAfterSelectedSlot = false;
        vm.SelectRecentPartSlotCommand.Execute("2");
        Assert(vm.RecentSlotSummaryStatusText == "OK", $"Nấc #3 (OK) phải hiện 'OK', thực tế: '{vm.RecentSlotSummaryStatusText}'");
        Assert(ReferenceEquals(vm.RecentSlotSummaryForegroundBrush, ToolEditorViewModel.OkSlotBrush),
            "Nấc #3 (OK) phải dùng OkSlotBrush");

        // Chọn nấc trống #10 (index 9) -> phải hiện '--'
        vm.SelectRecentPartSlotCommand.Execute("9");
        Assert(vm.RecentSlotSummaryStatusText == "--", $"Nấc #10 trống phải hiện '--', thực tế: '{vm.RecentSlotSummaryStatusText}'");

        // Khi Reset hoặc Dừng chạy liên tục -> bộ đếm về 0
        vm.ResetQueueAndCounters();
        Assert(vm.ProcessedImageCount == 0 && vm.ContinuousOkCount == 0 && vm.ContinuousNgCount == 0,
            "ResetQueueAndCounters phải đưa Tổng kiểm / OK / NG về 0");
        Assert(vm.ContinuousNgRateText == "0.0%",
            "ResetQueueAndCounters phải đưa ContinuousNgRateText về '0.0%'");
        Assert(vm.LatestContinuousTotalTimeMsText == "0.0",
            "ResetQueueAndCounters phải đưa LatestContinuousTotalTimeMsText về '0.0'");
        Assert(vm.RecentSlotSummaryStatusText == "--",
            "ResetQueueAndCounters phải đưa trạng thái nấc về '--'");

        Console.WriteLine("PASSED");
    }

    private static void Test_16_RightSlotPreview_DirectOverlaysMatchLeftPreview_NeverLoadsImageOutputFile()
    {
        Console.Write("--- [16/18] Preview 20 nấc dựng đầy đủ overlay trực tiếp theo pose lịch sử & không đọc file ImageOutput... ");

        var tempDiskFile = Path.Combine(Path.GetTempPath(), $"vision_slot_direct_overlay_{Guid.NewGuid():N}.png");
        try
        {
            using (var fakeBurned = new Mat(500, 700, MatType.CV_8UC3, new Scalar(255, 0, 255)))
            {
                Cv2.ImWrite(tempDiskFile, fakeBurned);
            }

            var config = new VisionConfig
            {
                PixelsPerMm = 10.0,
                Origin = new PointDefinition
                {
                    Name = "Origin",
                    SearchRoi = new Roi { X = 10, Y = 10, Width = 200, Height = 200 },
                    TemplateRoi = new Roi { X = 40, Y = 40, Width = 60, Height = 60 },
                    WorldPosition = new Point2dModel { X = 70, Y = 70 }
                }
            };
            config.Points.Add(new PointDefinition
            {
                Name = "P1",
                SearchRoi = new Roi { X = 120, Y = 80, Width = 50, Height = 50 }
            });
            config.Lines.Add(new LineToolDefinition
            {
                Name = "L1",
                SearchRoi = new Roi { X = 200, Y = 100, Width = 80, Height = 30 }
            });
            config.Lines.Add(new LineToolDefinition
            {
                Name = "L2",
                SearchRoi = new Roi { X = 200, Y = 200, Width = 80, Height = 30 }
            });
            config.SegmentLineDistances.Add(new SegmentLineDistance
            {
                Name = "SLD1",
                LineA = "L1",
                LineB = "L2",
                Nominal = 10.0,
                TolerancePlus = 1.0,
                ToleranceMinus = -1.0
            });
            config.BlobDetections.Add(new BlobDetectionDefinition
            {
                Name = "B1",
                InspectRoi = new Roi { X = 280, Y = 150, Width = 80, Height = 80 },
                MaxAllowedBlobs = 0
            });
            config.SurfaceCompares.Add(new SurfaceCompareDefinition
            {
                Name = "SC1",
                InspectRoi = new Roi { X = 380, Y = 150, Width = 100, Height = 100 }
            });

            var vm = new ToolEditorViewModel();
            vm.InitializeWithConfig(config);
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_origin", Type = "Origin", RefName = "Origin" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_p1", Type = "Point", RefName = "P1" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_l1", Type = "Line", RefName = "L1" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_l2", Type = "Line", RefName = "L2" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_sld1", Type = "SegmentLineDistance", RefName = "SLD1" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_b1", Type = "BlobDetection", RefName = "B1" });
            vm.Nodes.Add(new ToolGraphNodeViewModel { Id = "n_sc1", Type = "SurfaceCompare", RefName = "SC1" });
            vm.IsRunningFolderFlow = true;
            vm.ShowRoisInSelectedPreview = true;
            vm.ShowRoisInFinalPreview = true;

            // Thiết lập _lastRun giả lập một pose Origin khác hoàn toàn ở (500, 500) để chứng minh
            // preview 20 nấc KHÔNG bị nhiễm pose của frame live hiện tại.
            var liveRun = new InspectionResult { Pass = true };
            liveRun.Origin = new PointMatchResult("Origin", new Point2d(500, 500), new OpenCvSharp.Rect(470, 470, 60, 60), 0.99, 0.7, true, 15.0);
            typeof(ToolEditorViewModel)
                .GetField("_lastRun", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(vm, liveRun);

            // Con hàng lịch sử có Origin tại (170, 170) — dịch (+100, +100) so với teach (70, 70), góc 0°
            var histResult = new InspectionResult { Pass = false };
            histResult.Origin = new PointMatchResult("Origin", new Point2d(170, 170), new OpenCvSharp.Rect(140, 140, 60, 60), 0.95, 0.7, true, 0.0);
            histResult.Points.Add(new PointMatchResult("P1", new Point2d(245, 205), new OpenCvSharp.Rect(230, 190, 30, 30), 0.91, 0.7, true, 0.0));
            histResult.Lines.Add(new LineDetectResult("L1", new Point2d(300, 200), new Point2d(380, 200), 80.0, true));
            histResult.Lines.Add(new LineDetectResult("L2", new Point2d(300, 300), new Point2d(380, 300), 80.0, true));
            histResult.SegmentLineDistances.Add(new SegmentDistanceResult("SLD1", "L1", "L2", 10.0, 10.0, 1.0, -1.0, true, new Point2d(340, 200), new Point2d(340, 300)));
            histResult.Angles.Add(new AngleResult("Ang1", "L1", "L2", 90.0, 90.0, 2.0, -2.0, true, true, new Point2d(300, 250), new Point2d(1, 0), new Point2d(0, 1)));
            histResult.BlobDetections.Add(new BlobDetectionResult(
                "B1",
                1,
                new List<BlobInfo> { new(new OpenCvSharp.Rect(390, 260, 20, 20), new Point2d(400, 270), 300.0) },
                Pass: false,
                MaxAllowedBlobs: 0));
            histResult.SurfaceCompares.Add(new SurfaceCompareResult(
                "SC1",
                1,
                120.0,
                new List<SurfaceCompareDefect> { new(new OpenCvSharp.Rect(500, 270, 15, 12), 0.0, new Point2d(507.5, 276.0), 120.0) },
                Pass: false));
            histResult.ImageOutputs.Add(new ImageOutputResult("IO1", true, tempDiskFile, ""));

            using var rawNgMat = new Mat(600, 800, MatType.CV_8UC3, new Scalar(25, 25, 25));
            vm.PushRecentPartInspectionResult(histResult, rawNgMat);
            vm.SelectRecentPartSlotCommand.Execute("0");

            Assert(vm.RecentSlotPreviewImage is BitmapSource bmp && bmp.PixelWidth == 800 && bmp.PixelHeight == 600,
                $"Phải hiển thị đúng ảnh RAM 800x600 (tuyệt đối không load file ImageOutput 700x500), thực tế: {vm.RecentSlotPreviewImage}");
            Assert(string.Equals(vm.GetRecentPartSlotItem(0)?.SavedImagePath, tempDiskFile, StringComparison.OrdinalIgnoreCase),
                "SavedImagePath vẫn phải được giữ nguyên để nút Mở ảnh hoạt động");

            var overlays = vm.RecentSlotOverlayItems;
            Assert(overlays.OfType<OverlayPointItem>().Any(p => p.Label != null && p.Label.Contains("Origin:")),
                "Phải có overlay Origin");
            Assert(overlays.OfType<OverlayPointItem>().Any(p => p.Label == "P1"),
                "Phải có overlay Point P1");
            Assert(overlays.OfType<OverlayLineItem>().Any(l => l.Label != null && l.Label.Contains("SLD1")),
                "Phải có overlay SegmentLineDistance SLD1");
            Assert(overlays.OfType<OverlayLineItem>().Any(l => l.Label == "L2 (Inf)"),
                "Phải có overlay đường vô hạn của SegmentLineDistance theo kích thước ảnh lịch sử");
            Assert(overlays.OfType<OverlayPointItem>().Any(p => p.Label != null && p.Label.StartsWith("Ang1:") && p.Label.Contains("°") && !p.Label.Contains("∩┐╜")),
                "Phải có overlay Angle Ang1 dùng ký tự độ ° chuẩn");
            Assert(overlays.OfType<OverlayRectItem>().Any(r => r.Width == 20 && r.Height == 20 && ReferenceEquals(r.Stroke, Brushes.Red)),
                "Phải có overlay viền đỏ bounding box của BlobDetection NG");
            Assert(!overlays.OfType<OverlayPointItem>().Any(p => Math.Abs(p.X - 400) < 0.5 && Math.Abs(p.Y - 270) < 0.5 && string.IsNullOrEmpty(p.Label)),
                "Không được vẽ chấm tròn tâm đè lên blob NG trong preview 20 nấc");
            var blobLabel = overlays.OfType<OverlayPointItem>().FirstOrDefault(p => p.Label == "B1 (300px)");
            Assert(blobLabel != null && Math.Abs(blobLabel.X - 384) <= 2 && Math.Abs(blobLabel.Y - 254) <= 2 && ReferenceEquals(blobLabel.Stroke, Brushes.Red),
                $"Nhãn BlobDetection NG phải gọn 'B1 (300px)', màu đỏ và bám pose lịch sử (~384,254), thực tế: '{blobLabel?.Label}' tại {blobLabel?.X},{blobLabel?.Y}, stroke={blobLabel?.Stroke}");

            // SurfaceCompare NG chỉ vẽ đúng khung màu Đỏ tại vị trí lỗi (tuyệt đối không vẽ trùng DeepSkyBlue đè lên)
            var scDefectRects = overlays.OfType<OverlayRectItem>()
                .Where(r => r.X == 500 && r.Y == 270 && r.Width == 15 && r.Height == 12)
                .ToList();
            Assert(scDefectRects.Count == 1 && ReferenceEquals(scDefectRects[0].Stroke, Brushes.Red),
                $"Khuyết tật SurfaceCompare phải chỉ vẽ 1 khung Brushes.Red (không vẽ trùng DeepSkyBlue), count={scDefectRects.Count}, stroke={scDefectRects.FirstOrDefault()?.Stroke}");
            Assert(!overlays.OfType<OverlayPointItem>().Any(p => ReferenceEquals(p.Stroke, Brushes.DeepSkyBlue) && Math.Abs(p.X - 507.5) < 1 && Math.Abs(p.Y - 276.0) < 1),
                "Không được vẽ chấm tròn DeepSkyBlue đè lên tâm lỗi SurfaceCompare");

            // Kiểm tra nhãn SurfaceCompare NG gọn dạng "SC1 (120px)" đặt theo pose lịch sử (380+100=480, 150+100=250) chứ KHÔNG theo live pose (500,500)
            var scLabel = overlays.OfType<OverlayPointItem>().FirstOrDefault(p => p.Label == "SC1 (120px)");
            Assert(scLabel != null && Math.Abs(scLabel.X - 484) <= 2 && Math.Abs(scLabel.Y - 254) <= 2 && ReferenceEquals(scLabel.Stroke, Brushes.Red),
                $"Nhãn SurfaceCompare NG phải gọn 'SC1 (120px)', màu đỏ và bám pose lịch sử (~484,254), thực tế: '{scLabel?.Label}' tại {scLabel?.X},{scLabel?.Y}, stroke={scLabel?.Stroke}");

            // Preview 20 nấc KHÔNG hiển thị các ROI cấu hình (Origin S/T, P1 S, L1 S, B1 InspectRoi, SC1 InspectRoi) dù preview bên trái đang bật Show ROI
            Assert(!overlays.OfType<OverlayRectItem>().Any(r => r.Label != null && (r.Label.StartsWith("Origin ", StringComparison.OrdinalIgnoreCase) || r.Label.StartsWith("P1 ", StringComparison.OrdinalIgnoreCase) || r.Label.StartsWith("L1 ", StringComparison.OrdinalIgnoreCase))),
                "Preview 20 nấc không được vẽ ROI cấu hình như preview bên trái");
            Assert(!overlays.OfType<OverlayRectItem>().Any(r => r.Width == 100 && r.Height == 100),
                "Khi SurfaceCompare có lỗi cụ thể, không vẽ khung InspectRoi 100x100 che khuất");
            Assert(!overlays.OfType<OverlayRectItem>().Any(r => r.Width == 80 && r.Height == 80),
                "Khi BlobDetection có lỗi cụ thể, không vẽ khung InspectRoi 80x80 che khuất");
        }
        finally
        {
            try { if (File.Exists(tempDiskFile)) File.Delete(tempDiskFile); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_17_RightSlotPreview_OriginalQualityCheckbox_TogglesFullResIndependently()
    {
        Console.Write("--- [17/18] Checkbox 'Ảnh gốc' ở preview 20 nấc bật/tắt full-res độc lập với Live View bên trái... ");

        string xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        var chkOriginal = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "CheckBox"
            && string.Equals((string?)el.Attribute(xNs + "Name"), "ChkRecentSlotOriginalQuality", StringComparison.Ordinal));
        Assert(chkOriginal != null, "Phải tìm thấy CheckBox ChkRecentSlotOriginalQuality trong ToolEditorView.xaml");
        Assert(string.Equals((string?)chkOriginal!.Attribute("Content"), "Ảnh gốc", StringComparison.Ordinal),
            "ChkRecentSlotOriginalQuality phải có Content='Ảnh gốc'");
        Assert(string.Equals((string?)chkOriginal.Attribute("IsChecked"), "{Binding IsRecentSlotOriginalQualityPreview, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}", StringComparison.Ordinal),
            "ChkRecentSlotOriginalQuality phải bind 2 chiều vào IsRecentSlotOriginalQualityPreview");

        bool prevGlobalOriginal = MatExtensions.UseOriginalQualityPreview;
        try
        {
            MatExtensions.UseOriginalQualityPreview = false;
            var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };
            Assert(!vm.IsOriginalQualityPreview, "Ban đầu Ảnh gốc bên trái là false");
            Assert(!vm.IsRecentSlotOriginalQualityPreview, "Ban đầu Ảnh gốc bên phải là false");

            // Ảnh NG lớn 2400x1800 (> 1280x720)
            using var largeNgMat = new Mat(1800, 2400, MatType.CV_8UC3, new Scalar(20, 20, 220));
            var ngResult = new InspectionResult { Pass = false };
            ngResult.Points.Add(new PointMatchResult("P1", new Point2d(1200, 900), new OpenCvSharp.Rect(1150, 850, 100, 100), 0.2, 0.7, false, 0.0));
            vm.PushRecentPartInspectionResult(ngResult, largeNgMat);

            vm.SelectRecentPartSlotCommand.Execute("0");
            vm.TogglePinRecentSlotCommand.Execute(null);

            var bmpProxy = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpProxy != null && bmpProxy.PixelWidth <= 1280 && bmpProxy.PixelHeight <= 720,
                $"Khi tắt Ảnh gốc, bitmap hiển thị phải là proxy <= 1280x720, thực tế: {bmpProxy?.PixelWidth}x{bmpProxy?.PixelHeight}");
            Assert(bmpProxy!.TryGetSourcePixelSize(out int sw, out int sh) && sw == 2400 && sh == 1800,
                $"Proxy phải đăng ký SourcePixelSize=(2400, 1800) để khớp 1:1 tọa độ overlay, thực tế: {sw}x{sh}");

            // Bật Ảnh gốc bên phải -> chuyển sang full 2400x1800, KHÔNG ảnh hưởng bên trái, giữ nguyên trạng thái ghim
            vm.IsRecentSlotOriginalQualityPreview = true;
            var bmpFull = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpFull != null && bmpFull.PixelWidth == 2400 && bmpFull.PixelHeight == 1800,
                $"Khi bật Ảnh gốc ở bên phải, phải hiển thị đủ 2400x1800, thực tế: {bmpFull?.PixelWidth}x{bmpFull?.PixelHeight}");
            Assert(!vm.IsOriginalQualityPreview && !MatExtensions.UseOriginalQualityPreview,
                "Bật Ảnh gốc ở preview 20 nấc KHÔNG được làm thay đổi IsOriginalQualityPreview / UseOriginalQualityPreview của Live View bên trái");
            Assert(vm.IsPinnedRecentSlot && vm.PinnedRecentSlotIndex == 0,
                "Bật Ảnh gốc phải giữ nguyên trạng thái ghim");

            // Tắt lại Ảnh gốc -> quay về proxy mượt mà
            vm.IsRecentSlotOriginalQualityPreview = false;
            var bmpBackToProxy = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpBackToProxy != null && bmpBackToProxy.PixelWidth <= 1280 && bmpBackToProxy.PixelHeight <= 720,
                "Tắt Ảnh gốc phải quay về proxy <= 1280x720");
        }
        finally
        {
            MatExtensions.UseOriginalQualityPreview = prevGlobalOriginal;
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_18_All20SlotsStoreFullResults_DetailButtonNextToPin_AndDetailWindowFilters()
    {
        Console.Write("--- [18/18] Lưu đủ kết quả 20 nấc, nút Kết quả chi tiết cạnh nút Ghim & cửa sổ chi tiết hoạt động chuẩn... ");

        // 1. Kiểm tra XAML: nút Kết quả chi tiết nằm ngay cạnh nút Ghim nấc đã chọn, vẫn giữ nút Mở ảnh
        string xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        var pinBtn = doc.Descendants().FirstOrDefault(el =>
            string.Equals((string?)el.Attribute(xNs + "Name"), "BtnPinRecentSlot", StringComparison.Ordinal));
        var detailBtn = doc.Descendants().FirstOrDefault(el =>
            string.Equals((string?)el.Attribute(xNs + "Name"), "BtnShowRecentSlotDetails", StringComparison.Ordinal));
        var openImgBtn = doc.Descendants().FirstOrDefault(el =>
            string.Equals((string?)el.Attribute(xNs + "Name"), "BtnOpenRecentPartImage", StringComparison.Ordinal));

        Assert(pinBtn != null && detailBtn != null && openImgBtn != null,
            "Phải tìm thấy BtnPinRecentSlot, BtnShowRecentSlotDetails và BtnOpenRecentPartImage trong ToolEditorView.xaml");
        Assert(ReferenceEquals(pinBtn!.Parent, detailBtn!.Parent),
            "Nút Kết quả chi tiết phải nằm trong cùng toolbar container với nút Ghim nấc đã chọn");
        var siblings = pinBtn.Parent!.Elements().ToList();
        int pinIdx = siblings.IndexOf(pinBtn);
        int detailIdx = siblings.IndexOf(detailBtn);
        Assert(detailIdx == pinIdx + 1,
            $"Nút Kết quả chi tiết phải đặt ngay bên cạnh nút Ghim nấc đã chọn (pinIdx={pinIdx}, detailIdx={detailIdx})");
        Assert(string.Equals((string?)detailBtn.Attribute("Command"), "{Binding ShowRecentSlotDetailsCommand}", StringComparison.Ordinal),
            "BtnShowRecentSlotDetails phải bind ShowRecentSlotDetailsCommand");

        // 2. Đẩy 20 con hàng liên tục với đầy đủ đa dạng tool -> kiểm tra từng nấc 1..20 đều xem lại được đủ bảng chi tiết
        var vm = new ToolEditorViewModel { IsRunningFolderFlow = true, AutoFindNearestNgAfterSelectedSlot = false };
        int detailWindowEventCount = 0;
        vm.RequestShowRecentSlotDetailsWindow += () => detailWindowEventCount++;

        using var partMat = new Mat(180, 240, MatType.CV_8UC3, new Scalar(20, 120, 20));
        for (int partNo = 1; partNo <= 20; partNo++)
        {
            bool isNgPart = partNo % 3 == 0;
            var res = new InspectionResult { Pass = !isNgPart };
            res.Timings.TotalMs = 10 + partNo;
            res.Timings.NodeTimings["Origin"] = 3;
            res.Timings.NodeTimings["Dist_Main"] = 2;
            res.Origin = new PointMatchResult("Origin", new Point2d(100, 100), new OpenCvSharp.Rect(80, 80, 40, 40), 0.98, 0.7, true, 0.0);
            res.Points.Add(new PointMatchResult("P1", new Point2d(150, 120), new OpenCvSharp.Rect(140, 110, 20, 20), 0.95, 0.7, true, 0.0));
            res.Lines.Add(new LineDetectResult("L1", new Point2d(10, 10), new Point2d(100, 10), 90.0, true));
            res.Calipers.Add(new CaliperResult("Cal1", true, new List<VisionInspectionApp.VisionEngine.CaliperEdgePoint>(), new Point2d(20, 20), new Point2d(20, 80), 45.0));
            res.CircleFinders.Add(new CircleFinderResult("CF1", true, new Point2d(60, 60), 25.0, 0.9));
            res.Distances.Add(new DistanceCheckResult($"Dist_{partNo}", "P1", "Origin", isNgPart ? 99.5 : 50.0, 50.0, 1.0, -1.0, !isNgPart));
            res.Angles.Add(new AngleResult("Ang1", "L1", "Cal1", 90.0, 90.0, 1.0, -1.0, true, true, new Point2d(20, 10), new Point2d(1, 0), new Point2d(0, 1)));
            res.BlobDetections.Add(new BlobDetectionResult("Blob1", isNgPart ? 2 : 0, new List<BlobInfo>(), !isNgPart, 0));
            res.SurfaceCompares.Add(new SurfaceCompareResult("SC1", isNgPart ? 3 : 0, isNgPart ? 45.0 : 0.0, new List<SurfaceCompareDefect>(), !isNgPart));
            res.ContourCompares.Add(new ContourCompareResult("CC1", true, true, 0.02, 0.5, 0.2, 0.1));
            res.ColorDiffs.Add(new ColorDiffResult("Color1", true, 50, 0, 0, 50, 0, 0, 0.5, 5.0));
            res.ObjectCountings.Add(new ObjectCountingResult("OC1", 4, 4, 4, 4, true, new List<DetectedObject>()));
            res.CodeDetections.Add(new CodeDetectionResult("QR1", true, $"PART-{partNo:00}", new OpenCvSharp.Rect(10, 10, 30, 30), 0.0, true, $"PART-{partNo:00}"));
            res.Ocrs.Add(new OcrResult("OCR1", true, $"LOT{partNo:00}", new List<OpenCvSharp.Rect>(), 0.97, true, $"LOT{partNo:00}", ""));
            res.Conditions.Add(new ConditionResult("Cond_Check", "Dist > 0", !isNgPart, isNgPart ? "Out of spec" : null));

            vm.PushRecentPartInspectionResult(res, partMat);
        }

        // Vì đẩy tuần tự 1..20 (mỗi phần tử mới insert vào index 0), nấc 0 là partNo=20, nấc 19 là partNo=1
        for (int slotIdx = 0; slotIdx < 20; slotIdx++)
        {
            int expectedPartNo = 20 - slotIdx;
            bool expectedNg = expectedPartNo % 3 == 0;

            vm.SelectRecentPartSlotCommand.Execute(slotIdx.ToString());
            Assert(vm.HasDisplayedRecentSlotResult, $"Nấc #{slotIdx + 1} phải có kết quả chi tiết");
            Assert(vm.RecentSlotDetails.StatusText == (expectedNg ? "NG" : "OK"),
                $"Nấc #{slotIdx + 1} (part {expectedPartNo}) StatusText phải là {(expectedNg ? "NG" : "OK")}");
            Assert(vm.RecentSlotDetails.TotalToolCount >= 14,
                $"Nấc #{slotIdx + 1} phải lưu đủ toàn bộ >= 14 tool (không bị cắt thiếu), thực tế: {vm.RecentSlotDetails.TotalToolCount}");
            Assert(vm.RecentSlotDetails.FilteredSpecResults.Any(r => r.Name == $"Dist_{expectedPartNo}"),
                $"Nấc #{slotIdx + 1} phải có đúng dòng Dist_{expectedPartNo}");
            Assert(vm.RecentSlotDetails.Conditions.Count == 1 && vm.RecentSlotDetails.CodeDetectionResults.Count == 1 && vm.RecentSlotDetails.OcrResults.Count == 1,
                $"Nấc #{slotIdx + 1} phải có đủ Conditions, CodeDetection, OCR");

            if (expectedNg)
            {
                var slotItem = vm.GetRecentPartSlotItem(slotIdx);
                Assert(slotItem != null && slotItem.NgReason.Contains($"Dist_{expectedPartNo}"),
                    $"NgReason của nấc #{slotIdx + 1} phải khớp chính kết quả Dist_{expectedPartNo}, thực tế: '{slotItem?.NgReason}'");
            }
        }

        // Kiểm tra bộ lọc ShowOnlyNg & SearchText trên nấc #3 (index 2 => part 18, NG)
        vm.SelectRecentPartSlotCommand.Execute("2");
        vm.RecentSlotDetails.ShowOnlyNg = true;
        Assert(vm.RecentSlotDetails.FilteredSpecResults.Count == 3 && vm.RecentSlotDetails.FilteredSpecResults.All(r => !r.Pass),
            $"ShowOnlyNg phải lọc đúng 3 mục NG (Dist_18, Blob1, SC1), thực tế: {vm.RecentSlotDetails.FilteredSpecResults.Count}");

        vm.RecentSlotDetails.SearchText = "SurfaceCompare";
        Assert(vm.RecentSlotDetails.FilteredSpecResults.Count == 1 && vm.RecentSlotDetails.FilteredSpecResults[0].Name == "SC1",
            "SearchText='SurfaceCompare' kết hợp ShowOnlyNg phải lọc đúng SC1");

        vm.RecentSlotDetails.ShowOnlyNg = false;
        vm.RecentSlotDetails.SearchText = string.Empty;

        // Bấm nút ShowRecentSlotDetailsCommand -> kích hoạt event mở cửa sổ
        vm.ShowRecentSlotDetailsCommand.Execute(null);
        Assert(detailWindowEventCount == 1, $"ShowRecentSlotDetailsCommand phải phát RequestShowRecentSlotDetailsWindow, thực tế: {detailWindowEventCount}");

        // Kiểm chứng dựng live WPF RecentSlotDetailWindow trên STA thread
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var win = new RecentSlotDetailWindow(vm.RecentSlotDetails)
                {
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                win.Show();
                try
                {
                    Assert(win.Title.Contains("Nấc #3"), $"Tiêu đề cửa sổ phải ghi 'Nấc #3', thực tế: '{win.Title}'");
                    Assert(win.SpecResultsDataGrid.Items.Count == vm.RecentSlotDetails.FilteredSpecResults.Count,
                        "DataGrid trong cửa sổ chi tiết phải bind đầy đủ các dòng");
                }
                finally
                {
                    win.Close();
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
            throw new Exception(staEx.Message, staEx);

        Console.WriteLine("PASSED");
    }

    private static void Test_19_RightSlotPreview_OkSlot_OriginalQualityShowsFullRes()
    {
        Console.Write("--- [19/21] Nấc OK (<=16MB) khi bật 'Ảnh gốc' phải hiển thị full-res 2400x1800 thay vì bị bóp 640x360... ");

        bool prevGlobalOriginal = MatExtensions.UseOriginalQualityPreview;
        try
        {
            MatExtensions.UseOriginalQualityPreview = false;
            var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };

            // 2400x1800 CV_8UC3 (~12.4 MB <= 16 MB)
            using var okMat = new Mat(1800, 2400, MatType.CV_8UC3, new Scalar(30, 180, 30));
            var okResult = new InspectionResult { Pass = true };
            vm.PushRecentPartInspectionResult(okResult, okMat);

            vm.SelectRecentPartSlotCommand.Execute("0");
            var bmpProxy = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpProxy != null && bmpProxy.PixelWidth == 960 && bmpProxy.PixelHeight == 720,
                $"Khi tắt Ảnh gốc, proxy của nấc OK phải là 960x720, thực tế: {bmpProxy?.PixelWidth}x{bmpProxy?.PixelHeight}");
            Assert(bmpProxy!.TryGetSourcePixelSize(out int sw, out int sh) && sw == 2400 && sh == 1800,
                $"Proxy nấc OK phải đăng ký SourcePixelSize=(2400, 1800), thực tế: {sw}x{sh}");

            vm.IsRecentSlotOriginalQualityPreview = true;
            var bmpFull = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpFull != null && bmpFull.PixelWidth == 2400 && bmpFull.PixelHeight == 1800,
                $"Khi bật Ảnh gốc trên nấc OK, phải hiển thị đủ 2400x1800, thực tế: {bmpFull?.PixelWidth}x{bmpFull?.PixelHeight}");
        }
        finally
        {
            MatExtensions.UseOriginalQualityPreview = prevGlobalOriginal;
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_20_RightSlotPreview_LargeOkSlot_AsyncJpegCompression_OriginalQualityShowsFullRes()
    {
        Console.Write("--- [20/21] Nấc OK lớn (>16MB) từ Camera/RAM tự nén JPEG nền & giải mã full-res khi bật 'Ảnh gốc'... ");

        bool prevGlobalOriginal = MatExtensions.UseOriginalQualityPreview;
        try
        {
            MatExtensions.UseOriginalQualityPreview = false;
            var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };

            // 3000x2400 CV_8UC3 (~21.6 MB > 16 MB)
            using var largeOkMat = new Mat(2400, 3000, MatType.CV_8UC3, new Scalar(40, 160, 40));
            var okResult = new InspectionResult { Pass = true };
            vm.PushRecentPartInspectionResult(okResult, largeOkMat);

            vm.SelectRecentPartSlotCommand.Execute("0");
            vm.IsRecentSlotOriginalQualityPreview = true;
            var bmpImmediateFull = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpImmediateFull != null && bmpImmediateFull.PixelWidth == 3000 && bmpImmediateFull.PixelHeight == 2400,
                $"Ngay sau khi push nấc OK lớn, bật Ảnh gốc phải lấy được full 3000x2400, thực tế: {bmpImmediateFull?.PixelWidth}x{bmpImmediateFull?.PixelHeight}");

            var slotItem = vm.GetRecentPartSlotItem(0);
            Assert(slotItem != null, "Slot 0 phải tồn tại");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline
                && (slotItem!.EncodedOriginalBytes == null || slotItem.PendingFullResSnapshot != null))
            {
                Thread.Sleep(25);
            }

            Assert(slotItem!.EncodedOriginalBytes != null && slotItem.EncodedOriginalBytes.Length > 0,
                "Nén nền JPEG cho nấc OK lớn phải hoàn tất và sinh EncodedOriginalBytes");
            Assert(slotItem.PendingFullResSnapshot == null,
                "Sau khi nén JPEG xong, PendingFullResSnapshot phải được giải phóng để tiết kiệm RAM");

            vm.IsRecentSlotOriginalQualityPreview = false;
            var bmpProxy = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpProxy != null && bmpProxy.PixelWidth == 900 && bmpProxy.PixelHeight == 720,
                $"Khi tắt Ảnh gốc sau nén nền, phải hiển thị proxy 900x720, thực tế: {bmpProxy?.PixelWidth}x{bmpProxy?.PixelHeight}");
            Assert(bmpProxy!.TryGetSourcePixelSize(out int sw, out int sh) && sw == 3000 && sh == 2400,
                $"Proxy sau nén nền phải đăng ký SourcePixelSize=(3000, 2400), thực tế: {sw}x{sh}");

            vm.IsRecentSlotOriginalQualityPreview = true;
            var bmpDecodedFull = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpDecodedFull != null && bmpDecodedFull.PixelWidth == 3000 && bmpDecodedFull.PixelHeight == 2400,
                $"Khi bật lại Ảnh gốc sau nén nền, phải giải mã EncodedOriginalBytes ra đủ 3000x2400, thực tế: {bmpDecodedFull?.PixelWidth}x{bmpDecodedFull?.PixelHeight}");
        }
        finally
        {
            MatExtensions.UseOriginalQualityPreview = prevGlobalOriginal;
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_21_RightSlotPreview_LargeOkSlotFromFile_OriginalQualityReloadsFromSourceFile()
    {
        Console.Write("--- [21/21] Nấc OK lớn (>16MB) từ File/Folder tải lại ảnh gốc từ file nguồn (0 RAM/CPU nén thừa)... ");

        bool prevGlobalOriginal = MatExtensions.UseOriginalQualityPreview;
        string tempFile = Path.Combine(Path.GetTempPath(), $"slot_ok_large_{Guid.NewGuid():N}.png");
        try
        {
            MatExtensions.UseOriginalQualityPreview = false;
            using var largeOkMat = new Mat(2000, 3000, MatType.CV_8UC3, new Scalar(20, 200, 60));
            Cv2.ImWrite(tempFile, largeOkMat);

            var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };
            var okResult = new InspectionResult { Pass = true };
            vm.PushRecentPartInspectionResult(okResult, largeOkMat, tempFile);

            var slotItem = vm.GetRecentPartSlotItem(0);
            Assert(slotItem != null, "Slot 0 phải tồn tại");
            Assert(slotItem!.PendingFullResSnapshot == null && slotItem.EncodedOriginalBytes == null,
                "Nấc OK lớn có file nguồn không được giữ PendingFullResSnapshot hay nén JPEG dư thừa");
            Assert(string.Equals(slotItem.SourceImageFilePath, tempFile, StringComparison.OrdinalIgnoreCase),
                "Slot 0 phải lưu đúng SourceImageFilePath");

            vm.SelectRecentPartSlotCommand.Execute("0");
            var bmpProxy = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpProxy != null && bmpProxy.PixelWidth == 1080 && bmpProxy.PixelHeight == 720,
                $"Khi tắt Ảnh gốc, phải hiển thị proxy 1080x720, thực tế: {bmpProxy?.PixelWidth}x{bmpProxy?.PixelHeight}");

            vm.IsRecentSlotOriginalQualityPreview = true;
            var bmpFromFile = vm.RecentSlotPreviewImage as BitmapSource;
            Assert(bmpFromFile != null && bmpFromFile.PixelWidth == 3000 && bmpFromFile.PixelHeight == 2000,
                $"Khi bật Ảnh gốc trên nấc OK chạy từ File/Folder, phải đọc lại đủ 3000x2000, thực tế: {bmpFromFile?.PixelWidth}x{bmpFromFile?.PixelHeight}");
        }
        finally
        {
            MatExtensions.UseOriginalQualityPreview = prevGlobalOriginal;
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_22_RecentSlotOverlayBuilder_AllTools_NoConfigRois_MeaningfulRedErrorOverlays()
    {
        Console.Write("--- [22/22] Rà soát overlay toàn bộ tool ở preview 20 nấc: Ẩn ROI cấu hình, hiện kết quả & viền đỏ mọi lỗi NG... ");

        var config = new VisionConfig
        {
            PixelsPerMm = 10.0,
            Origin = new PointDefinition
            {
                Name = "Origin",
                SearchRoi = new Roi { X = 10, Y = 10, Width = 180, Height = 180 },
                TemplateRoi = new Roi { X = 40, Y = 40, Width = 60, Height = 60 },
                WorldPosition = new Point2dModel { X = 70, Y = 70 }
            },
            DefectConfig = new DefectInspectionConfig
            {
                InspectRoi = new Roi { X = 25, Y = 25, Width = 90, Height = 90 }
            }
        };
        config.Points.Add(new PointDefinition { Name = "P1", SearchRoi = new Roi { X = 110, Y = 30, Width = 44, Height = 44 } });
        config.Lines.Add(new LineToolDefinition { Name = "L1", SearchRoi = new Roi { X = 200, Y = 40, Width = 77, Height = 31 } });
        config.Calipers.Add(new CaliperDefinition { Name = "Cal1", SearchRoi = new Roi { X = 300, Y = 40, Width = 83, Height = 33 } });
        config.CircleFinders.Add(new CircleFinderDefinition { Name = "CF1", SearchRoi = new Roi { X = 400, Y = 40, Width = 89, Height = 89 } });
        config.LinePairDetections.Add(new LinePairDetectionDefinition { Name = "LPD1", SearchRoi = new Roi { X = 510, Y = 40, Width = 61, Height = 41 } });
        config.EdgePairDetections.Add(new EdgePairDetectDefinition { Name = "EPD1", SearchRoi = new Roi { X = 580, Y = 40, Width = 63, Height = 43 } });
        config.BlobDetections.Add(new BlobDetectionDefinition { Name = "Blob1", InspectRoi = new Roi { X = 50, Y = 220, Width = 111, Height = 111 }, MinBlobDistance = 20.0 });
        config.SurfaceCompares.Add(new SurfaceCompareDefinition { Name = "SC1", InspectRoi = new Roi { X = 180, Y = 220, Width = 123, Height = 123 } });
        config.SurfaceCompares.Add(new SurfaceCompareDefinition { Name = "SC_Zero", InspectRoi = new Roi { X = 320, Y = 220, Width = 127, Height = 127 } });
        config.ContourCompares.Add(new ContourCompareDefinition { Name = "CC1", InspectRoi = new Roi { X = 460, Y = 220, Width = 131, Height = 131 } });
        config.CodeDetections.Add(new CodeDetectionDefinition { Name = "QR1", SearchRoi = new Roi { X = 50, Y = 380, Width = 91, Height = 51 } });
        config.Ocrs.Add(new OcrDefinition { Name = "OCR1", SearchRoi = new Roi { X = 170, Y = 380, Width = 97, Height = 47 } });
        config.ColorDiffs.Add(new ColorDiffDefinition { Name = "Color1", InspectRoi = new Roi { X = 290, Y = 380, Width = 103, Height = 53 } });
        config.ObjectCountings.Add(new ObjectCountingDefinition { Name = "OC1", SearchRoi = new Roi { X = 410, Y = 380, Width = 109, Height = 59 } });
        config.TextNodes.Add(new TextNodeDefinition { Name = "Txt1", Text = "Lot OK", X = 15, Y = 550, DefaultColor = "#FF00FF00" });

        // 1. Kịch bản OK toàn phần: KHÔNG được vẽ bất kỳ ROI cấu hình nào
        var okResult = new InspectionResult { Pass = true };
        okResult.Origin = new PointMatchResult("Origin", new Point2d(120, 110), new OpenCvSharp.Rect(90, 80, 60, 60), 0.99, 0.7, true, 0.0);
        okResult.Points.Add(new PointMatchResult("P1", new Point2d(180, 90), new OpenCvSharp.Rect(160, 70, 40, 40), 0.95, 0.7, true, 0.0));
        okResult.Lines.Add(new LineDetectResult("L1", new Point2d(250, 80), new Point2d(320, 80), 70.0, true));
        okResult.Calipers.Add(new CaliperResult("Cal1", true, new List<CaliperEdgePoint> { new(350, 85, 25) }, new Point2d(350, 80), new Point2d(350, 120), 25.0));
        okResult.CircleFinders.Add(new CircleFinderResult("CF1", true, new Point2d(450, 90), 28.0, 0.96));
        okResult.LinePairDetections.Add(new LinePairDetectionResult("LPD1", true, new Point2d(540, 80), new Point2d(590, 80), new Point2d(540, 100), new Point2d(590, 100), 2.0, 2.0, 0.2, 0.2, true, new Point2d(565, 80), new Point2d(565, 100)));
        okResult.EdgePairDetections.Add(new EdgePairDetectResult("EPD1", true, new Point2d(620, 80), new Point2d(670, 80), new Point2d(620, 105), new Point2d(670, 105), 2.5, 2.5, 0.2, 0.2, true, new Point2d(645, 80), new Point2d(645, 105), new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>()));
        okResult.EdgePairs.Add(new EdgePairResult("EP1", "L1", "Cal1", true, new Point2d(260, 80), new Point2d(310, 80), new Point2d(260, 110), new Point2d(310, 110), 3.0, 3.0, 0.2, 0.2, true, new Point2d(285, 80), new Point2d(285, 110)));
        okResult.Diameters.Add(new DiameterResult("Dia1", "CF1", true, 5.6, 5.6, 0.2, 0.2, true, new Point2d(450, 90), 28.0));
        okResult.Distances.Add(new DistanceCheckResult("Dist1", "Origin", "P1", 6.32, 6.3, 0.5, 0.5, true));
        okResult.LineToLineDistances.Add(new SegmentDistanceResult("LLD1", "L1", "Cal1", 4.0, 4.0, 0.5, 0.5, true, new Point2d(280, 80), new Point2d(350, 80)));
        okResult.PointToLineDistances.Add(new SegmentDistanceResult("PLD1", "P1", "L1", 1.5, 1.5, 0.5, 0.5, true, new Point2d(180, 90), new Point2d(250, 80)));
        okResult.SegmentLineDistances.Add(new SegmentDistanceResult("SLD1", "L1", "Cal1", 3.0, 3.0, 0.5, 0.5, true, new Point2d(320, 80), new Point2d(350, 80)));
        okResult.Angles.Add(new AngleResult("Ang1", "L1", "Cal1", 90.0, 90.0, 1.0, 1.0, true, true, new Point2d(350, 80), new Point2d(-1, 0), new Point2d(0, 1)));
        okResult.BlobDetections.Add(new BlobDetectionResult("Blob1", 0, new List<BlobInfo>(), Pass: true));
        okResult.BlobDetections.Add(new BlobDetectionResult("Blob_Ok", 1, new List<BlobInfo> { new(new OpenCvSharp.Rect(200, 260, 14, 13), new Point2d(207, 266.5), 140.0) }, Pass: true, MaxAllowedBlobs: 2));
        okResult.SurfaceCompares.Add(new SurfaceCompareResult("SC1", 0, 0.0, new List<SurfaceCompareDefect>(), Pass: true));
        okResult.SurfaceCompares.Add(new SurfaceCompareResult("SC_Zero", 0, 0.0, new List<SurfaceCompareDefect>(), Pass: true));
        okResult.ContourCompares.Add(new ContourCompareResult("CC1", true, true, 0.01, 0.2, 0.1, 0.1, PassSegments: new List<ContourSegment> { new(new List<Point2d> { new(480, 260), new(520, 260) }, false) }));
        okResult.CodeDetections.Add(new CodeDetectionResult("QR1", true, "OK-123", new OpenCvSharp.Rect(95, 415, 42, 22), 0.0, true, "OK-123"));
        okResult.Ocrs.Add(new OcrResult("OCR1", true, "A12", new List<OpenCvSharp.Rect> { new(215, 415, 18, 22) }, 0.99, true, "A12", ""));
        okResult.ColorDiffs.Add(new ColorDiffResult("Color1", true, 50, 0, 0, 50, 0, 0, 0.3, 3.0));
        okResult.ObjectCountings.Add(new ObjectCountingResult("OC1", 1, 1, 1, 1, true, new List<DetectedObject> { new(0, new Point2d(460, 425), 0.0, 0.98, new OpenCvSharp.Rect(448, 413, 24, 24)) }));
        okResult.CreatePoints.Add(new CreatePointResult("CP1", true, 140, 500));
        okResult.CreateLines.Add(new CreateLineResult("CL1", true, 160, 500, 220, 500, 0.0, 60.0));
        okResult.CreateRects.Add(new CreateRectResult("CR1", true, 240, 500, 32, 18, 0.0, RectAnchorPosition.MiddleCenter, 224, 491));
        okResult.CreateCircles.Add(new CreateCircleResult("CCir1", true, 320, 500, 14.0));
        okResult.Conditions.Add(new ConditionResult("Cond1", "Dist1 > 0", true, null));

        var okOverlays = RecentSlotOverlayBuilder.Build(okResult, config, 800, 600);
        var forbiddenConfigWidths = new[] { 180, 44, 77, 83, 89, 61, 63, 111, 123, 127, 131, 91, 97, 103, 109, 90 };
        Assert(!okOverlays.OfType<OverlayRectItem>().Any(r => forbiddenConfigWidths.Contains(r.Width)),
            "Khi mọi tool đều OK, preview 20 nấc tuyệt đối không được vẽ ROI cấu hình");
        Assert(!okOverlays.OfType<OverlayRectItem>().Any(r => ReferenceEquals(r.Stroke, Brushes.Red)),
            "Khi mọi tool đều OK, không được có khung viền đỏ NG");
        Assert(okOverlays.OfType<OverlayLineItem>().Any(l => l.Label != null && l.Label.Contains("Dist1:")),
            "Phải vẽ được khoảng cách gắn Origin -> P1");
        Assert(okOverlays.OfType<OverlayPointItem>().Count(p => p.Label != null && p.Label.StartsWith("Ang1:") && p.Label.Contains("°") && !p.Label.Contains("∩┐╜")) == 1,
            "Angle chỉ được vẽ 1 lần duy nhất với ký tự ° chuẩn");
        Assert(okOverlays.OfType<OverlayTextItem>().Any(t => t.Text == "Lot OK"),
            "Phải vẽ được TextNode");
        Assert(!okOverlays.OfType<OverlayPointItem>().Any(p => p.Label != null && (p.Label.Contains("SC1") || p.Label.Contains("SC_Zero"))) &&
               !okOverlays.OfType<OverlayRectItem>().Any(r => r.Label != null && (r.Label.Contains("SC1") || r.Label.Contains("SC_Zero"))),
            "Khi SurfaceCompare đạt OK, preview 20 nấc không được vẽ nhãn hay overlay gây che khuất");
        Assert(!okOverlays.OfType<OverlayPointItem>().Any(p => p.Label != null && (p.Label.Contains("Blob1") || p.Label.Contains("Blob_Ok"))) &&
               !okOverlays.OfType<OverlayRectItem>().Any(r => r.Width == 14 && r.Height == 13),
            "Khi BlobDetection đạt OK, preview 20 nấc không được vẽ nhãn hay overlay gây che khuất");

        // 2. Kịch bản NG toàn diện mọi tool: phải khoanh viền đỏ / thông báo đỏ rõ ràng tại đúng vùng lỗi theo pose lịch sử (+50, +40)
        var ngResult = new InspectionResult { Pass = false };
        ngResult.Origin = new PointMatchResult("Origin", new Point2d(120, 110), new OpenCvSharp.Rect(90, 80, 60, 60), 0.45, 0.7, false, 0.0);
        ngResult.Points.Add(new PointMatchResult("P1", new Point2d(0, 0), default, 0.1, 0.7, false, 0.0));
        ngResult.Lines.Add(new LineDetectResult("L1", default, default, 0.0, false));
        ngResult.Calipers.Add(new CaliperResult("Cal1", false, new List<CaliperEdgePoint>(), default, default, 0.0));
        ngResult.CircleFinders.Add(new CircleFinderResult("CF1", false, default, 0.0, 0.0));
        ngResult.LinePairDetections.Add(new LinePairDetectionResult("LPD1", false, default, default, default, default, double.NaN, 2.0, 0.2, 0.2, false, default, default));
        ngResult.EdgePairDetections.Add(new EdgePairDetectResult("EPD1", false, default, default, default, default, double.NaN, 2.5, 0.2, 0.2, false, default, default, new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>()));
        ngResult.EdgePairs.Add(new EdgePairResult("EP1", "L1", "Cal1", false, default, default, default, default, double.NaN, 3.0, 0.2, 0.2, false, default, default));
        ngResult.Diameters.Add(new DiameterResult("Dia1", "CF1", false, double.NaN, 5.6, 0.2, 0.2, false, default, 0.0));
        ngResult.Distances.Add(new DistanceCheckResult("Dist1", "Origin", "P1", double.NaN, 6.3, 0.5, 0.5, false));
        ngResult.LineToLineDistances.Add(new SegmentDistanceResult("LLD1", "L1", "Cal1", double.NaN, 4.0, 0.5, 0.5, false, default, default));
        ngResult.PointToLineDistances.Add(new SegmentDistanceResult("PLD1", "P1", "L1", double.NaN, 1.5, 0.5, 0.5, false, default, default));
        ngResult.SegmentLineDistances.Add(new SegmentDistanceResult("SLD1", "L1", "Cal1", double.NaN, 3.0, 0.5, 0.5, false, default, default));
        ngResult.Angles.Add(new AngleResult("Ang1", "L1", "Cal1", 92.5, 90.0, 1.0, 1.0, false, true, new Point2d(350, 80), new Point2d(-1, 0), new Point2d(0, 1)));
        ngResult.BlobDetections.Add(new BlobDetectionResult("Blob1", 0, new List<BlobInfo>(), Pass: false, MaxAllowedBlobs: 0));
        ngResult.SurfaceCompares.Add(new SurfaceCompareResult("SC1", 1, 85.0, new List<SurfaceCompareDefect> { new(new OpenCvSharp.Rect(240, 290, 19, 17), 0.0, new Point2d(249.5, 298.5), 85.0) }, Pass: false));
        ngResult.SurfaceCompares.Add(new SurfaceCompareResult("SC_Zero", 0, 0.0, new List<SurfaceCompareDefect>(), Pass: false));
        ngResult.ContourCompares.Add(new ContourCompareResult("CC1", false, false, 0.4, 8.5, 10.0, 10.0));
        ngResult.CodeDetections.Add(new CodeDetectionResult("QR1", false, "", default, 0.0, false, "OK-123"));
        ngResult.Ocrs.Add(new OcrResult("OCR1", false, "", new List<OpenCvSharp.Rect>(), 0.0, false, "A12", "Không đọc được"));
        ngResult.ColorDiffs.Add(new ColorDiffResult("Color1", false, 80, 10, 10, 50, 0, 0, 12.4, 3.0));
        ngResult.ObjectCountings.Add(new ObjectCountingResult("OC1", 0, 2, 2, 2, false, new List<DetectedObject>()));
        ngResult.Defects = new DefectDetectionResult();
        ngResult.Defects.Defects.Add(new DefectBlob(new OpenCvSharp.Rect(42, 46, 21, 13), 273.0, "WHITE"));
        ngResult.Conditions.Add(new ConditionResult("Cond1", "Dist1 > 0", false, "Out"));

        var ngOverlays = RecentSlotOverlayBuilder.Build(ngResult, config, 800, 600);
        var redRects = ngOverlays.OfType<OverlayRectItem>().Where(r => ReferenceEquals(r.Stroke, Brushes.Red)).ToList();

        // Kiểm tra các tool không tìm thấy / NG 0-defect đều được khoanh đỏ tại đúng SearchRoi/InspectRoi đã dịch pose (+50, +40)
        int[] expectedRedWidths = { 60, 44, 77, 83, 89, 61, 63, 111, 19, 127, 131, 91, 97, 103, 109, 21 };
        foreach (int w in expectedRedWidths)
        {
            Assert(redRects.Any(r => r.Width == w), $"Thiếu khung viền đỏ NG cho vùng/lỗi có Width={w}");
        }

        // Verify pose offset (+50, +40) được áp dụng cho khung đỏ OCR1 (170+50=220, 380+40=420)
        var ocrFailRect = redRects.First(r => r.Width == 97);
        Assert(ocrFailRect.X == 220 && ocrFailRect.Y == 420,
            $"Khung đỏ OCR1 NG phải bám pose lịch sử (220, 420), thực tế: ({ocrFailRect.X}, {ocrFailRect.Y})");

        // Không vẽ đoạn đo giả (0,0)-(0,0) cho các khoảng cách bị NaN
        Assert(!ngOverlays.OfType<OverlayLineItem>().Any(l => l.X1 == 0 && l.Y1 == 0 && l.X2 == 0 && l.Y2 == 0),
            "Khoảng cách bị NaN tuyệt đối không được vẽ đoạn (0,0)-(0,0)");
        Assert(ngOverlays.OfType<OverlayPointItem>().Any(p => p.Label != null && p.Label.Contains("Dist1 [NG]") && ReferenceEquals(p.Stroke, Brushes.Red)),
            "Khoảng cách Dist1 NaN phải có thông báo đỏ");

        // Kiểm tra nhãn SurfaceCompare NG gọn dạng "Tên (MaxAreapx)" và không còn text dài "[NG]: ... lỗi ... Max:"
        var sc1NgLabels = ngOverlays.OfType<OverlayPointItem>()
            .Where(p => p.Label != null && p.Label.StartsWith("SC1", StringComparison.Ordinal))
            .ToList();
        Assert(sc1NgLabels.Count == 1 && sc1NgLabels[0].Label == "SC1 (85px)" && ReferenceEquals(sc1NgLabels[0].Stroke, Brushes.Red),
            $"SurfaceCompare NG SC1 phải chỉ có nhãn gọn 'SC1 (85px)' màu đỏ, thực tế: {string.Join(", ", sc1NgLabels.Select(x => x.Label))}");
        var scZeroNgLabels = ngOverlays.OfType<OverlayPointItem>()
            .Where(p => p.Label != null && p.Label.StartsWith("SC_Zero", StringComparison.Ordinal))
            .ToList();
        Assert(scZeroNgLabels.Count == 1 && scZeroNgLabels[0].Label == "SC_Zero (0px)" && ReferenceEquals(scZeroNgLabels[0].Stroke, Brushes.Red),
            $"SurfaceCompare NG SC_Zero phải chỉ có nhãn gọn 'SC_Zero (0px)' màu đỏ, thực tế: {string.Join(", ", scZeroNgLabels.Select(x => x.Label))}");
        var blobNgLabels = ngOverlays.OfType<OverlayPointItem>()
            .Where(p => p.Label != null && p.Label.StartsWith("Blob1", StringComparison.Ordinal))
            .ToList();
        Assert(blobNgLabels.Count == 1 && blobNgLabels[0].Label == "Blob1 (0px)" && ReferenceEquals(blobNgLabels[0].Stroke, Brushes.Red),
            $"BlobDetection NG Blob1 phải chỉ có nhãn gọn 'Blob1 (0px)' màu đỏ, thực tế: {string.Join(", ", blobNgLabels.Select(x => x.Label))}");

        Console.WriteLine("PASSED");
    }

    private static void Test_23_RecentSlotRenderCanvasCheckbox_StaticOkWhileRunning_RealCanvasOnPlcStopAndError()
    {
        Console.Write("--- [23/23] Checkbox 'Render canvas' ở preview 20 nấc: hiện OK khi chạy, hiện ảnh+overlay thật khi PLC STOP+ERROR... ");

        // 1. Kiểm tra XAML toolbar của preview 20 nấc có ChkRecentSlotRenderCanvas
        var xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var chkRender = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "CheckBox" && string.Equals((string?)el.Attribute(xNs + "Name"), "ChkRecentSlotRenderCanvas", StringComparison.Ordinal));
        var chkOrig = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "CheckBox" && string.Equals((string?)el.Attribute(xNs + "Name"), "ChkRecentSlotOriginalQuality", StringComparison.Ordinal));

        Assert(chkRender != null, "ToolEditorView.xaml phải có CheckBox x:Name='ChkRecentSlotRenderCanvas' trên toolbar preview 20 nấc");
        Assert(chkOrig != null && chkRender!.Parent == chkOrig.Parent,
            "ChkRecentSlotRenderCanvas phải nằm cùng thanh WrapPanel toolbar với ChkRecentSlotOriginalQuality");
        Assert(string.Equals((string?)chkRender.Attribute("Content"), "Render canvas", StringComparison.Ordinal),
            "ChkRecentSlotRenderCanvas phải có Content='Render canvas'");
        Assert(((string?)chkRender.Attribute("IsChecked"))?.Contains("EnableRecentSlotCanvasRendering", StringComparison.Ordinal) == true,
            "ChkRecentSlotRenderCanvas phải bind EnableRecentSlotCanvasRendering");

        // 2. Kiểm tra hành vi mặc định (Checked = true): hiển thị ảnh + overlay thật bình thường
        var vm = new ToolEditorViewModel { IsRunningFolderFlow = true };
        Assert(vm.EnableRecentSlotCanvasRendering,
            "Mặc định EnableRecentSlotCanvasRendering phải là true (Checked)");

        var autoFitCount = 0;
        vm.RequestAutoFitRecentSlotPreview += () => autoFitCount++;

        using var ngMat = new Mat(240, 320, MatType.CV_8UC3, new Scalar(20, 20, 120));
        var ngResult = new InspectionResult { Pass = false };
        ngResult.SurfaceCompares.Add(new SurfaceCompareResult(
            "SC1",
            1,
            45.0,
            new List<SurfaceCompareDefect>
            {
                new SurfaceCompareDefect(
                    new OpenCvSharp.Rect(40, 50, 30, 20),
                    45.0,
                    new OpenCvSharp.Point2d(55, 60),
                    0.0)
            },
            Pass: false));

        vm.PushRecentPartInspectionResult(ngResult, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        var staticOk = ToolEditorViewModel.GetOrCreateStaticOkImage();

        Assert(vm.RecentSlotPreviewImage is BitmapSource realBmp && !ReferenceEquals(realBmp, staticOk) && realBmp.PixelWidth == 320,
            "Khi Checked, preview 20 nấc phải hiển thị ảnh thật (320px)");
        Assert(vm.RecentSlotOverlayItems.Count > 0, "Khi Checked, preview 20 nấc phải dựng overlay thật");

        // 3. Khi Unchecked (false) và PLC đang RUN / IDLE / hoặc chỉ STOP mà chưa ERROR -> luôn hiện ảnh tĩnh OK
        vm.IsPlcRunActive = true;
        vm.IsPlcStopActive = false;
        vm.IsPlcErrorActive = false;
        vm.EnableRecentSlotCanvasRendering = false;

        Assert(ReferenceEquals(vm.RecentSlotPreviewImage, staticOk),
            "Khi Unchecked và PLC RUN, RecentSlotPreviewImage phải là StaticOkImage");
        Assert(vm.RecentSlotOverlayItems.Count == 0,
            "Khi Unchecked và PLC RUN, RecentSlotOverlayItems phải rỗng");
        Assert(vm.RecentSlotSummaryStatusText == "OK",
            $"Khi Unchecked và PLC RUN, Summary phải là 'OK', thực tế '{vm.RecentSlotSummaryStatusText}'");

        // Đẩy thêm 1 NG mới hoặc chọn nấc khi đang STOP nhưng ERROR=0 -> vẫn giữ StaticOkImage
        vm.IsPlcRunActive = false;
        vm.IsPlcStopActive = true;
        vm.IsPlcErrorActive = false;
        vm.PushRecentPartInspectionResult(ngResult, ngMat);
        vm.SelectRecentPartSlotCommand.Execute("0");
        Assert(ReferenceEquals(vm.RecentSlotPreviewImage, staticOk) && vm.RecentSlotOverlayItems.Count == 0,
            "Khi Unchecked + STOP=1 nhưng ERROR=0, vẫn phải hiển thị ảnh thay thế OK");

        // 4. Khi PLC Dừng VÀ có Lỗi (STOP=1 && ERROR=1) -> giữ nguyên Unchecked, tự hiển thị ảnh thật + overlay của nấc
        autoFitCount = 0;
        vm.IsPlcErrorActive = true;
        Assert(!vm.EnableRecentSlotCanvasRendering,
            "Khi PLC STOP+ERROR, checkbox vẫn phải giữ nguyên trạng thái Unchecked (không tự check lại)");
        Assert(vm.RecentSlotPreviewImage is BitmapSource stopErrBmp && !ReferenceEquals(stopErrBmp, staticOk) && stopErrBmp.PixelWidth == 320,
            "Khi PLC STOP+ERROR, preview phải tự chuyển sang hiển thị ảnh thật 320px");
        Assert(vm.RecentSlotOverlayItems.Count > 0,
            "Khi PLC STOP+ERROR, preview phải dựng đầy đủ overlay lỗi thật");
        Assert(vm.RecentSlotSummaryStatusText == "NG",
            $"Khi PLC STOP+ERROR trên nấc NG, Summary phải là 'NG', thực tế '{vm.RecentSlotSummaryStatusText}'");
        Assert(autoFitCount > 0, "Khi chuyển sang hiển thị ảnh thật do PLC STOP+ERROR phải gọi AutoFit");

        // 5. Khi máy chạy tiếp (RUN=1, STOP=0, ERROR=0) -> tự động quay lại ảnh tĩnh OK, vẫn giữ Unchecked
        vm.IsPlcStopActive = false;
        vm.IsPlcErrorActive = false;
        vm.IsPlcRunActive = true;
        Assert(!vm.EnableRecentSlotCanvasRendering, "Khi máy chạy tiếp, checkbox vẫn giữ Unchecked");
        Assert(ReferenceEquals(vm.RecentSlotPreviewImage, staticOk) && vm.RecentSlotOverlayItems.Count == 0,
            "Khi máy chạy tiếp, preview phải tự động quay lại hiển thị StaticOkImage");
        Assert(vm.RecentSlotSummaryStatusText == "OK",
            $"Khi máy chạy tiếp, Summary phải quay về 'OK', thực tế '{vm.RecentSlotSummaryStatusText}'");

        // 6. Khi user tick lại (Checked = true) trong lúc PLC đang chạy -> quay về hiển thị ảnh thật + overlay bình thường
        vm.EnableRecentSlotCanvasRendering = true;
        Assert(vm.RecentSlotPreviewImage is BitmapSource restoredBmp && !ReferenceEquals(restoredBmp, staticOk) && restoredBmp.PixelWidth == 320,
            "Khi user check lại, preview phải quay về ảnh thật 320px");
        Assert(vm.RecentSlotOverlayItems.Count > 0,
            "Khi user check lại, preview phải quay về dựng overlay thật");

        Console.WriteLine("PASSED");
    }

    private static void Test_24_ResetQueueInContinuous_AutoFitsAllImagePreviews_And_CtrlHomeShortcut()
    {
        Console.Write("--- [24/24] Reset Queue khi chạy liên tục tự Fit View mọi Image Preview & phím tắt Ctrl+Home... ");

        // 1. Kiểm tra XAML KeyBinding Ctrl+Home & ToolTip trên 2 nút Fit View
        var xamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        var inputBindings = doc.Descendants().FirstOrDefault(el => el.Name.LocalName == "UserControl.InputBindings");
        Assert(inputBindings != null, "ToolEditorView.xaml phải có UserControl.InputBindings");
        var ctrlHomeBinding = inputBindings!.Elements().FirstOrDefault(el =>
            el.Name.LocalName == "KeyBinding" &&
            string.Equals((string?)el.Attribute("Key"), "Home", StringComparison.OrdinalIgnoreCase) &&
            string.Equals((string?)el.Attribute("Modifiers"), "Control", StringComparison.OrdinalIgnoreCase));
        Assert(ctrlHomeBinding != null, "Phải có <KeyBinding Key='Home' Modifiers='Control' /> trong ToolEditorView.xaml");
        Assert(((string?)ctrlHomeBinding!.Attribute("Command"))?.Contains("FitAllImagePreviewsCommand", StringComparison.Ordinal) == true,
            "KeyBinding Ctrl+Home phải trỏ tới FitAllImagePreviewsCommand");

        var btnFitMain = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "Button" && string.Equals((string?)el.Attribute(xNs + "Name"), "BtnFitImagePreview", StringComparison.Ordinal));
        var btnFitSlot = doc.Descendants().FirstOrDefault(el =>
            el.Name.LocalName == "Button" && string.Equals((string?)el.Attribute(xNs + "Name"), "BtnFitRecentSlotPreview", StringComparison.Ordinal));
        Assert(btnFitMain != null && ((string?)btnFitMain.Attribute("ToolTip"))?.Contains("Ctrl+Home", StringComparison.OrdinalIgnoreCase) == true,
            "BtnFitImagePreview phải có ToolTip nhắc phím tắt Ctrl+Home");
        Assert(btnFitSlot != null && ((string?)btnFitSlot.Attribute("ToolTip"))?.Contains("Ctrl+Home", StringComparison.OrdinalIgnoreCase) == true,
            "BtnFitRecentSlotPreview phải có ToolTip nhắc phím tắt Ctrl+Home");

        // 2. Kiểm tra HmiShortcutHelper đánh dấu Ctrl+Home là phím tắt hệ thống
        Assert(HmiShortcutHelper.IsReservedAppShortcut("Ctrl+Home"),
            "HmiShortcutHelper.IsReservedAppShortcut('Ctrl+Home') phải trả về true");

        // 3. Kiểm tra hành vi ViewModel (Headless)
        var vm = new ToolEditorViewModel();
        int mainFitCount = 0;
        int slotFitCount = 0;
        vm.RequestAutoFitImagePreview += () => mainFitCount++;
        vm.RequestAutoFitRecentSlotPreview += () => slotFitCount++;

        // 3a. Khi KHÔNG chạy liên tục: ResetQueueAndCounters không ép Fit View
        vm.ResetQueueAndCounters();
        Assert(mainFitCount == 0 && slotFitCount == 0,
            $"Khi không chạy liên tục, ResetQueueAndCounters không được ép auto-fit (main={mainFitCount}, slot={slotFitCount})");

        // 3b. FitAllImagePreviewsCommand luôn bắn cả 2 sự kiện khi dừng và khi chạy liên tục
        vm.FitAllImagePreviewsCommand.Execute(null);
        Assert(mainFitCount == 1 && slotFitCount == 1,
            $"FitAllImagePreviewsCommand phải bắn cả 2 sự kiện (main={mainFitCount}, slot={slotFitCount})");

        // 3c. Khi đang chạy liên tục: ExecuteResetSessionAndQueueCoreAsync bắn cả 2 sự kiện đúng 1 lần
        vm.IsRunningFolderFlow = true;
        mainFitCount = 0;
        slotFitCount = 0;
        vm.ExecuteResetSessionAndQueueCoreAsync().GetAwaiter().GetResult();
        Assert(mainFitCount == 1 && slotFitCount == 1,
            $"Reset Queue trong chế độ chạy liên tục phải bắn đúng 1 lần cả 2 sự kiện (main={mainFitCount}, slot={slotFitCount})");

        // 3d. Khi đang chạy liên tục + EnableRecentSlotCanvasRendering=false + JobStopPoint=0 -> vẫn bắn cả 2
        mainFitCount = 0;
        slotFitCount = 0;
        vm.EnableRecentSlotCanvasRendering = false;
        vm.JobStopPoint = 0;
        vm.ResetQueueAndCounters();
        Assert(mainFitCount == 1 && slotFitCount == 1,
            $"Khi tắt Render canvas & JobStopPoint=0, ResetQueueAndCounters lúc chạy liên tục vẫn phải Fit cả 2 preview (main={mainFitCount}, slot={slotFitCount})");

        vm.FitAllImagePreviewsCommand.Execute(null);
        Assert(mainFitCount == 2 && slotFitCount == 2,
            $"FitAllImagePreviewsCommand khi chạy liên tục phải bắn cả 2 sự kiện (main={mainFitCount}, slot={slotFitCount})");

        // 4. Kiểm tra trên luồng STA WPF thực tế với 2 ImageViewerControl
        Exception? staException = null;
        var staThread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                void PumpDispatcher(DispatcherPriority priority = DispatcherPriority.Background)
                {
                    dispatcher.Invoke(() => { }, priority);
                }

                var staVm = new ToolEditorViewModel();
                var viewerMain = new ImageViewerControl();
                var viewerSlot = new ImageViewerControl();
                var viewerZeroSize = new ImageViewerControl();

                staVm.RequestAutoFitImagePreview += () => dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => viewerMain.ResetView()));
                staVm.RequestAutoFitRecentSlotPreview += () => dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => viewerSlot.ResetView()));

                var bmpMain = BitmapSource.Create(800, 600, 96, 96, PixelFormats.Bgr24, null, new byte[800 * 600 * 3], 800 * 3);
                bmpMain.Freeze();
                var bmpSlot = BitmapSource.Create(640, 480, 96, 96, PixelFormats.Bgr24, null, new byte[640 * 480 * 3], 640 * 3);
                bmpSlot.Freeze();

                viewerMain.ImageSource = bmpMain;
                viewerSlot.ImageSource = bmpSlot;
                viewerZeroSize.ImageSource = bmpSlot;

                viewerMain.Measure(new System.Windows.Size(600, 400));
                viewerMain.Arrange(new System.Windows.Rect(0, 0, 600, 400));
                viewerMain.UpdateLayout();

                viewerSlot.Measure(new System.Windows.Size(600, 400));
                viewerSlot.Arrange(new System.Windows.Rect(0, 0, 600, 400));
                viewerSlot.UpdateLayout();

                viewerMain.ResetView();
                viewerSlot.ResetView();
                double defaultScaleMain = viewerMain.ViewportMatrix.M11;
                double defaultScaleSlot = viewerSlot.ViewportMatrix.M11;
                Assert(defaultScaleMain > 0 && defaultScaleSlot > 0, "Scale mặc định phải dương");

                // Zoom cả 2 viewer lên > 1.5x rồi nhấn FitAllImagePreviewsCommand (Ctrl+Home)
                viewerMain.ZoomIn(2.0);
                viewerSlot.ZoomIn(2.0);
                Assert(viewerMain.ViewportMatrix.M11 > defaultScaleMain * 1.5, "Viewer chính phải đang phóng to");
                Assert(viewerSlot.ViewportMatrix.M11 > defaultScaleSlot * 1.5, "Viewer nấc phải đang phóng to");

                staVm.FitAllImagePreviewsCommand.Execute(null);
                PumpDispatcher();

                Assert(Math.Abs(viewerMain.ViewportMatrix.M11 - defaultScaleMain) < 1e-3,
                    $"FitAllImagePreviews phải đưa viewer chính về scale mặc định ({defaultScaleMain:F4}), thực tế {viewerMain.ViewportMatrix.M11:F4}");
                Assert(Math.Abs(viewerSlot.ViewportMatrix.M11 - defaultScaleSlot) < 1e-3,
                    $"FitAllImagePreviews phải đưa viewer nấc về scale mặc định ({defaultScaleSlot:F4}), thực tế {viewerSlot.ViewportMatrix.M11:F4}");

                // Zoom cả 2 viewer lại, bật chế độ chạy liên tục + tắt Render canvas và gọi ResetQueueAndCounters()
                viewerMain.ZoomIn(2.0);
                viewerSlot.ZoomIn(2.0);
                staVm.IsRunningFolderFlow = true;
                staVm.EnableRecentSlotCanvasRendering = false;
                staVm.ResetQueueAndCounters();
                PumpDispatcher();

                Assert(Math.Abs(viewerMain.ViewportMatrix.M11 - defaultScaleMain) < 1e-3,
                    $"ResetQueueAndCounters khi chạy liên tục phải đưa viewer chính về scale mặc định ({defaultScaleMain:F4}), thực tế {viewerMain.ViewportMatrix.M11:F4}");
                Assert(Math.Abs(viewerSlot.ViewportMatrix.M11 - defaultScaleSlot) < 1e-3,
                    $"ResetQueueAndCounters khi chạy liên tục phải đưa viewer nấc về scale mặc định ({defaultScaleSlot:F4}), thực tế {viewerSlot.ViewportMatrix.M11:F4}");

                // Kiểm tra viewer kích thước 0x0 có ImageSource != null không bị vòng lặp Render vô hạn
                viewerZeroSize.ResetView();
                PumpDispatcher(DispatcherPriority.Render);
                PumpDispatcher(DispatcherPriority.ContextIdle);
                Assert(viewerZeroSize.ViewportMatrix.IsIdentity,
                    "Viewer kích thước 0x0 sau ResetView không được treo và phải giữ Matrix.Identity");
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (staException != null)
        {
            throw new Exception($"STA WPF test lỗi: {staException.Message}", staException);
        }

        Console.WriteLine("PASSED");
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Không tìm thấy file {Path.Combine(relativeParts)} từ {AppContext.BaseDirectory}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception($"[ASSERT FAILED] {message}");
        }
    }
}
