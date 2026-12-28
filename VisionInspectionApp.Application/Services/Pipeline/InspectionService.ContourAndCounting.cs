using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.Application;

public partial class InspectionService
{
    private static ContourCompareResult RunContourCompare(
        Mat matBgrOrGray,
        Point2d originTeach,
        Point2d originFound,
        double angleDeg,
        ContourCompareDefinition def,
        ImagePreprocessor preprocessor,
        PreprocessSettings settings,
        bool captureDebugImages = true)
    {
        if (matBgrOrGray is null || def is null || string.IsNullOrWhiteSpace(def.Name))
        {
            return new ContourCompareResult(def?.Name ?? string.Empty, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Thiếu dữ liệu ảnh hoặc cấu hình ContourCompare.");
        }

        var templateRoiTeach = def.TemplateRoi;
        var inspectRoiTeach = def.InspectRoi;
        if (templateRoiTeach.Width <= 0 || templateRoiTeach.Height <= 0) templateRoiTeach = inspectRoiTeach;
        if (inspectRoiTeach.Width <= 0 || inspectRoiTeach.Height <= 0) inspectRoiTeach = templateRoiTeach;

        if (templateRoiTeach.Width <= 0 || templateRoiTeach.Height <= 0 || inspectRoiTeach.Width <= 0 || inspectRoiTeach.Height <= 0)
        {
            return new ContourCompareResult(def.Name, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Template ROI hoặc Search ROI chưa hợp lệ.");
        }

        if (string.IsNullOrWhiteSpace(def.TemplateImageFile) || !File.Exists(def.TemplateImageFile))
        {
            return new ContourCompareResult(def.Name, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Chưa có tệp ảnh template (hãy bấm Set Template).");
        }

        using var templRaw = Cv2.ImRead(def.TemplateImageFile, ImreadModes.Grayscale);
        if (templRaw.Empty())
        {
            return new ContourCompareResult(def.Name, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Tệp ảnh template bị rỗng hoặc hỏng.");
        }

        // Mở rộng vùng tìm kiếm khi bật AutoAlign để chứa được dịch chuyển + góc xoay lớn
        int basePad = 20;
        int padX = basePad;
        int padY = basePad;
        if (def.AutoAlign)
        {
            int shiftPad = Math.Clamp(def.AutoAlignMaxShiftPx, 1, 100);
            int rotPadX = 0;
            int rotPadY = 0;
            if (def.AutoAlignMaxAngleDeg > 1e-3)
            {
                double halfDiag = 0.5 * Math.Sqrt(templateRoiTeach.Width * (double)templateRoiTeach.Width + templateRoiTeach.Height * (double)templateRoiTeach.Height);
                rotPadX = (int)Math.Ceiling(Math.Max(0.0, halfDiag - templateRoiTeach.Width / 2.0)) + 4;
                rotPadY = (int)Math.Ceiling(Math.Max(0.0, halfDiag - templateRoiTeach.Height / 2.0)) + 4;
            }
            padX = Math.Clamp(Math.Max(basePad, shiftPad + rotPadX), basePad, 400);
            padY = Math.Clamp(Math.Max(basePad, shiftPad + rotPadY), basePad, 400);
        }

        var trPadTeach = new Roi
        {
            X = templateRoiTeach.X - padX,
            Y = templateRoiTeach.Y - padY,
            Width = templateRoiTeach.Width + padX * 2,
            Height = templateRoiTeach.Height + padY * 2,
            Angle = templateRoiTeach.Angle
        };

        bool useInspectRoiSearch = inspectRoiTeach.Width >= templateRoiTeach.Width + 6 && inspectRoiTeach.Height >= templateRoiTeach.Height + 6;
        if (def.AutoAlign && def.AutoAlignMaxAngleDeg > 1e-3 && useInspectRoiSearch)
        {
            int minSideForRot = (int)Math.Ceiling(Math.Sqrt(templateRoiTeach.Width * (double)templateRoiTeach.Width + templateRoiTeach.Height * (double)templateRoiTeach.Height)) + 8;
            if (inspectRoiTeach.Width < minSideForRot || inspectRoiTeach.Height < minSideForRot)
            {
                useInspectRoiSearch = false;
            }
        }

        Roi searchRoiToExtract = useInspectRoiSearch ? inspectRoiTeach : trPadTeach;

        using var searchCropPadRaw = ExtractStraightRoi(matBgrOrGray, searchRoiToExtract, originTeach, originFound, angleDeg, out var centerFoundSearch);
        if (searchCropPadRaw.Width <= 0 || searchCropPadRaw.Height <= 0)
        {
            return new ContourCompareResult(def.Name, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Search ROI nằm ngoài vùng ảnh.");
        }

        using var searchCropPadGrayOwned = searchCropPadRaw.Channels() == 1 ? null : searchCropPadRaw.CvtColor(ColorConversionCodes.BGR2GRAY);
        Mat searchCropPadGray = searchCropPadGrayOwned ?? searchCropPadRaw;

        bool hasActiveSettings = settings != null && settings.HasAnyActiveFilter();
        using var searchCropPad = hasActiveSettings
            ? preprocessor.Run(searchCropPadGray, settings!)
            : searchCropPadGray.Clone();

        // Template đã được lưu sau bước tiền xử lý tại thời điểm Set Template (giống SurfaceCompare)
        using var templCrop = templRaw.Clone();

        using var testCrop = ContourCompareAutoAligner.ExtractAndAlignTestCrop(
            searchCropPad,
            templCrop,
            def.AutoAlign,
            def.AutoAlignMaxShiftPx,
            def.AutoAlignMaxAngleDeg,
            def.SubPixelAlign,
            restrictToShiftWindow: !useInspectRoiSearch,
            out var alignResult);

        if (testCrop.Empty() || testCrop.Width <= 0 || testCrop.Height <= 0)
        {
            return new ContourCompareResult(def.Name, false, false, 999.0, 999.0, 999.0, 999.0,
                DiagnosticMessage: "Không trích xuất được vùng kiểm tra khớp kích thước template.");
        }

        static List<Point[]> FindAllContours(Mat img, double c1, double c2, int minArea)
        {
            using var canny = new Mat();
            Cv2.Canny(img, canny, c1, c2);
            Cv2.FindContours(canny, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
            if (contours is null || contours.Length == 0) return new List<Point[]>();
            return contours.Where(c => c.Length >= 4 && (Cv2.ContourArea(c) >= minArea || Cv2.ArcLength(c, true) >= minArea / 2.0)).OrderByDescending(c => Cv2.ArcLength(c, true)).ToList();
        }

        var c1 = def.CannyThreshold1 > 0 ? def.CannyThreshold1 : 50;
        var c2 = def.CannyThreshold2 > 0 ? def.CannyThreshold2 : 150;
        var minArea = Math.Max(1, def.MinContourArea);

        var tplContours = FindAllContours(templCrop, c1, c2, minArea);
        var testContours = FindAllContours(testCrop, c1, c2, minArea);

        if (tplContours.Count == 0 || testContours.Count == 0)
        {
            string diagMsg = tplContours.Count == 0 && testContours.Count == 0
                ? $"Không tìm thấy contour ở cả Template và ảnh hiện tại (Canny={c1:0}/{c2:0}, MinArea={minArea})."
                : (tplContours.Count == 0
                    ? $"Template không có contour hợp lệ ≥ {minArea}px (kiểm tra Canny Thr / Min Area hoặc Set Template lại)."
                    : $"Ảnh hiện tại không có contour hợp lệ ≥ {minArea}px (kiểm tra vùng Search ROI / Canny Thr / Min Area).");

            byte[]? failTplImg = null, failCurImg = null, failEdgeImg = null, failOverlayImg = null;
            if (captureDebugImages)
            {
                ContourCompareAutoAligner.BuildDebugImages(
                    templCrop, testCrop, tplContours, testContours,
                    edgeTpl: null, edgeTest: null, c1, c2,
                    passLocalSegs: null, failLocalSegs: null,
                    worstLocalPt: null, hasFailPoint: false,
                    out failTplImg, out failCurImg, out failEdgeImg, out failOverlayImg);
            }

            return new ContourCompareResult(
                def.Name,
                Found: false,
                Pass: false,
                MatchScore: 999.0,
                MaxDistancePx: 999.0,
                AreaDiffPercent: 999.0,
                PerimeterDiffPercent: 999.0,
                DebugTemplateImage: failTplImg,
                DebugCurrentImage: failCurImg,
                DebugEdgesImage: failEdgeImg,
                DebugOverlayImage: failOverlayImg,
                AlignedDx: alignResult.Dx,
                AlignedDy: alignResult.Dy,
                AlignedAngleDeg: alignResult.AngleDeg,
                DiagnosticMessage: diagMsg);
        }

        var allTestLocalPoints = testContours.SelectMany(c => c).Select(p => new Point2d(p.X, p.Y)).ToList();

        double maxAllowedDist = def.MaxHausdorffDistPx > 0 ? def.MaxHausdorffDistPx : 4.0;
        double maxAllowedAreaDiff = def.MaxAreaDiffPercent > 0 ? def.MaxAreaDiffPercent : 5.0;
        double maxAllowedShapeScore = def.MaxShapeMatchScore > 0 ? def.MaxShapeMatchScore : 0.10;

        // Chuẩn bị ma trận khoảng cách DistanceTransform cho Template
        using var edgeTpl = new Mat(templCrop.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(edgeTpl, tplContours, -1, Scalar.All(255), 1);
        using var invTpl = new Mat();
        Cv2.BitwiseNot(edgeTpl, invTpl);
        using var distMapTpl = new Mat();
        Cv2.DistanceTransform(invTpl, distMapTpl, DistanceTypes.L2, DistanceTransformMasks.Mask5);

        // 1. ICP Alignment tinh chỉnh vi dịch chuyển (và vi góc khi bật AutoAlign)
        ContourCompareAutoAligner.RefineContourIcp(
            allTestLocalPoints,
            distMapTpl,
            templCrop.Size(),
            maxAllowedDist,
            alignResult.MatchScore,
            def.AutoAlign,
            def.SubPixelAlign,
            def.AutoAlignMaxAngleDeg,
            out double alignDx,
            out double alignDy,
            out double icpAngleDeg);

        // Dựng edgeTest trong không gian testCrop cho distMapTest
        using var edgeTest = new Mat(testCrop.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(edgeTest, testContours, -1, Scalar.All(255), 1);
        using var invTest = new Mat();
        Cv2.BitwiseNot(edgeTest, invTest);
        using var distMapTest = new Mat();
        Cv2.DistanceTransform(invTest, distMapTest, DistanceTypes.L2, DistanceTransformMasks.Mask5);

        // Dựng edgeTestAligned trong không gian template để so sánh HuMoments & hiển thị ảnh Debug Edges chuẩn xác
        var cropSize = templCrop.Size();
        var alignedTestContoursForShape = testContours
            .Select(c => c.Select(p =>
            {
                var tp = ContourCompareAutoAligner.TransformIcpPoint(new Point2d(p.X, p.Y), cropSize, alignDx, alignDy, icpAngleDeg);
                return new Point((int)Math.Round(tp.X), (int)Math.Round(tp.Y));
            }).ToArray())
            .ToList();
        using var edgeTestAligned = new Mat(cropSize, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(edgeTestAligned, alignedTestContoursForShape, -1, Scalar.All(255), 1);

        double searchTotalAngleDeg = angleDeg + searchRoiToExtract.Angle;
        Point2d TestCropToGlobal(Point2d ptInTestCrop)
        {
            var ptInSearch = alignResult.MapAlignedToSearch(ptInTestCrop);
            return MapToGlobal(ptInSearch, searchCropPad.Width, searchCropPad.Height, centerFoundSearch, searchTotalAngleDeg);
        }

        Point2d TplCropToGlobal(Point2d ptInTplCrop)
        {
            var ptInTestCrop = ContourCompareAutoAligner.InverseIcpPoint(ptInTplCrop, cropSize, alignDx, alignDy, icpAngleDeg);
            return TestCropToGlobal(ptInTestCrop);
        }

        // Convert contours to global space for UI canvas overlay drawing
        var tplPointsGlobalList = tplContours.Select(c => c.Select(p => TplCropToGlobal(new Point2d(p.X, p.Y))).ToList()).ToList();

        var passSegmentsList = new List<ContourSegment>();
        var failSegmentsList = new List<ContourSegment>();
        var passContoursGlobalList = new List<List<Point2d>>();
        var failContoursGlobalList = new List<List<Point2d>>();
        var passLocalOverlaySegs = captureDebugImages ? new List<List<Point2d>>() : null;
        var failLocalOverlaySegs = captureDebugImages ? new List<List<Point2d>>() : null;

        double maxDistPx = 0.0;
        Point2d? worstPtInTestCrop = null;
        bool useBilinear = def.AutoAlign && def.SubPixelAlign;

        static void ClassifyAndAddSubSegments(
            List<Point2d> localPoints,
            List<Point2d> globalPoints,
            double[] distances,
            double maxAllowedDist,
            List<ContourSegment>? passSegDst,
            List<ContourSegment> failSegDst,
            List<List<Point2d>>? passDst,
            List<List<Point2d>> failDst,
            List<Point2d>? overlayPoints,
            List<List<Point2d>>? passOverlayDst,
            List<List<Point2d>>? failOverlayDst)
        {
            if (localPoints.Count < 2) return;

            List<Point2d>? currentGlobalSeg = null;
            List<Point2d>? currentOverlaySeg = null;
            bool? currentSegOk = null;

            for (int i = 0; i < localPoints.Count; i++)
            {
                bool ok = distances[i] <= maxAllowedDist;
                var ptGlobal = globalPoints[i];

                if (currentSegOk is null || currentSegOk != ok)
                {
                    if (currentGlobalSeg is not null && currentGlobalSeg.Count > 1)
                    {
                        var seg = new ContourSegment(currentGlobalSeg, IsClosed: false);
                        if (currentSegOk == true)
                        {
                            passSegDst?.Add(seg);
                            passDst?.Add(currentGlobalSeg);
                            if (currentOverlaySeg is not null) passOverlayDst?.Add(currentOverlaySeg);
                        }
                        else
                        {
                            failSegDst.Add(seg);
                            failDst.Add(currentGlobalSeg);
                            if (currentOverlaySeg is not null) failOverlayDst?.Add(currentOverlaySeg);
                        }
                    }

                    currentGlobalSeg = new List<Point2d>();
                    currentOverlaySeg = overlayPoints is not null ? new List<Point2d>() : null;
                    currentSegOk = ok;

                    if (i > 0)
                    {
                        currentGlobalSeg.Add(globalPoints[i - 1]);
                        currentOverlaySeg?.Add(overlayPoints![i - 1]);
                    }
                }

                currentGlobalSeg!.Add(ptGlobal);
                currentOverlaySeg?.Add(overlayPoints![i]);
            }

            if (currentGlobalSeg is not null && currentGlobalSeg.Count > 1)
            {
                var seg = new ContourSegment(currentGlobalSeg, IsClosed: false);
                if (currentSegOk == true)
                {
                    passSegDst?.Add(seg);
                    passDst?.Add(currentGlobalSeg);
                    if (currentOverlaySeg is not null) passOverlayDst?.Add(currentOverlaySeg);
                }
                else
                {
                    failSegDst.Add(seg);
                    failDst.Add(currentGlobalSeg);
                    if (currentOverlaySeg is not null) failOverlayDst?.Add(currentOverlaySeg);
                }
            }
        }

        // 2. Classify Test Contours (Intact closed contours vs partial extra/deformed strokes)
        foreach (var cTest in testContours)
        {
            var testPts = new List<Point2d>(cTest.Length);
            var tplSpacePts = new List<Point2d>(cTest.Length);
            var globalPts = new List<Point2d>(cTest.Length);
            var ptDistances = new double[cTest.Length];

            int okCount = 0;
            for (int k = 0; k < cTest.Length; k++)
            {
                var ptTest = new Point2d(cTest[k].X, cTest[k].Y);
                var ptTplSpace = ContourCompareAutoAligner.TransformIcpPoint(ptTest, cropSize, alignDx, alignDy, icpAngleDeg);
                testPts.Add(ptTest);
                tplSpacePts.Add(ptTplSpace);
                globalPts.Add(TestCropToGlobal(ptTest));

                double minDist = ContourCompareAutoAligner.SampleDistanceMapClamped(distMapTpl, ptTplSpace.X, ptTplSpace.Y, useBilinear);
                ptDistances[k] = minDist;
                if (minDist > maxDistPx)
                {
                    maxDistPx = minDist;
                    worstPtInTestCrop = ptTest;
                }
                if (minDist <= maxAllowedDist) okCount++;
            }

            if (okCount == cTest.Length)
            {
                var seg = new ContourSegment(globalPts, IsClosed: true);
                passSegmentsList.Add(seg);
                passContoursGlobalList.Add(globalPts);
                if (passLocalOverlaySegs is not null && testPts.Count > 1)
                {
                    var closedOverlay = new List<Point2d>(testPts) { testPts[0] };
                    passLocalOverlaySegs.Add(closedOverlay);
                }
            }
            else
            {
                ClassifyAndAddSubSegments(
                    tplSpacePts,
                    globalPts,
                    ptDistances,
                    maxAllowedDist,
                    passSegmentsList,
                    failSegmentsList,
                    passContoursGlobalList,
                    failContoursGlobalList,
                    captureDebugImages ? testPts : null,
                    passLocalOverlaySegs,
                    failLocalOverlaySegs);
            }
        }

        // 3. Classify Template Contours (Missing strokes - Tô đỏ các đoạn mẫu chuẩn bị thiếu trên phôi thực tế)
        foreach (var cTpl in tplContours)
        {
            var localPts = new List<Point2d>(cTpl.Length);
            var globalPts = new List<Point2d>(cTpl.Length);
            var overlayPts = captureDebugImages ? new List<Point2d>(cTpl.Length) : null;
            var ptDistances = new double[cTpl.Length];

            int okCount = 0;
            for (int k = 0; k < cTpl.Length; k++)
            {
                var ptTpl = new Point2d(cTpl[k].X, cTpl[k].Y);
                var ptInTest = ContourCompareAutoAligner.InverseIcpPoint(ptTpl, cropSize, alignDx, alignDy, icpAngleDeg);
                localPts.Add(ptTpl);
                globalPts.Add(TestCropToGlobal(ptInTest));
                overlayPts?.Add(ptInTest);

                double minDist = ContourCompareAutoAligner.SampleDistanceMapClamped(distMapTest, ptInTest.X, ptInTest.Y, useBilinear);
                ptDistances[k] = minDist;
                if (minDist > maxDistPx)
                {
                    maxDistPx = minDist;
                    worstPtInTestCrop = ptInTest;
                }
                if (minDist <= maxAllowedDist) okCount++;
            }

            // Bất kỳ đoạn nào của mẫu chuẩn có khoảng cách > maxAllowedDist đều được trích xuất và TÔ ĐỎ vào failSegmentsList
            if (okCount < localPts.Count)
            {
                ClassifyAndAddSubSegments(
                    localPts,
                    globalPts,
                    ptDistances,
                    maxAllowedDist,
                    passSegDst: null,
                    failSegmentsList,
                    passDst: null,
                    failContoursGlobalList,
                    overlayPts,
                    passOverlayDst: null,
                    failLocalOverlaySegs);
            }
        }

        // Tính HuMoments trên ma trận nhị phân tập nét biên (tránh lỗi nổ score khi nối mảng SelectMany hoặc nét hở)
        double matchScore = Cv2.MatchShapes(edgeTpl, edgeTestAligned, ShapeMatchModes.I1);
        if (double.IsNaN(matchScore) || double.IsInfinity(matchScore))
        {
            matchScore = 999.0;
        }

        double areaTpl = Math.Max(1.0, tplContours.Sum(c => Cv2.ContourArea(c)));
        double areaTest = testContours.Sum(c => Cv2.ContourArea(c));
        double areaDiffPercent = Math.Abs(areaTest - areaTpl) / areaTpl * 100.0;

        double perimTpl = Math.Max(1.0, tplContours.Sum(c => Cv2.ArcLength(c, true)));
        double perimTest = testContours.Sum(c => Cv2.ArcLength(c, true));
        double perimDiffPercent = Math.Abs(perimTest - perimTpl) / perimTpl * 100.0;

        bool pass = def.MatchMethod switch
        {
            ContourMatchMethod.HausdorffDistance => failSegmentsList.Count == 0 && maxDistPx <= maxAllowedDist,
            ContourMatchMethod.AreaPerimeterDiff => areaDiffPercent <= maxAllowedAreaDiff,
            _ => failSegmentsList.Count == 0 || matchScore <= maxAllowedShapeScore
        };

        var testPointsGlobalList = testContours.Select(c => c.Select(p => TestCropToGlobal(new Point2d(p.X, p.Y))).ToList()).ToList();

        byte[]? imgTpl = null, imgCur = null, imgEdges = null, imgOverlay = null;
        if (captureDebugImages)
        {
            var tplContoursInTestSpace = tplContours
                .Select(c => c.Select(p =>
                {
                    var pt = ContourCompareAutoAligner.InverseIcpPoint(new Point2d(p.X, p.Y), cropSize, alignDx, alignDy, icpAngleDeg);
                    return new Point((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
                }).ToArray())
                .ToList();

            ContourCompareAutoAligner.BuildDebugImages(
                templCrop,
                testCrop,
                tplContoursInTestSpace,
                testContours,
                edgeTpl,
                edgeTestAligned,
                c1,
                c2,
                passLocalOverlaySegs,
                failLocalOverlaySegs,
                worstPtInTestCrop,
                hasFailPoint: maxDistPx > maxAllowedDist,
                out imgTpl,
                out imgCur,
                out imgEdges,
                out imgOverlay);
        }

        double totalAlignedAngle = alignResult.AngleDeg + icpAngleDeg;
        string? okOrNgDiag = null;
        if (!pass && failSegmentsList.Count > 0)
        {
            okOrNgDiag = $"Lệch lớn nhất {maxDistPx:F2} px (ngưỡng {maxAllowedDist:F2} px), Score {matchScore:F4}.";
        }

        return new ContourCompareResult(
            def.Name,
            Found: true,
            Pass: pass,
            MatchScore: matchScore,
            MaxDistancePx: maxDistPx,
            AreaDiffPercent: areaDiffPercent,
            PerimeterDiffPercent: perimDiffPercent,
            TemplateContour: tplPointsGlobalList.FirstOrDefault(),
            TestContour: testPointsGlobalList.FirstOrDefault(),
            TemplateContours: tplPointsGlobalList,
            TestContours: testPointsGlobalList,
            PassContours: passContoursGlobalList,
            FailContours: failContoursGlobalList,
            PassSegments: passSegmentsList,
            FailSegments: failSegmentsList,
            DebugTemplateImage: imgTpl,
            DebugCurrentImage: imgCur,
            DebugEdgesImage: imgEdges,
            DebugOverlayImage: imgOverlay,
            AlignedDx: alignResult.Dx - alignDx,
            AlignedDy: alignResult.Dy - alignDy,
            AlignedAngleDeg: totalAlignedAngle,
            DiagnosticMessage: okOrNgDiag);
    }

    private static ObjectCountingResult RunObjectCounting(
        Mat matBgrOrGray,
        Point2d originTeach,
        Point2d originFound,
        double angleDeg,
        ObjectCountingDefinition def,
        ImagePreprocessor preprocessor,
        PreprocessSettings? settings)
    {
        if (matBgrOrGray is null || def is null || string.IsNullOrWhiteSpace(def.Name))
        {
            int zCount = 0;
            bool zPass = def is not null && zCount >= def.MinCount && zCount <= def.MaxCount;
            return new ObjectCountingResult(def?.Name ?? string.Empty, zCount, def?.NominalCount ?? 0, def?.MinCount ?? 0, def?.MaxCount ?? 0, zPass, new List<DetectedObject>());
        }

        if (string.IsNullOrWhiteSpace(def.TemplateImageFile) || !File.Exists(def.TemplateImageFile))
        {
            int zCount = 0;
            bool zPass = zCount >= def.MinCount && zCount <= def.MaxCount;
            return new ObjectCountingResult(def.Name, zCount, def.NominalCount, def.MinCount, def.MaxCount, zPass, new List<DetectedObject>(), "Missing template");
        }

        // Giữ nguyên số kênh của template (BGR cho AI ONNX, Gray cho template cũ)
        using var templRaw = Cv2.ImRead(def.TemplateImageFile, ImreadModes.Unchanged);
        if (templRaw.Empty())
        {
            int zCount = 0;
            bool zPass = zCount >= def.MinCount && zCount <= def.MaxCount;
            return new ObjectCountingResult(def.Name, zCount, def.NominalCount, def.MinCount, def.MaxCount, zPass, new List<DetectedObject>(), "Invalid template");
        }

        using var templNormalized = templRaw.Channels() == 4
            ? templRaw.CvtColor(ColorConversionCodes.BGRA2BGR)
            : null;
        Mat templMat = templNormalized ?? templRaw;

        var searchRoiToExtract = def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0
            ? def.SearchRoi
            : new Roi { X = 0, Y = 0, Width = matBgrOrGray.Width, Height = matBgrOrGray.Height };

        bool hasActiveSettings = settings != null && settings.HasAnyActiveFilter();
        double searchTotalAngleDeg = angleDeg + searchRoiToExtract.Angle;
        double baseAngleOffsetDeg = ObjectCountingEngine.NormalizeAngle180(angleDeg + def.TemplateRoi.Angle - searchTotalAngleDeg);

        int foundCount;
        bool pass;
        List<DetectedObjectCandidate> candidates;
        string engineInfo;
        var detectedObjects = new List<DetectedObject>();

        // Template đã được tiền xử lý tại thời điểm Dạy Mẫu -> KHÔNG chạy preprocessor lần 2 trên template!
        if (Math.Abs(searchTotalAngleDeg) > 0.01)
        {
            using var rawCrop = ExtractStraightRoi(matBgrOrGray, searchRoiToExtract, originTeach, originFound, angleDeg, out var centerFoundSearch);
            if (rawCrop.Empty() || rawCrop.Width < 4 || rawCrop.Height < 4)
            {
                int zCount = 0;
                bool zPass = zCount >= def.MinCount && zCount <= def.MaxCount;
                return new ObjectCountingResult(def.Name, zCount, def.NominalCount, def.MinCount, def.MaxCount, zPass, detectedObjects, "Search ROI outside image");
            }

            using var prepCrop = hasActiveSettings ? preprocessor.Run(rawCrop, settings!) : rawCrop.Clone();
            var localRect = new Rect(0, 0, prepCrop.Width, prepCrop.Height);

            (foundCount, pass, candidates, engineInfo) = ObjectCountingEngine.CountObjectsWithInfo(
                prepCrop, templMat, def, localRect, baseAngleOffsetDeg);

            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var globalCenter = MapToGlobal(new Point2d(c.X, c.Y), prepCrop.Width, prepCrop.Height, centerFoundSearch, searchTotalAngleDeg);
                double globalAngle = ObjectCountingEngine.NormalizeAngle180(c.AngleDeg + searchTotalAngleDeg);
                var box = new Rect(
                    (int)Math.Round(globalCenter.X - c.Width / 2.0),
                    (int)Math.Round(globalCenter.Y - c.Height / 2.0),
                    (int)Math.Round(c.Width),
                    (int)Math.Round(c.Height));
                detectedObjects.Add(new DetectedObject(i + 1, globalCenter, globalAngle, c.Score, box));
            }
        }
        else
        {
            Roi transformedSearchRoi = TransformRoiKeepSize(searchRoiToExtract, originTeach, originFound, angleDeg);
            int rx = Math.Clamp(transformedSearchRoi.X, 0, Math.Max(0, matBgrOrGray.Width - 1));
            int ry = Math.Clamp(transformedSearchRoi.Y, 0, Math.Max(0, matBgrOrGray.Height - 1));
            int rw = Math.Clamp(transformedSearchRoi.Width, 1, Math.Max(1, matBgrOrGray.Width - rx));
            int rh = Math.Clamp(transformedSearchRoi.Height, 1, Math.Max(1, matBgrOrGray.Height - ry));
            var boundedRect = new Rect(rx, ry, rw, rh);

            using var rawCrop = new Mat(matBgrOrGray, boundedRect);
            using var prepCrop = hasActiveSettings ? preprocessor.Run(rawCrop, settings!) : rawCrop.Clone();
            var localRect = new Rect(0, 0, prepCrop.Width, prepCrop.Height);

            (foundCount, pass, candidates, engineInfo) = ObjectCountingEngine.CountObjectsWithInfo(
                prepCrop, templMat, def, localRect, baseAngleOffsetDeg);

            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var globalCenter = new Point2d(c.X + boundedRect.X, c.Y + boundedRect.Y);
                double globalAngle = ObjectCountingEngine.NormalizeAngle180(c.AngleDeg);
                var box = new Rect(
                    (int)Math.Round(globalCenter.X - c.Width / 2.0),
                    (int)Math.Round(globalCenter.Y - c.Height / 2.0),
                    (int)Math.Round(c.Width),
                    (int)Math.Round(c.Height));
                detectedObjects.Add(new DetectedObject(i + 1, globalCenter, globalAngle, c.Score, box));
            }
        }

        return new ObjectCountingResult(def.Name, foundCount, def.NominalCount, def.MinCount, def.MaxCount, pass, detectedObjects, engineInfo);
    }

}
