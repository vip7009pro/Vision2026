using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Views;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class RollDefectPartSequenceTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception($"[RollDefectPartSequenceTests FAILED] {message}");
        }
    }

    public static void RunAllTests()
    {
        Console.WriteLine("=== RUNNING ROLL DEFECT PART SEQUENCE TESTS (TASK 508) ===");
        Test_01_RecordOkAndVariousFailedTools();
        Test_02_PassingBlobDoesNotCreateFalseDefect();
        Test_03_MultiToolNgSamePartSpreadsUnpositionedX();
        Test_04_ThreadSafetySnapshotAndClone();
        Test_05_ResetSessionStartsFromPartOne();
        Test_06_ExportersJsonCsvHtmlPartSequence();
        Test_07_ViewModelAndControlOnStaThread();
        Test_08_LegacyEncoderRegression();
        Test_09_HorizontalMapDirectionAndClickSelectionDetails();
        Console.WriteLine("✅ ALL 9/9 ROLL DEFECT PART SEQUENCE TESTS PASSED!");
    }

    private static void Test_01_RecordOkAndVariousFailedTools()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-SEQ-01", 500.0, 0.0, "Job_A");

        // Part #1: OK
        var p1 = new InspectionResult { Pass = true };
        var rec1 = manager.RecordInspectionPart(p1, frameWidth: 1000, frameHeight: 800);
        Assert(rec1.Count == 0, "Part #1 OK must not record defects");

        // Part #2: DefectDetection NG
        var p2 = new InspectionResult
        {
            Pass = false,
            Defects = new DefectDetectionResult()
        };
        p2.Defects.Defects.Add(new DefectBlob(new OpenCvSharp.Rect(100, 50, 40, 20), 800.0, "Scratch"));
        var rec2 = manager.RecordInspectionPart(p2, frameWidth: 1000, frameHeight: 800);
        Assert(rec2.Count == 1 && rec2[0].PartIndex == 2, "Part #2 must have PartIndex=2");
        Assert(Math.Abs(rec2[0].NormalizedX - 0.12) < 0.005, $"Part #2 NormalizedX expected ~0.12, got {rec2[0].NormalizedX}");
        Assert(rec2[0].DetailMessage.Contains("Scratch"), "Part #2 detail must contain defect type");

        // Part #3: BlobDetection NG
        var p3 = new InspectionResult { Pass = false };
        p3.BlobDetections.Add(new BlobDetectionResult(
            "SpotBlob",
            Count: 2,
            Blobs: new List<BlobInfo>
            {
                new(new OpenCvSharp.Rect(450, 100, 30, 30), new Point2d(465, 115), 900.0)
            },
            Pass: false,
            MaxAllowedBlobs: 0));
        var rec3 = manager.RecordInspectionPart(p3, frameWidth: 1000, frameHeight: 800);
        Assert(rec3.Count == 1 && rec3[0].PartIndex == 3 && rec3[0].DefectType == "Blob: SpotBlob", "Part #3 Blob NG mismatch");

        // Part #4: SurfaceCompare NG (no blob list -> summary item)
        var p4 = new InspectionResult { Pass = false };
        p4.SurfaceCompares.Add(new SurfaceCompareResult("TopSurface", 3, 250.0, new List<SurfaceCompareDefect>(), Pass: false));
        var rec4 = manager.RecordInspectionPart(p4, frameWidth: 1000, frameHeight: 800);
        Assert(rec4.Count == 1 && rec4[0].PartIndex == 4 && rec4[0].DefectType == "Surface: TopSurface", "Part #4 Surface NG mismatch");

        // Part #5: ObjectCounting NG
        var p5 = new InspectionResult { Pass = false };
        p5.ObjectCountings.Add(new ObjectCountingResult("PillCount", 8, 10, 10, 10, Pass: false, new List<DetectedObject>()));
        var rec5 = manager.RecordInspectionPart(p5, frameWidth: 1000, frameHeight: 800);
        Assert(rec5.Count == 1 && rec5[0].PartIndex == 5 && rec5[0].DefectType == "ObjectCounting: PillCount", "Part #5 OC NG mismatch");

        // Part #6: OCR NG
        var p6 = new InspectionResult { Pass = false };
        p6.Ocrs.Add(new OcrResult("LotOcr", true, "AB1", 0.9, new OpenCvSharp.Rect(700, 200, 100, 40), 0.0, false, "AB2", new List<OcrCharResult>(), "Mismatch"));
        var rec6 = manager.RecordInspectionPart(p6, frameWidth: 1000, frameHeight: 800);
        Assert(rec6.Count == 1 && rec6[0].PartIndex == 6 && rec6[0].DefectType == "OCR: LotOcr", "Part #6 OCR NG mismatch");
        Assert(Math.Abs(rec6[0].NormalizedX - 0.75) < 0.005, $"Part #6 OCR NormalizedX expected ~0.75, got {rec6[0].NormalizedX}");

        // Part #7: Distance NG
        var p7 = new InspectionResult { Pass = false };
        p7.Distances.Add(new DistanceCheckResult("WidthGap", "A", "B", 12.5, 10.0, 0.5, -0.5, false));
        var rec7 = manager.RecordInspectionPart(p7, frameWidth: 1000, frameHeight: 800);
        Assert(rec7.Count == 1 && rec7[0].PartIndex == 7 && rec7[0].DefectType == "Distance: WidthGap", "Part #7 Distance NG mismatch");

        // Part #8: Origin NG
        var p8 = new InspectionResult
        {
            Pass = false,
            Origin = new PointMatchResult("MainOrigin", new Point2d(200, 300), new OpenCvSharp.Rect(150, 250, 100, 100), 0.42, 0.75, Pass: false, AngleDeg: 0.0)
        };
        var rec8 = manager.RecordInspectionPart(p8, frameWidth: 1000, frameHeight: 800);
        Assert(rec8.Count == 1 && rec8[0].PartIndex == 8 && rec8[0].DefectType == "Origin: MainOrigin", "Part #8 Origin NG mismatch");
        Assert(Math.Abs(rec8[0].NormalizedX - 0.20) < 0.005, $"Part #8 Origin NormalizedX expected ~0.20, got {rec8[0].NormalizedX}");

        // Part #9: Generic !Pass fallback
        var p9 = new InspectionResult { Pass = false };
        var rec9 = manager.RecordInspectionPart(p9, frameWidth: 1000, frameHeight: 800);
        Assert(rec9.Count == 1 && rec9[0].PartIndex == 9 && rec9[0].DefectType == "Inspection_NG", "Part #9 generic NG mismatch");

        // Part #10: OK
        var p10 = new InspectionResult { Pass = true };
        manager.RecordInspectionPart(p10, frameWidth: 1000, frameHeight: 800);

        var snap = manager.GetSnapshot();
        Assert(snap.TotalPartsInspected == 10, $"Expected 10 parts, got {snap.TotalPartsInspected}");
        Assert(snap.OkPartsCount == 2, $"Expected 2 OK parts, got {snap.OkPartsCount}");
        Assert(snap.NgPartsCount == 8, $"Expected 8 NG parts, got {snap.NgPartsCount}");
        Assert(snap.TotalDefectsCount == 8, $"Expected 8 defects, got {snap.TotalDefectsCount}");
        Assert(Math.Abs(snap.QualityYieldPercentage - 20.0) < 0.001, $"Expected Yield 20.0%, got {snap.QualityYieldPercentage}");
        Assert(snap.Defects.All(d => d.NormalizedX >= 0.0 && d.NormalizedX <= 1.0), "All NormalizedX must be within [0..1]");
        Console.WriteLine("  [1/8] Record OK + all major NG tool types: PASS");
    }

    private static void Test_02_PassingBlobDoesNotCreateFalseDefect()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-SEQ-02");

        var res = new InspectionResult { Pass = true };
        res.BlobDetections.Add(new BlobDetectionResult(
            "ValidBlobs",
            Count: 3,
            Blobs: new List<BlobInfo>
            {
                new(new OpenCvSharp.Rect(10, 10, 5, 5), new Point2d(12.5, 12.5), 25.0),
                new(new OpenCvSharp.Rect(40, 10, 5, 5), new Point2d(42.5, 12.5), 25.0),
                new(new OpenCvSharp.Rect(70, 10, 5, 5), new Point2d(72.5, 12.5), 25.0)
            },
            Pass: true,
            MaxAllowedBlobs: 5));

        var recorded = manager.RecordInspectionPart(res, frameWidth: 200, frameHeight: 200);
        Assert(recorded.Count == 0, "Passing BlobDetection must NOT create defects in RecordInspectionPart");
        var snap = manager.GetSnapshot();
        Assert(snap.TotalPartsInspected == 1 && snap.OkPartsCount == 1 && snap.NgPartsCount == 0, "Part counters mismatch for passing Blob");
        Console.WriteLine("  [2/8] Passing BlobDetection ignored: PASS");
    }

    private static void Test_03_MultiToolNgSamePartSpreadsUnpositionedX()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-SEQ-03");

        var res = new InspectionResult { Pass = false };
        res.Lines.Add(new LineDetectResult("L1", default, default, 0.0, false));
        res.Conditions.Add(new ConditionResult("Cond1", "A > 1", false, null));
        res.ColorDiffs.Add(new ColorDiffResult("Color1", false, 50, 0, 0, 60, 0, 0, 10.0, 3.0));

        var recorded = manager.RecordInspectionPart(res, frameWidth: 1000, frameHeight: 1000);
        Assert(recorded.Count == 3, $"Expected 3 defects on 1 part, got {recorded.Count}");
        Assert(recorded.All(d => d.PartIndex == 1), "All 3 defects must share PartIndex=1");
        Assert(recorded.Select(d => Math.Round(d.NormalizedX, 3)).Distinct().Count() == 3, "Unpositioned defects on the same part must be spread across NormalizedX");

        var snap = manager.GetSnapshot();
        Assert(snap.TotalPartsInspected == 1 && snap.NgPartsCount == 1 && snap.TotalDefectsCount == 3, "Part/Defect counts mismatch for multi-tool NG");
        Console.WriteLine("  [3/8] Multi-tool NG on same part & NormalizedX spread: PASS");
    }

    private static void Test_04_ThreadSafetySnapshotAndClone()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-SEQ-04");

        // Record only OK parts first and ensure DefectRevision stays unchanged
        manager.RecordInspectionPart(new InspectionResult { Pass = true });
        long revAfterFirstOk = manager.DefectRevision;
        manager.RecordInspectionPart(new InspectionResult { Pass = true });
        Assert(manager.DefectRevision == revAfterFirstOk, "DefectRevision must NOT increment for OK-only parts");

        Exception? readerError = null;
        using var cts = new CancellationTokenSource();

        var reader = Task.Run(() =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    var snap = manager.GetSnapshot();
                    _ = snap.Defects.Count;
                    var clone = manager.CreateSessionClone();
                    _ = clone.Defects.Count;
                }
            }
            catch (Exception ex)
            {
                readerError = ex;
            }
        });

        for (int i = 0; i < 2000; i++)
        {
            if (i % 10 == 0)
            {
                var ng = new InspectionResult { Pass = false };
                ng.Conditions.Add(new ConditionResult("C", "false", false, null));
                manager.RecordInspectionPart(ng);
            }
            else
            {
                manager.RecordInspectionPart(new InspectionResult { Pass = true });
            }
        }

        cts.Cancel();
        reader.Wait();
        Assert(readerError == null, $"Reader threw exception during concurrent updates: {readerError}");

        var finalSnap = manager.GetSnapshot();
        Assert(finalSnap.TotalPartsInspected == 2002, $"Expected 2002 parts, got {finalSnap.TotalPartsInspected}");
        Assert(finalSnap.NgPartsCount == 200 && finalSnap.OkPartsCount == 1802, "Concurrent OK/NG totals mismatch");
        Console.WriteLine("  [4/8] Thread-safe Snapshot & Clone (2,000 parts): PASS");
    }

    private static void Test_05_ResetSessionStartsFromPartOne()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-OLD");
        manager.RecordInspectionPart(new InspectionResult { Pass = true });
        manager.RecordErrorPart("Camera timeout");

        manager.StartNewSession("ROLL-NEW", 500.0, 0.0, "NewJob");
        var snapEmpty = manager.GetSnapshot();
        Assert(snapEmpty.TotalPartsInspected == 0 && snapEmpty.TotalDefectsCount == 0 && snapEmpty.OkPartsCount == 0 && snapEmpty.NgPartsCount == 0,
            "Reset session must clear all part/defect counters");
        Assert(snapEmpty.JobName == "NewJob", "Reset session must preserve provided jobName");

        var ng = new InspectionResult { Pass = false };
        ng.Lines.Add(new LineDetectResult("Edge", default, default, 0.0, false));
        var rec = manager.RecordInspectionPart(ng);
        Assert(rec.Count == 1 && rec[0].PartIndex == 1, "First part after reset must be PartIndex=1");
        Console.WriteLine("  [5/8] Reset session restarts at #1: PASS");
    }

    private static void Test_06_ExportersJsonCsvHtmlPartSequence()
    {
        var manager = new RollDefectManager();
        manager.StartNewSession("ROLL-EXP-01", 500.0, 0.0, "Job_<Escape>");
        manager.RecordInspectionPart(new InspectionResult { Pass = true });
        manager.RecordInspectionPart(new InspectionResult { Pass = true });

        var ng = new InspectionResult { Pass = false };
        ng.Ocrs.Add(new OcrResult("Lot", true, "A\"B<1>", 0.9, new OpenCvSharp.Rect(400, 100, 120, 40), 0.0, false, "XYZ", new List<OcrCharResult>(), "Mismatch"));
        manager.RecordInspectionPart(ng, frameWidth: 1000, frameHeight: 800);

        var session = manager.CreateSessionClone();
        string tempDir = Path.Combine(Path.GetTempPath(), "Vision2026_RollPartSeq_Test");
        Directory.CreateDirectory(tempDir);

        string jsonPath = Path.Combine(tempDir, "roll.json");
        string csvPath = Path.Combine(tempDir, "roll.csv");
        string htmlPath = Path.Combine(tempDir, "roll.html");

        RollReportExporter.ExportToJson(session, jsonPath);
        RollReportExporter.ExportToCsv(session, csvPath);
        RollReportExporter.ExportToHtmlCertificate(session, htmlPath);

        string json = File.ReadAllText(jsonPath);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert(root.GetProperty("totalPartsInspected").GetInt64() == 3, "JSON totalPartsInspected mismatch");
            Assert(root.GetProperty("okPartsCount").GetInt64() == 2, "JSON okPartsCount mismatch");
            Assert(root.GetProperty("ngPartsCount").GetInt64() == 1, "JSON ngPartsCount mismatch");
            var def0 = root.GetProperty("defects")[0];
            Assert(def0.GetProperty("partIndex").GetInt64() == 3, "JSON defect partIndex mismatch");
        }

        string csv = File.ReadAllText(csvPath);
        Assert(csv.StartsWith("Index,PartIndex,DefectType,Severity,HorizontalPos_Pct,Width_Px,Height_Px,Detail,Timestamp"), "CSV header mismatch");
        Assert(csv.Contains("1,3,\"OCR: Lot\",\"Reject\""), "CSV defect row mismatch");
        Assert(csv.Contains("\"\""), "CSV quotes must be escaped");

        string html = File.ReadAllText(htmlPath);
        Assert(html.Contains("STT Con Hàng") && html.Contains("#3"), "HTML must contain part sequence column and #3");
        Assert(html.Contains("Job_&lt;Escape&gt;") && html.Contains("&lt;1&gt;"), "HTML must escape untrusted text");
        Assert(html.Contains("GRADE B / REJECT"), "HTML badge must show reject when NG parts exist");
        Console.WriteLine("  [6/8] RollReportExporter (JSON, CSV, HTML): PASS");
    }

    private static void Test_07_ViewModelAndControlOnStaThread()
    {
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert(RollDefectMapControl.ComputeNiceIntegerStep(10) == 1, "Step(10) should be 1");
                Assert(RollDefectMapControl.ComputeNiceIntegerStep(50) == 5, "Step(50) should be 5");
                Assert(RollDefectMapControl.ComputeNiceIntegerStep(100) == 10, "Step(100) should be 10");
                Assert(RollDefectMapControl.ComputeNiceIntegerStep(370) == 50, "Step(370) should be 50");
                Assert(RollDefectMapControl.ComputeNiceIntegerStep(1200) == 200, "Step(1200) should be 200");

                var manager = new RollDefectManager();
                manager.StartNewSession("ROLL-UI-01", 500.0, 0.0, "UiJob");
                using var motion = new PlcMotionSyncService(null);
                using var shift = new ShiftRegisterTracker(null);

                using var vm = new RollDefectMapViewModel(manager, motion, shift, () => "UiJob");
                manager.RecordInspectionPart(new InspectionResult { Pass = true });
                var ng1 = new InspectionResult { Pass = false };
                ng1.Lines.Add(new LineDetectResult("LineA", default, default, 0.0, false));
                manager.RecordInspectionPart(ng1);

                var ng2 = new InspectionResult { Pass = false };
                ng2.Lines.Add(new LineDetectResult("LineA", default, default, 0.0, false));
                ng2.Conditions.Add(new ConditionResult("CondB", "x > 0", false, null));
                manager.RecordInspectionPart(ng2);

                vm.RefreshNow();
                Assert(vm.TotalPartsInspected == 3 && vm.OkPartsCount == 1 && vm.NgPartsCount == 2, "VM part counters mismatch");
                Assert(vm.TotalDefectsCount == 3, $"VM TotalDefectsCount expected 3, got {vm.TotalDefectsCount}");
                Assert(vm.DefectItems.Count == 3 && vm.DefectItems[0].PartIndex == 3, "VM DefectItems must list newest part first");
                Assert(vm.DefectTypeSummaries.Count == 2 && vm.DefectTypeSummaries[0].DefectType == "Line: LineA" && vm.DefectTypeSummaries[0].Count == 2,
                    "VM DefectTypeSummaries grouping mismatch");

                var ctrl = new RollDefectMapControl
                {
                    Session = vm.Session,
                    DefectsSnapshot = vm.DefectsSnapshot,
                    TotalPartsInspected = vm.TotalPartsInspected,
                    DataRevision = vm.DataRevision,
                    SelectedDefect = vm.DefectItems[0]
                };
                ctrl.Measure(new System.Windows.Size(640, 420));
                ctrl.Arrange(new System.Windows.Rect(0, 0, 640, 420));
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert(staError == null, $"STA UI test failed: {staError}");
        Console.WriteLine("  [7/8] RollDefectMapViewModel & RollDefectMapControl (STA): PASS");
    }

    private static void Test_08_LegacyEncoderRegression()
    {
        CameraTest.TestRollDefectManagerAndShiftRegister();
        CameraTest.TestPhase5IndustrialHandshakeAndSoakTest();
        CameraTest.TestIndustrialUIAndQueueVisualization();
        Console.WriteLine("  [8/9] Legacy encoder/soak/UI regression tests: PASS");
    }

    private static void Test_09_HorizontalMapDirectionAndClickSelectionDetails()
    {
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            try
            {
                // 1. Verify Left -> Right (#1 -> #N on X-axis) and Top -> Bottom (0% -> 100% on Y-axis)
                var d1 = new RollDefectItem { PartIndex = 1, NormalizedX = 0.2, DefectType = "Scratch", DetailMessage = "Scratch A" };
                var d2 = new RollDefectItem { PartIndex = 5, NormalizedX = 0.8, DefectType = "PinHole", DetailMessage = "PinHole B" };
                var d3 = new RollDefectItem { PartIndex = 10, NormalizedX = 0.5, DefectType = "Blob", DetailMessage = "Blob C" };

                var p1 = RollDefectMapControl.ComputeDefectPoint(d1, plotW: 500, plotH: 200, displayMaxParts: 10);
                var p2 = RollDefectMapControl.ComputeDefectPoint(d2, plotW: 500, plotH: 200, displayMaxParts: 10);
                var p3 = RollDefectMapControl.ComputeDefectPoint(d3, plotW: 500, plotH: 200, displayMaxParts: 10);

                Assert(p1.X < p2.X && p2.X < p3.X, $"Expected X increasing left-to-right, got p1.X={p1.X}, p2.X={p2.X}, p3.X={p3.X}");
                Assert(p1.Y < p2.Y, $"Expected Y increasing with NormalizedX (0.2 < 0.8), got p1.Y={p1.Y}, p2.Y={p2.Y}");

                // 2. Verify ViewModel detail card properties & navigation commands
                var manager = new RollDefectManager();
                manager.StartNewSession("ROLL-CLICK-01", 500.0, 0.0, "ClickJob");
                using var motion = new PlcMotionSyncService(null);
                using var shift = new ShiftRegisterTracker(null);
                using var vm = new RollDefectMapViewModel(manager, motion, shift, () => "ClickJob");

                var part1 = new InspectionResult { Pass = false };
                part1.Lines.Add(new LineDetectResult("TopEdge", default, default, 0.0, false));
                manager.RecordInspectionPart(part1);

                var part2 = new InspectionResult { Pass = false };
                part2.Lines.Add(new LineDetectResult("LeftEdge", default, default, 0.0, false));
                part2.Conditions.Add(new ConditionResult("GapCheck", "G > 1", false, null));
                manager.RecordInspectionPart(part2);

                vm.RefreshNow();
                Assert(!vm.HasSelectedDefect, "Initially no defect should be selected");

                // Simulate clicking defect #2 (first defect on part 2)
                var clicked = vm.DefectsSnapshot.First(d => d.PartIndex == 2 && d.DefectType == "Line: LeftEdge");
                vm.SelectedDefect = clicked;

                Assert(vm.HasSelectedDefect, "HasSelectedDefect must be true after selecting a dot");
                Assert(vm.SelectedDefectPartTitle == "Con hàng #2", $"Unexpected title: {vm.SelectedDefectPartTitle}");
                Assert(vm.SelectedDefectTypeText == "Line: LeftEdge", $"Unexpected type: {vm.SelectedDefectTypeText}");
                Assert(!string.IsNullOrWhiteSpace(vm.SelectedDefectDetailText), "SelectedDefectDetailText must not be empty");
                Assert(vm.SelectedDefectPositionText.Contains("Vị trí trên ảnh:"), "SelectedDefectPositionText must include position");
                Assert(!string.IsNullOrWhiteSpace(vm.SelectedDefectTimestampText), "SelectedDefectTimestampText must not be empty");
                Assert(vm.HasMultipleDefectsOnSelectedPart, "Part #2 has 2 defects so HasMultipleDefectsOnSelectedPart must be true");
                Assert(vm.SelectedDefectSamePartText.Contains("2 vết lỗi"), $"Unexpected same-part text: {vm.SelectedDefectSamePartText}");

                // Navigate previous / next / close
                vm.SelectNextDefectCommand.Execute(null);
                Assert(vm.SelectedDefect != null && vm.SelectedDefect.DefectType == "Condition: GapCheck", "SelectNextDefect must advance right");
                vm.SelectPreviousDefectCommand.Execute(null);
                Assert(ReferenceEquals(vm.SelectedDefect, clicked), "SelectPreviousDefect must step back left");
                vm.ClearSelectedDefectCommand.Execute(null);
                Assert(!vm.HasSelectedDefect, "ClearSelectedDefect must hide the detail card");

                // 3. Instantiate RollDefectMapWindow on STA thread to verify XAML parses and binds cleanly
                var win = new RollDefectMapWindow(vm);
                win.Measure(new System.Windows.Size(1180, 760));
                win.Arrange(new System.Windows.Rect(0, 0, 1180, 760));
                win.Close();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert(staError == null, $"Test_09 STA failed: {staError}");
        Console.WriteLine("  [9/9] Horizontal map direction, click detail card, nav & XAML window init (STA): PASS");
    }
}
