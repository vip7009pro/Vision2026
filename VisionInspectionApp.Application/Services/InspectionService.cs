using System;
using System.Collections.Concurrent;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.Application;

public partial class InspectionService : IInspectionService
{
    private readonly ImagePreprocessor _preprocessor;
    private readonly PatternMatcher _matcher;
    private readonly DistanceCalculator _distanceCalculator;
    private readonly LineDetector _lineDetector;
    private readonly IDefectDetector _defectDetector;

    private sealed class TrackState
    {
        public Point2d? LastOriginPos { get; set; }
        public double LastAngleDeg { get; set; }
        public ConcurrentDictionary<string, Point2d> LastPointPos { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly ConcurrentDictionary<string, TrackState> _trackByProductCode = new(StringComparer.OrdinalIgnoreCase);

    private readonly PLC.Services.IPlcManagerService? _plcManager;
    private readonly DB.Services.IDbManagerService? _dbManager;
    private readonly Licensing.ILicenseService? _licenseService;

    public InspectionService(
        ImagePreprocessor preprocessor,
        PatternMatcher matcher,
        DistanceCalculator distanceCalculator,
        LineDetector lineDetector,
        IDefectDetector defectDetector,
        PLC.Services.IPlcManagerService? plcManager = null,
        DB.Services.IDbManagerService? dbManager = null,
        Licensing.ILicenseService? licenseService = null)
    {
        _preprocessor = preprocessor;
        _matcher = matcher;
        _distanceCalculator = distanceCalculator;
        _lineDetector = lineDetector;
        _defectDetector = defectDetector;
        _plcManager = plcManager;
        _dbManager = dbManager;
        _licenseService = licenseService;
    }

    public InspectionResult Inspect(Mat image, VisionConfig config)
    {
        return Inspect(image, config, dbManagerOverride: null, options: null);
    }

    public InspectionResult Inspect(Mat image, VisionConfig config, DB.Services.IDbManagerService? dbManagerOverride)
    {
        return Inspect(image, config, dbManagerOverride, options: null);
    }

    public void ExecutePostInspectionSideEffects(VisionConfig config, InspectionResult result, DB.Services.IDbManagerService? dbManagerOverride = null)
    {
        if (config is null || result is null)
        {
            return;
        }

        ExecutePlcNodes(config, result, _plcManager);
        ExecuteDbNodes(config, result, dbManagerOverride ?? _dbManager, DbExecutionTiming.AfterFlow);
    }

    public void ResetTracking(string? productCode = null)
    {
        if (string.IsNullOrWhiteSpace(productCode))
        {
            _trackByProductCode.Clear();
            return;
        }

        _trackByProductCode.TryRemove(productCode, out _);
    }
}
