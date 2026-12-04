using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Converters;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử tự động cho Task 477:
///  1. Bố cục & style mới của Graph Node trên Canvas Tool Editor (theme-adaptive, Width=180, Header + Meta + Ports + NodeStatusBar).
///  2. Hình học NodeHeight, tọa độ tâm Port và neo dây nối Edge chính xác.
///  3. Đánh giá trạng thái OK (Xanh) / NG (Đỏ) / Chưa có kết quả (Xám) cho mọi loại tool qua GraphNodeStatusEvaluator.
///  4. Đồng bộ ExecutionStatus và reset về Xám trong ToolEditorViewModel.UpdateNodeExecutionTimes().
///  5. ToolToColorConverter & ToolToIconConverter bao phủ đầy đủ và trả về Frozen SolidColorBrush.
/// </summary>
public static class GraphNodeLayoutAndStatusTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("🧩 RUNNING GRAPH NODE LAYOUT & STATUS BAR TESTS (TASK 477)");
        Console.WriteLine("=========================================================");

        Test_01_XamlGraphNodeTemplate_ThemeAdaptive_And_StatusBar();
        Test_02_NodeGeometry_And_EdgeAnchorAlignment();
        Test_03_StatusEvaluator_AllToolTypes_Ok_Ng_And_Skipped();
        Test_04_ViewModel_UpdateNodeExecutionTimes_SyncsStatusAndResetsOnNull();
        Test_05_ToolConverters_FrozenBrushes_And_Coverage();

        Console.WriteLine("✅ ALL GRAPH NODE LAYOUT & STATUS BAR TESTS PASSED (5/5)!");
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

    private static void Test_01_XamlGraphNodeTemplate_ThemeAdaptive_And_StatusBar()
    {
        Console.Write("--- [1/5] Kiểm tra XAML Graph Node template: theme-adaptive, thanh màu OK/NG/Xám, giữ wiring port... ");

        string root = FindRepoRoot();
        string xamlPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement? FindByName(string name) =>
            doc.Descendants().FirstOrDefault(el => el.Attribute(x + "Name")?.Value == name);

        var shadowLayer = FindByName("NodeShadowLayer");
        var card = FindByName("NodeCardBorder");
        var header = FindByName("NodeHeaderBorder");
        var statusBar = FindByName("NodeStatusBar");

        Assert(shadowLayer != null, "Thiếu NodeShadowLayer tách rời khỏi NodeCardBorder trong ToolEditorView.xaml");
        Assert(shadowLayer!.Attribute("IsHitTestVisible")?.Value == "False", "NodeShadowLayer phải có IsHitTestVisible=\"False\"");
        Assert(card != null, "Thiếu NodeCardBorder trong ToolEditorView.xaml");
        Assert(header != null, "Thiếu NodeHeaderBorder trong ToolEditorView.xaml");
        Assert(statusBar != null, "Thiếu NodeStatusBar ở cạnh dưới node trong ToolEditorView.xaml");

        Assert(card!.Element(p + "Border.Effect") == null,
            "NodeCardBorder KHÔNG được chứa Border.Effect vì Effect sẽ rasterize & làm mờ chữ khi zoom");
        Assert(card.Attribute("BorderThickness")?.Value == "2", "NodeCardBorder phải dùng BorderThickness=\"2\"");
        Assert(card.Attribute("UseLayoutRounding")?.Value == "True", "NodeCardBorder phải bật UseLayoutRounding=\"True\"");
        Assert(card.Attribute("SnapsToDevicePixels")?.Value == "True", "NodeCardBorder phải bật SnapsToDevicePixels=\"True\"");
        Assert(card.Attribute("TextOptions.TextFormattingMode")?.Value == "Display",
            "NodeCardBorder phải bật TextOptions.TextFormattingMode=\"Display\"");
        Assert(card.Attribute("TextOptions.TextRenderingMode")?.Value == "ClearType",
            "NodeCardBorder phải bật TextOptions.TextRenderingMode=\"ClearType\"");

        var nodeRootGrid = card.Parent as XElement;
        Assert(nodeRootGrid != null && nodeRootGrid.Attribute("Width")?.Value == "180",
            "Root Grid của Graph Node phải có Width=\"180\"");
        Assert(ReferenceEquals(shadowLayer.Parent, nodeRootGrid) && !card.Descendants().Contains(shadowLayer),
            "NodeShadowLayer phải là sibling phía sau NodeCardBorder, không lồng bên trong");

        var cardXml = card.ToString();
        Assert(cardXml.Contains("PanelBackgroundBrush"), "NodeCardBorder phải dùng DynamicResource PanelBackgroundBrush");
        Assert(cardXml.Contains("PanelAltBackgroundBrush"), "NodeHeaderBorder phải dùng DynamicResource PanelAltBackgroundBrush");
        Assert(cardXml.Contains("TextBrush"), "Graph Node phải dùng DynamicResource TextBrush");
        Assert(cardXml.Contains("TextMutedBrush"), "Graph Node phải dùng DynamicResource TextMutedBrush");
        Assert(!cardXml.Contains("\"#FFF\""), "Không được hardcode nền trắng #FFF trên Graph Node");
        Assert(!cardXml.Contains("\"#FFF8E1\""), "Không được hardcode nền #FFF8E1 trên Graph Node");

        var statusXml = statusBar!.ToString();
        Assert(statusXml.Contains("#64748B"), "NodeStatusBar phải có màu mặc định xám #64748B khi chưa có kết quả");
        Assert(statusXml.Contains("Value=\"Ok\"") && statusXml.Contains("#22C55E"),
            "NodeStatusBar phải có DataTrigger ExecutionStatus=Ok màu xanh #22C55E");
        Assert(statusXml.Contains("Value=\"Ng\"") && statusXml.Contains("#EF4444"),
            "NodeStatusBar phải có DataTrigger ExecutionStatus=Ng màu đỏ #EF4444");
        Assert(statusXml.Contains("ExecutionStatusText"),
            "NodeStatusBar phải bind ExecutionStatusText để hiển thị OK/NG");

        Assert(cardXml.Contains("Tag=\"{Binding Tag}\""), "Port Grid phải giữ nguyên Tag=\"{Binding Tag}\" cho hit-test");
        Assert(cardXml.Contains("MouseLeftButtonDown=\"OutPort_MouseLeftButtonDown\""),
            "OutPort phải giữ nguyên handler OutPort_MouseLeftButtonDown");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_NodeGeometry_And_EdgeAnchorAlignment()
    {
        Console.Write("--- [2/5] Kiểm tra NodeHeight, tọa độ tâm Port và neo dây nối ToolGraphEdgeViewModel... ");

        var cam = new ToolGraphNodeViewModel { Id = "n1", Type = "ImageSource", RefName = "CAM1", X = 100, Y = 200 };
        cam.EnsurePortsInitialized();
        // ImageSource: 0 InPorts, 1 OutPort => portCount = 1 => 98.0px
        Assert(Math.Abs(cam.NodeHeight - 98.0) < 1e-6, $"ImageSource NodeHeight phải là 98.0, thực tế {cam.NodeHeight}");

        var dist = new ToolGraphNodeViewModel { Id = "n2", Type = "Distance", RefName = "D1", X = 400, Y = 200 };
        dist.EnsurePortsInitialized();
        // Distance: 2 InPorts, 1 OutPort => portCount = 2 => 120.0px
        Assert(Math.Abs(dist.NodeHeight - 120.0) < 1e-6, $"Distance NodeHeight phải là 120.0, thực tế {dist.NodeHeight}");

        var cond = new ToolGraphNodeViewModel { Id = "n3", Type = "Condition", RefName = "C1", InputCount = 3, X = 700, Y = 200 };
        cond.EnsurePortsInitialized();
        // Condition (InputCount=3): 3 InPorts => 142.0px
        Assert(Math.Abs(cond.NodeHeight - 142.0) < 1e-6, $"Condition(3) NodeHeight phải là 142.0, thực tế {cond.NodeHeight}");
        Assert(Math.Abs(ToolGraphNodeViewModel.PortAreaTopOffset - 56.0) < 1e-6,
            $"PortAreaTopOffset phải là số nguyên 56.0, thực tế {ToolGraphNodeViewModel.PortAreaTopOffset}");

        double expectedOutY = ToolGraphNodeViewModel.PortAreaTopOffset + ToolGraphNodeViewModel.PortItemHeight / 2.0;
        double expectedP2InY = ToolGraphNodeViewModel.PortAreaTopOffset + ToolGraphNodeViewModel.PortItemHeight + ToolGraphNodeViewModel.PortItemHeight / 2.0;
        Assert(Math.Abs(cam.GetOutPortCenterY("Image") - expectedOutY) < 1e-6, "Tâm OutPort(0) không khớp hằng số");
        Assert(Math.Abs(dist.GetInPortCenterY("P2") - expectedP2InY) < 1e-6, "Tâm InPort(1) không khớp hằng số");

        var edge = new ToolGraphEdgeViewModel(cam, dist, "Image", "P2");
        var pg = edge.PathData as PathGeometry;
        Assert(pg != null && pg.Figures.Count == 1, "PathData của Edge phải là PathGeometry hợp lệ");
        var fig = pg!.Figures[0];
        var seg = fig.Segments[0] as BezierSegment;
        Assert(seg != null, "Edge phải dùng BezierSegment");

        Assert(Math.Abs(fig.StartPoint.X - (cam.X + ToolGraphNodeViewModel.DefaultNodeWidth)) < 1e-6,
            $"StartPoint.X phải tại mép phải node nguồn ({cam.X + ToolGraphNodeViewModel.DefaultNodeWidth}), thực tế {fig.StartPoint.X}");
        Assert(Math.Abs(fig.StartPoint.Y - (cam.Y + expectedOutY)) < 1e-6,
            "StartPoint.Y phải khớp tâm OutPort");
        Assert(Math.Abs(seg!.Point3.X - dist.X) < 1e-6,
            $"EndPoint.X phải tại mép trái node đích ({dist.X}), thực tế {seg.Point3.X}");
        Assert(Math.Abs(seg.Point3.Y - (dist.Y + expectedP2InY)) < 1e-6,
            "EndPoint.Y phải khớp tâm InPort P2");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_StatusEvaluator_AllToolTypes_Ok_Ng_And_Skipped()
    {
        Console.Write("--- [3/5] Kiểm tra GraphNodeStatusEvaluator cho mọi loại tool (OK / NG / Skipped-None)... ");

        Assert(GraphNodeStatusEvaluator.Evaluate(new ToolGraphNodeViewModel { Type = "Origin", RefName = "Origin" }, null) == NodeExecutionStatus.None,
            "Khi result == null phải trả về None (Xám)");

        // Trường hợp chạy có cả OK, NG và tool không có kết quả
        var res = new InspectionResult { Pass = false };
        res.Timings.SourceNodeNames.Add("CAM1");
        res.Timings.NodeTimings["CAM1"] = 4;
        res.Timings.NodeTimings["PRE1"] = 6;
        res.Timings.NodeTimings["TR1"] = 1;
        res.Origin = new PointMatchResult("Origin", new Point2d(10, 10), new OpenCvSharp.Rect(0, 0, 20, 20), 0.99, 0.7, true, 0);
        res.Points.Add(new PointMatchResult("PT1", new Point2d(5, 5), default, 0.9, 0.7, true, 0));
        res.Points.Add(new PointMatchResult("PT2", new Point2d(0, 0), default, 0.3, 0.7, false, 0));
        res.Lines.Add(new LineDetectResult("LN1", new Point2d(0, 0), new Point2d(10, 0), 10, true));
        res.Lines.Add(new LineDetectResult("LN2", default, default, 0, false));
        res.Calipers.Add(new CaliperResult("CAL1", false, new List<CaliperEdgePoint>(), default, default, 0));
        res.CircleFinders.Add(new CircleFinderResult("CIR1", true, new Point2d(50, 50), 12, 0.95));
        res.Distances.Add(new DistanceCheckResult("D1", "PT1", "PT2", 10, 10, 1, -1, true));
        res.LineToLineDistances.Add(new SegmentDistanceResult("LLD1", "LN1", "LN2", 5, 5, 1, -1, false, default, default));
        res.PointToLineDistances.Add(new SegmentDistanceResult("PLD1", "PT1", "LN1", 3, 3, 1, -1, true, default, default));
        res.SegmentLineDistances.Add(new SegmentDistanceResult("SLD1", "LN1", "LN2", 4, 4, 1, -1, false, default, default));
        res.Angles.Add(new AngleResult("ANG1", "LN1", "LN2", 90, 90, 2, -2, true, true, default, default, default));
        res.Diameters.Add(new DiameterResult("DIA1", "CIR1", true, 24, 24, 1, -1, true, new Point2d(50, 50), 12));
        res.EdgePairs.Add(new EdgePairResult("EP1", "LN1", "LN2", true, default, default, default, default, 10, 10, 1, -1, true, default, default));
        res.EdgePairDetections.Add(new EdgePairDetectResult("EPD1", true, default, default, default, default, 10, 10, 1, -1, false, default, default, new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>()));
        res.LinePairDetections.Add(new LinePairDetectionResult("LPD1", true, default, default, default, default, 8, 8, 1, -1, true, default, default));
        res.BlobDetections.Add(new BlobDetectionResult("B1", 0, new List<BlobInfo>(), true));
        res.SurfaceCompares.Add(new SurfaceCompareResult("SC1", 2, 45, new List<SurfaceCompareDefect>(), false));
        res.ContourCompares.Add(new ContourCompareResult("CC1", true, true, 0.02, 1.0, 0.5, 0.5));
        res.ObjectCountings.Add(new ObjectCountingResult("OC1", 5, 6, 6, 6, false, new List<DetectedObject>()));
        res.CodeDetections.Add(new CodeDetectionResult("QR1", true, "ABC", default, 0, true, "ABC"));
        res.Ocrs.Add(new OcrResult("OCR1", true, "2026", 0.95, default, 0, true, "2026", new List<OcrCharResult>(), ""));
        res.ColorDiffs.Add(new ColorDiffResult("CD1", false, 5.2, 3.0, 50, 0, 0, 50, 4, 3));
        res.Conditions.Add(new ConditionResult("COND1", "D1 > 0", false, "Fail"));
        res.Crops.Add(new CropResult("CROP1", true, 100, 100));
        res.ImgArithmetics.Add(new ImgArithmeticResult("ARITH1", false, ImgArithmeticOp.ADD, 100, 100));
        res.CreatePoints.Add(new CreatePointResult("CP1", true, 1, 2));
        res.CreateLines.Add(new CreateLineResult("CL1", true, 0, 0, 10, 10, 45, 14.1));
        res.CreateRects.Add(new CreateRectResult("CR1", false, 0, 0, 10, 10, 0, RectAnchorPosition.TopLeft, 0, 0));
        res.CreateCircles.Add(new CreateCircleResult("CCIR1", true, 10, 10, 5));
        res.ImageOutputs.Add(new ImageOutputResult("IO_OK", true, "out.png"));
        res.ImageOutputs.Add(new ImageOutputResult("IO_NG", false, "", "Disk full"));
        res.DbResults.Add(new DbResult { NodeName = "DB_OK", Executed = true, Success = true });
        res.DbResults.Add(new DbResult { NodeName = "DB_NG", Executed = true, Success = false });
        res.DbResults.Add(new DbResult { NodeName = "DB_SKIP", Executed = false, Success = false });
        res.PlcReads.Add(new PlcReadResult("PR1", "PLC1", "D0", 1, true));
        res.PlcWrites.Add(new PlcWriteResult("PW1", "PLC1", "D1", 2, false));
        res.PlcWaits.Add(new PlcWaitResult("PWAIT1", "PLC1", "M0", PlcCompareOperator.Equal, "1", true, 5));
        res.PlcTriggers.Add(new PlcTriggerResult("PTRG1", "PLC1", "M1", PlcTriggerEdge.RisingEdge, true));
        res.PlcBatchReads.Add(new PlcBatchReadResult("PBR1", "PLC1", new Dictionary<string, object?> { ["D10"] = 1 }));
        res.PlcBatchWrites.Add(new PlcBatchWriteResult("PBW1", "PLC1", false));
        res.Defects = new DefectDetectionResult();
        res.Defects.Defects.Add(new DefectBlob(new OpenCvSharp.Rect(0, 0, 5, 5), 25, "Scratch"));

        AssertStatus("ImageSource", "CAM1", res, NodeExecutionStatus.Ok);
        AssertStatus("ImageSource", "CAM_UNRUN", res, NodeExecutionStatus.None);
        AssertStatus("Preprocess", "PRE1", res, NodeExecutionStatus.Ok);
        AssertStatus("Preprocess", "PRE_SKIP", res, NodeExecutionStatus.None);
        AssertStatus("ResultTransfer", "TR1", res, NodeExecutionStatus.Ok);
        AssertStatus("Origin", "Origin", res, NodeExecutionStatus.Ok);
        AssertStatus("Point", "PT1", res, NodeExecutionStatus.Ok);
        AssertStatus("Point", "PT2", res, NodeExecutionStatus.Ng);
        AssertStatus("Point", "PT_SKIPPED", res, NodeExecutionStatus.None);
        AssertStatus("Line", "LN1", res, NodeExecutionStatus.Ok);
        AssertStatus("Line", "LN2", res, NodeExecutionStatus.Ng);
        AssertStatus("Caliper", "CAL1", res, NodeExecutionStatus.Ng);
        AssertStatus("CircleFinder", "CIR1", res, NodeExecutionStatus.Ok);
        AssertStatus("Distance", "D1", res, NodeExecutionStatus.Ok);
        AssertStatus("LineLineDistance", "LLD1", res, NodeExecutionStatus.Ng);
        AssertStatus("PointLineDistance", "PLD1", res, NodeExecutionStatus.Ok);
        AssertStatus("SegmentLineDistance", "SLD1", res, NodeExecutionStatus.Ng);
        AssertStatus("Angle", "ANG1", res, NodeExecutionStatus.Ok);
        AssertStatus("Diameter", "DIA1", res, NodeExecutionStatus.Ok);
        AssertStatus("EdgePair", "EP1", res, NodeExecutionStatus.Ok);
        AssertStatus("EdgePairDetect", "EPD1", res, NodeExecutionStatus.Ng);
        AssertStatus("LinePairDetection", "LPD1", res, NodeExecutionStatus.Ok);
        AssertStatus("BlobDetection", "B1", res, NodeExecutionStatus.Ok);
        AssertStatus("SurfaceCompare", "SC1", res, NodeExecutionStatus.Ng);
        AssertStatus("ContourCompare", "CC1", res, NodeExecutionStatus.Ok);
        AssertStatus("ObjectCounting", "OC1", res, NodeExecutionStatus.Ng);
        AssertStatus("CodeDetection", "QR1", res, NodeExecutionStatus.Ok);
        AssertStatus("OCR", "OCR1", res, NodeExecutionStatus.Ok);
        AssertStatus("ColorDiff", "CD1", res, NodeExecutionStatus.Ng);
        AssertStatus("Condition", "COND1", res, NodeExecutionStatus.Ng);
        AssertStatus("Crop", "CROP1", res, NodeExecutionStatus.Ok);
        AssertStatus("ImgArithmetic", "ARITH1", res, NodeExecutionStatus.Ng);
        AssertStatus("CreatePoint", "CP1", res, NodeExecutionStatus.Ok);
        AssertStatus("CreateLine", "CL1", res, NodeExecutionStatus.Ok);
        AssertStatus("CreateRect", "CR1", res, NodeExecutionStatus.Ng);
        AssertStatus("CreateCircle", "CCIR1", res, NodeExecutionStatus.Ok);
        AssertStatus("ImageOutput", "IO_OK", res, NodeExecutionStatus.Ok);
        AssertStatus("ImageOutput", "IO_NG", res, NodeExecutionStatus.Ng);
        AssertStatus("ImageOutput", "IO_DISABLED", res, NodeExecutionStatus.None);
        AssertStatus("DbNode", "DB_OK", res, NodeExecutionStatus.Ok);
        AssertStatus("DbNode", "DB_NG", res, NodeExecutionStatus.Ng);
        AssertStatus("DbNode", "DB_SKIP", res, NodeExecutionStatus.None);
        AssertStatus("PlcRead", "PR1", res, NodeExecutionStatus.Ok);
        AssertStatus("PlcWrite", "PW1", res, NodeExecutionStatus.Ng);
        AssertStatus("PlcWait", "PWAIT1", res, NodeExecutionStatus.Ok);
        AssertStatus("PlcTrigger", "PTRG1", res, NodeExecutionStatus.Ok);
        AssertStatus("PlcBatchRead", "PBR1", res, NodeExecutionStatus.Ok);
        AssertStatus("PlcBatchWrite", "PBW1", res, NodeExecutionStatus.Ng);
        AssertStatus("Defect", "DEF1", res, NodeExecutionStatus.Ng);
        AssertStatus("ResultView", "RV1", res, NodeExecutionStatus.Ng);
        AssertStatus("Text", "TXT1", res, NodeExecutionStatus.None);

        // Khi Origin NG -> Origin đỏ (Ng), tool sau không có kết quả -> xám (None), ResultView đỏ (Ng)
        var originNgRes = new InspectionResult
        {
            Pass = false,
            Origin = new PointMatchResult("Origin", default, default, 0.2, 0.7, false, 0)
        };
        AssertStatus("Origin", "Origin", originNgRes, NodeExecutionStatus.Ng);
        AssertStatus("ObjectCounting", "OC1", originNgRes, NodeExecutionStatus.None);
        AssertStatus("ResultView", "RV1", originNgRes, NodeExecutionStatus.Ng);

        Console.WriteLine("PASSED");

        static void AssertStatus(string type, string refName, InspectionResult r, NodeExecutionStatus expected)
        {
            var actual = GraphNodeStatusEvaluator.Evaluate(new ToolGraphNodeViewModel { Type = type, RefName = refName }, r);
            Assert(actual == expected, $"Tool {type} ('{refName}') mong đợi {expected}, thực tế {actual}");
        }
    }

    private static void Test_04_ViewModel_UpdateNodeExecutionTimes_SyncsStatusAndResetsOnNull()
    {
        Console.Write("--- [4/5] Kiểm tra ToolEditorViewModel.UpdateNodeExecutionTimes đồng bộ OK/NG và reset Xám khi _lastRun=null... ");

        var vm = new ToolEditorViewModel();
        var cam = new ToolGraphNodeViewModel { Id = "1", Type = "ImageSource", RefName = "CAM1" };
        var pre = new ToolGraphNodeViewModel { Id = "2", Type = "Preprocess", RefName = "PRE1" };
        var ori = new ToolGraphNodeViewModel { Id = "3", Type = "Origin", RefName = "Origin" };
        var oc = new ToolGraphNodeViewModel { Id = "4", Type = "ObjectCounting", RefName = "OC1" };
        var sc = new ToolGraphNodeViewModel { Id = "5", Type = "SurfaceCompare", RefName = "SC1" };
        var dist = new ToolGraphNodeViewModel { Id = "6", Type = "Distance", RefName = "D1" };
        var cond = new ToolGraphNodeViewModel { Id = "7", Type = "Condition", RefName = "C1" };
        var rv = new ToolGraphNodeViewModel { Id = "8", Type = "ResultView", RefName = "RV1" };

        vm.Nodes.Add(cam);
        vm.Nodes.Add(pre);
        vm.Nodes.Add(ori);
        vm.Nodes.Add(oc);
        vm.Nodes.Add(sc);
        vm.Nodes.Add(dist);
        vm.Nodes.Add(cond);
        vm.Nodes.Add(rv);

        var run = new InspectionResult { Pass = false };
        run.Timings.TotalMs = 240;
        run.Timings.OriginMs = 18;
        run.Timings.SourceNodeNames.Add("CAM1");
        run.Timings.NodeTimings["CAM1"] = 5;
        run.Timings.NodeTimings["PRE1"] = 12;
        run.Timings.NodeTimings["OC1"] = 192;
        run.Timings.NodeTimings["SC1"] = 11;
        run.Timings.NodeTimings["D1"] = 2;
        run.Timings.NodeTimings["C1"] = 1;
        run.Origin = new PointMatchResult("Origin", new Point2d(100, 100), default, 0.98, 0.7, true, 0);
        run.ObjectCountings.Add(new ObjectCountingResult("OC1", 10, 10, 10, 10, true, new List<DetectedObject>()));
        run.SurfaceCompares.Add(new SurfaceCompareResult("SC1", 3, 60, new List<SurfaceCompareDefect>(), false));
        run.Distances.Add(new DistanceCheckResult("D1", "P1", "P2", 10.0, 10.0, 0.5, -0.5, true));
        run.Conditions.Add(new ConditionResult("C1", "SC1", false, null));

        InjectField(vm, "_lastRun", run);
        InvokeMethod(vm, "UpdateNodeExecutionTimes");

        Assert(cam.ExecutionStatus == NodeExecutionStatus.Ok && cam.ExecutionStatusText == "OK", "CAM1 phải OK");
        Assert(pre.ExecutionStatus == NodeExecutionStatus.Ok, "PRE1 phải OK");
        Assert(ori.ExecutionStatus == NodeExecutionStatus.Ok && ori.ExecutionTimeMs == 18, "Origin phải OK với 18ms");
        Assert(oc.ExecutionStatus == NodeExecutionStatus.Ok && oc.ExecutionTimeText == "192 ms" && oc.HasExecutionTime, "OC1 phải OK với '192 ms'");
        Assert(sc.ExecutionStatus == NodeExecutionStatus.Ng && sc.ExecutionStatusText == "NG", "SC1 phải NG");
        Assert(dist.ExecutionStatus == NodeExecutionStatus.Ok, "D1 phải OK");
        Assert(cond.ExecutionStatus == NodeExecutionStatus.Ng, "C1 phải NG");
        Assert(rv.ExecutionStatus == NodeExecutionStatus.Ng && rv.ExecutionTimeMs == 240, "ResultView phải NG với TotalMs=240");

        InjectField(vm, "_lastRun", null);
        InvokeMethod(vm, "UpdateNodeExecutionTimes");

        foreach (var node in vm.Nodes)
        {
            Assert(node.ExecutionStatus == NodeExecutionStatus.None, $"Node {node.Type} phải reset về None (Xám)");
            Assert(node.ExecutionStatusText == string.Empty, $"Node {node.Type} ExecutionStatusText phải rỗng khi None");
            Assert(node.ExecutionTimeMs == null && !node.HasExecutionTime && node.ExecutionTimeText == string.Empty,
                $"Node {node.Type} ExecutionTime phải được reset khi _lastRun = null");
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_05_ToolConverters_FrozenBrushes_And_Coverage()
    {
        Console.Write("--- [5/5] Kiểm tra ToolToColorConverter (Frozen Brush cache) & ToolToIconConverter... ");

        var colorConv = new ToolToColorConverter();
        var iconConv = new ToolToIconConverter();

        string[] tools =
        {
            "ImageSource", "Preprocess", "Origin", "Point", "Line", "Caliper", "CircleFinder",
            "Distance", "LineLineDistance", "PointLineDistance", "SegmentLineDistance", "Angle",
            "Diameter", "EdgePair", "EdgePairDetect", "LinePairDetection",
            "BlobDetection", "SurfaceCompare", "ContourCompare", "ObjectCounting",
            "CodeDetection", "OCR", "ColorDiff", "Crop", "ImgArithmetic",
            "Condition", "Text", "ImageOutput", "ResultView",
            "DbNode", "ResultTransfer", "CreatePoint", "CreateLine", "CreateRect", "CreateCircle",
            "PlcRead", "PlcWrite", "PlcWait", "PlcTrigger", "PlcBatchRead", "PlcBatchWrite"
        };

        foreach (var t in tools)
        {
            var b1 = colorConv.Convert(t, typeof(Brush), null!, CultureInfo.InvariantCulture) as SolidColorBrush;
            var b2 = colorConv.Convert(t, typeof(Brush), null!, CultureInfo.InvariantCulture) as SolidColorBrush;
            Assert(b1 != null && b1.IsFrozen, $"Brush cho tool '{t}' phải khác null và đã Freeze");
            Assert(ReferenceEquals(b1, b2), $"Brush cho tool '{t}' phải được cache");

            var icon = iconConv.Convert(t, typeof(string), null!, CultureInfo.InvariantCulture) as string;
            Assert(!string.IsNullOrEmpty(icon), $"Icon cho tool '{t}' không được rỗng");
        }

        var imgSrcIcon = iconConv.Convert("ImageSource", typeof(string), null!, CultureInfo.InvariantCulture) as string;
        var defaultIcon = iconConv.Convert("UnknownToolXYZ", typeof(string), null!, CultureInfo.InvariantCulture) as string;
        Assert(imgSrcIcon != defaultIcon, "ImageSource phải có icon riêng khác icon mặc định");

        Console.WriteLine("PASSED");
    }
}
