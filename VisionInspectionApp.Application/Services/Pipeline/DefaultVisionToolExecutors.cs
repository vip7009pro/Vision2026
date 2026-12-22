using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionInspectionApp.Application.Tools;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.Application.Services.Pipeline;

public sealed class DelegateVisionToolExecutor : IVisionToolExecutor
{
    private readonly Func<VisionConfig, bool> _canExecute;
    private readonly Action<VisionConfig, InspectionResult> _populateOriginFailed;

    public string ToolType { get; }
    public VisionToolExecutionStage Stage { get; }
    public int Order { get; }

    public DelegateVisionToolExecutor(
        string toolType,
        VisionToolExecutionStage stage,
        int order,
        Func<VisionConfig, bool> canExecute,
        Action<VisionConfig, InspectionResult> populateOriginFailed)
    {
        ToolType = toolType;
        Stage = stage;
        Order = order;
        _canExecute = canExecute;
        _populateOriginFailed = populateOriginFailed;
    }

    public bool CanExecute(VisionConfig config) => _canExecute(config);
    public void PopulateOriginFailed(VisionConfig config, InspectionResult result) => _populateOriginFailed(config, result);
}

/// <summary>
/// Tập hợp các plugin <see cref="IVisionToolExecutor"/> mặc định cho pipeline kiểm tra Vision.
/// </summary>
public static class DefaultVisionToolExecutors
{
    public static void RegisterAll(VisionToolExecutorRegistry r)
    {
        // Feature Extraction Stage
        r.Register(new DelegateVisionToolExecutor("Point", VisionToolExecutionStage.FeatureExtraction, 10,
            c => c.Points is { Count: > 0 },
            (c, res) =>
            {
                if (c.Points == null) return;
                foreach (var p in c.Points)
                    if (p is not null && !string.IsNullOrWhiteSpace(p.Name))
                    {
                        res.Points.Add(new PointMatchResult(p.Name, new Point2d(p.WorldPosition.X, p.WorldPosition.Y), new Rect(0, 0, 0, 0), 0.0, p.MatchScoreThreshold, Pass: false, AngleDeg: 0.0));
                        res.Timings.NodeTimings[p.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Line", VisionToolExecutionStage.FeatureExtraction, 20,
            c => c.Lines is { Count: > 0 },
            (c, res) =>
            {
                if (c.Lines == null) return;
                foreach (var l in c.Lines)
                    if (l is not null && !string.IsNullOrWhiteSpace(l.Name))
                    {
                        res.Lines.Add(new LineDetectResult(l.Name, default, default, 0.0, Found: false));
                        res.Timings.NodeTimings[l.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Crop", VisionToolExecutionStage.FeatureExtraction, 30,
            c => c.Crops is { Count: > 0 },
            (c, res) =>
            {
                if (c.Crops == null) return;
                foreach (var cr in c.Crops)
                    if (cr is not null && !string.IsNullOrWhiteSpace(cr.Name))
                    {
                        res.Crops.Add(new CropResult(cr.Name, false, 0, 0));
                        res.Timings.NodeTimings[cr.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("ImgArithmetic", VisionToolExecutionStage.FeatureExtraction, 35,
            c => c.ImgArithmetics is { Count: > 0 },
            (c, res) =>
            {
                if (c.ImgArithmetics == null) return;
                foreach (var ari in c.ImgArithmetics)
                    if (ari is not null && !string.IsNullOrWhiteSpace(ari.Name))
                    {
                        res.ImgArithmetics.Add(new ImgArithmeticResult(ari.Name, false, ari.Op, 0, 0));
                        res.Timings.NodeTimings[ari.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("LinePairDetection", VisionToolExecutionStage.FeatureExtraction, 40,
            c => c.LinePairDetections is { Count: > 0 },
            (c, res) =>
            {
                if (c.LinePairDetections == null) return;
                foreach (var lpd in c.LinePairDetections)
                    if (lpd is not null && !string.IsNullOrWhiteSpace(lpd.Name))
                    {
                        res.LinePairDetections.Add(new LinePairDetectionResult(lpd.Name, false, default, default, default, default, double.NaN, lpd.Nominal, lpd.TolerancePlus, lpd.ToleranceMinus, false, default, default));
                        res.Timings.NodeTimings[lpd.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Caliper", VisionToolExecutionStage.FeatureExtraction, 50,
            c => c.Calipers is { Count: > 0 },
            (c, res) =>
            {
                if (c.Calipers == null) return;
                foreach (var cal in c.Calipers)
                    if (cal is not null && !string.IsNullOrWhiteSpace(cal.Name))
                    {
                        res.Calipers.Add(new CaliperResult(cal.Name, false, new List<CaliperEdgePoint>(), default, default, 0.0));
                        res.Timings.NodeTimings[cal.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("EdgePairDetect", VisionToolExecutionStage.FeatureExtraction, 60,
            c => c.EdgePairDetections is { Count: > 0 },
            (c, res) =>
            {
                if (c.EdgePairDetections == null) return;
                foreach (var epd in c.EdgePairDetections)
                    if (epd is not null && !string.IsNullOrWhiteSpace(epd.Name))
                    {
                        res.EdgePairDetections.Add(new EdgePairDetectResult(epd.Name, false, default, default, default, default, double.NaN, epd.Nominal, epd.TolerancePlus, epd.ToleranceMinus, false, default, default, new List<CaliperEdgePoint>(), new List<CaliperEdgePoint>()));
                        res.Timings.NodeTimings[epd.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("CircleFinder", VisionToolExecutionStage.FeatureExtraction, 70,
            c => c.CircleFinders is { Count: > 0 },
            (c, res) =>
            {
                if (c.CircleFinders == null) return;
                foreach (var cf in c.CircleFinders)
                    if (cf is not null && !string.IsNullOrWhiteSpace(cf.Name))
                    {
                        res.CircleFinders.Add(new CircleFinderResult(cf.Name, false, default, 0.0, 0.0));
                        res.Timings.NodeTimings[cf.Name] = 0;
                    }
            }));

        // Inspection Stage
        r.Register(new DelegateVisionToolExecutor("BlobDetection", VisionToolExecutionStage.Inspection, 10,
            c => c.BlobDetections is { Count: > 0 },
            (c, res) =>
            {
                if (c.BlobDetections == null) return;
                foreach (var b in c.BlobDetections)
                    if (b is not null && !string.IsNullOrWhiteSpace(b.Name))
                    {
                        res.BlobDetections.Add(new BlobDetectionResult(
                            b.Name,
                            0,
                            new List<BlobInfo>(),
                            Pass: false,
                            MaxAllowedBlobs: b.MaxAllowedBlobs,
                            MinBlobDistance: b.MinBlobDistance,
                            MaxBlobWidth: b.MaxBlobWidth,
                            MaxBlobLength: b.MaxBlobLength,
                            SpecMode: b.SpecMode));
                        res.Timings.NodeTimings[b.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("SurfaceCompare", VisionToolExecutionStage.Inspection, 20,
            c => c.SurfaceCompares is { Count: > 0 },
            (c, res) =>
            {
                if (c.SurfaceCompares == null) return;
                foreach (var sc in c.SurfaceCompares)
                    if (sc is not null && !string.IsNullOrWhiteSpace(sc.Name))
                    {
                        res.SurfaceCompares.Add(new SurfaceCompareResult(sc.Name, 0, 0.0, new List<SurfaceCompareDefect>(), Pass: false));
                        res.Timings.NodeTimings[sc.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("ContourCompare", VisionToolExecutionStage.Inspection, 30,
            c => c.ContourCompares is { Count: > 0 },
            (c, res) =>
            {
                if (c.ContourCompares == null) return;
                foreach (var cc in c.ContourCompares)
                    if (cc is not null && !string.IsNullOrWhiteSpace(cc.Name))
                    {
                        res.ContourCompares.Add(new ContourCompareResult(cc.Name, Found: false, Pass: false, 0.0, 999.0, 999.0, 999.0));
                        res.Timings.NodeTimings[cc.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("ObjectCounting", VisionToolExecutionStage.Inspection, 40,
            c => c.ObjectCountings is { Count: > 0 },
            (c, res) =>
            {
                if (c.ObjectCountings == null) return;
                foreach (var oc in c.ObjectCountings)
                    if (oc is not null && !string.IsNullOrWhiteSpace(oc.Name) && VisionToolRegistry.Default.IsToolActiveInGraph(c, "ObjectCounting", oc.Name))
                    {
                        res.ObjectCountings.Add(new ObjectCountingResult(oc.Name, 0, oc.NominalCount, oc.MinCount, oc.MaxCount, Pass: false, new List<DetectedObject>()));
                        res.Timings.NodeTimings[oc.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("ColorDiff", VisionToolExecutionStage.Inspection, 50,
            c => c.ColorDiffs is { Count: > 0 },
            (c, res) =>
            {
                if (c.ColorDiffs == null) return;
                foreach (var cd in c.ColorDiffs)
                    if (cd is not null && !string.IsNullOrWhiteSpace(cd.Name))
                    {
                        res.ColorDiffs.Add(new ColorDiffResult(cd.Name, Pass: false, 0, 0, 0, 0, 0, 0, 999.0, cd.MaxDeltaE));
                        res.Timings.NodeTimings[cd.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Defect", VisionToolExecutionStage.Inspection, 60,
            c => c.DefectConfig is { InspectRoi.Width: > 0, InspectRoi.Height: > 0 },
            (c, res) =>
            {
                if (c.DefectConfig != null && c.DefectConfig.InspectRoi.Width > 0 && c.DefectConfig.InspectRoi.Height > 0)
                    res.Defects = new DefectDetectionResult();
            }));

        // Geometry Creation Stage
        r.Register(new DelegateVisionToolExecutor("CreatePoint", VisionToolExecutionStage.GeometryCreation, 10,
            c => c.CreatePoints is { Count: > 0 },
            (c, res) =>
            {
                if (c.CreatePoints == null) return;
                foreach (var cp in c.CreatePoints)
                    if (cp is not null && !string.IsNullOrWhiteSpace(cp.Name))
                    {
                        res.CreatePoints.Add(new CreatePointResult(cp.Name, false, 0.0, 0.0));
                        res.Timings.NodeTimings[cp.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("CreateLine", VisionToolExecutionStage.GeometryCreation, 20,
            c => c.CreateLines is { Count: > 0 },
            (c, res) =>
            {
                if (c.CreateLines == null) return;
                foreach (var cl in c.CreateLines)
                    if (cl is not null && !string.IsNullOrWhiteSpace(cl.Name))
                    {
                        res.CreateLines.Add(new CreateLineResult(cl.Name, false, 0, 0, 0, 0, 0, 0));
                        res.Timings.NodeTimings[cl.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("CreateRect", VisionToolExecutionStage.GeometryCreation, 30,
            c => c.CreateRects is { Count: > 0 },
            (c, res) =>
            {
                if (c.CreateRects == null) return;
                foreach (var cr in c.CreateRects)
                    if (cr is not null && !string.IsNullOrWhiteSpace(cr.Name))
                    {
                        res.CreateRects.Add(new CreateRectResult(cr.Name, false, 0, 0, 0, 0, 0, default, 0, 0));
                        res.Timings.NodeTimings[cr.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("CreateCircle", VisionToolExecutionStage.GeometryCreation, 40,
            c => c.CreateCircles is { Count: > 0 },
            (c, res) =>
            {
                if (c.CreateCircles == null) return;
                foreach (var cc in c.CreateCircles)
                    if (cc is not null && !string.IsNullOrWhiteSpace(cc.Name))
                    {
                        res.CreateCircles.Add(new CreateCircleResult(cc.Name, false, 0, 0, 0));
                        res.Timings.NodeTimings[cc.Name] = 0;
                    }
            }));

        // Measurement Stage
        r.Register(new DelegateVisionToolExecutor("Diameter", VisionToolExecutionStage.Measurement, 10,
            c => c.Diameters is { Count: > 0 },
            (c, res) =>
            {
                if (c.Diameters == null) return;
                foreach (var d in c.Diameters)
                    if (d is not null && !string.IsNullOrWhiteSpace(d.Name))
                    {
                        res.Diameters.Add(new DiameterResult(d.Name, d.CircleRef, false, double.NaN, d.Nominal, d.TolerancePlus, d.ToleranceMinus, false, default, 0.0));
                        res.Timings.NodeTimings[d.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("EdgePair", VisionToolExecutionStage.Measurement, 20,
            c => c.EdgePairs is { Count: > 0 },
            (c, res) =>
            {
                if (c.EdgePairs == null) return;
                foreach (var ep in c.EdgePairs)
                    if (ep is not null && !string.IsNullOrWhiteSpace(ep.Name))
                    {
                        res.EdgePairs.Add(new EdgePairResult(ep.Name, ep.RefA, ep.RefB, false, default, default, default, default, double.NaN, ep.Nominal, ep.TolerancePlus, ep.ToleranceMinus, false, default, default));
                        res.Timings.NodeTimings[ep.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Angle", VisionToolExecutionStage.Measurement, 30,
            c => c.Angles is { Count: > 0 },
            (c, res) =>
            {
                if (c.Angles == null) return;
                foreach (var a in c.Angles)
                    if (a is not null && !string.IsNullOrWhiteSpace(a.Name))
                    {
                        res.Angles.Add(new AngleResult(a.Name, a.LineA, a.LineB, double.NaN, a.Nominal, a.TolerancePlus, a.ToleranceMinus, false, false, default, default, default));
                        res.Timings.NodeTimings[a.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("Distance", VisionToolExecutionStage.Measurement, 40,
            c => c.Distances is { Count: > 0 },
            (c, res) =>
            {
                if (c.Distances == null) return;
                foreach (var d in c.Distances)
                    if (d is not null && !string.IsNullOrWhiteSpace(d.Name))
                    {
                        res.Distances.Add(new DistanceCheckResult(d.Name, d.PointA, d.PointB, double.NaN, d.Nominal, d.TolerancePlus, d.ToleranceMinus, false));
                        res.Timings.NodeTimings[d.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("LineLineDistance", VisionToolExecutionStage.Measurement, 50,
            c => c.LineToLineDistances is { Count: > 0 },
            (c, res) =>
            {
                if (c.LineToLineDistances == null) return;
                foreach (var dd in c.LineToLineDistances)
                    if (dd is not null && !string.IsNullOrWhiteSpace(dd.Name))
                    {
                        res.LineToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.LineA, dd.LineB, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default));
                        res.Timings.NodeTimings[dd.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("PointLineDistance", VisionToolExecutionStage.Measurement, 60,
            c => c.PointToLineDistances is { Count: > 0 },
            (c, res) =>
            {
                if (c.PointToLineDistances == null) return;
                foreach (var dd in c.PointToLineDistances)
                    if (dd is not null && !string.IsNullOrWhiteSpace(dd.Name))
                    {
                        res.PointToLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.Point, dd.Line, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default));
                        res.Timings.NodeTimings[dd.Name] = 0;
                    }
            }));

        r.Register(new DelegateVisionToolExecutor("SegmentLineDistance", VisionToolExecutionStage.Measurement, 70,
            c => c.SegmentLineDistances is { Count: > 0 },
            (c, res) =>
            {
                if (c.SegmentLineDistances == null) return;
                foreach (var dd in c.SegmentLineDistances)
                    if (dd is not null && !string.IsNullOrWhiteSpace(dd.Name))
                    {
                        res.SegmentLineDistances.Add(new SegmentDistanceResult(dd.Name, dd.LineA, dd.LineB, double.NaN, dd.Nominal, dd.TolerancePlus, dd.ToleranceMinus, false, default, default));
                        res.Timings.NodeTimings[dd.Name] = 0;
                    }
            }));

        // Identification Stage
        r.Register(new DelegateVisionToolExecutor("CodeDetection", VisionToolExecutionStage.Identification, 10,
            c => c.CodeDetections is { Count: > 0 },
            (c, res) =>
            {
                if (c.CodeDetections == null) return;
                foreach (var cdt in c.CodeDetections)
                    res.CodeDetections.Add(new CodeDetectionResult(cdt.Name, Found: false, Text: string.Empty, BoundingBox: new Rect(0, 0, 0, 0), Angle: 0.0, Pass: false, ExpectedSpec: cdt.ExpectedText ?? ""));
            }));

        r.Register(new DelegateVisionToolExecutor("OCR", VisionToolExecutionStage.Identification, 20,
            c => c.Ocrs is { Count: > 0 },
            (c, res) =>
            {
                if (c.Ocrs == null) return;
                foreach (var ocr in c.Ocrs)
                    res.Ocrs.Add(new OcrResult(ocr.Name, found: false, text: string.Empty, boundingBoxes: new List<Rect>(), confidence: 0.0, pass: false, expectedSpec: ocr.ExpectedText ?? "", message: "Skipped or Origin Not Found"));
            }));

        // Logic Stage
        r.Register(new DelegateVisionToolExecutor("Condition", VisionToolExecutionStage.Logic, 10,
            c => c.Conditions is { Count: > 0 },
            (c, res) => InspectionService.EvaluateConditions(c, res)));

        r.Register(new DelegateVisionToolExecutor("MasterJudge", VisionToolExecutionStage.Logic, 20,
            c => c.MasterJudges is { Count: > 0 },
            (c, res) =>
            {
                if (c.MasterJudges == null || c.MasterJudges.Count == 0) return;
                var mj = c.MasterJudges[0];
                res.MasterJudge = new MasterJudgeResult
                {
                    Name = string.IsNullOrWhiteSpace(mj.Name) ? "MasterJudge1" : mj.Name,
                    IsPass = false,
                    Mode = mj.Mode,
                    PlcNumericCode = mj.NgPlcCode,
                    Summary = "Origin NG"
                };
            }));
    }
}
