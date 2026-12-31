using System;

namespace TestExtractApp;

class Program
{
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("license-default", StringComparison.OrdinalIgnoreCase))
        {
            LicenseSystemTests.RunDefaultServerAndOfflineTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("ai-assistant", StringComparison.OrdinalIgnoreCase) || args[0].Equals("mcp", StringComparison.OrdinalIgnoreCase) || args[0].Equals("ai", StringComparison.OrdinalIgnoreCase)))
        {
            AiAssistantAndMcpTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("roll-map", StringComparison.OrdinalIgnoreCase) || args[0].Equals("roll-defect", StringComparison.OrdinalIgnoreCase)))
        {
            RollDefectPartSequenceTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("hik-stream", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hik", StringComparison.OrdinalIgnoreCase) || args[0].Equals("snap", StringComparison.OrdinalIgnoreCase)))
        {
            CameraTest.TestHikHighSpeedStreamingOptimization();
            CameraTest.TestSnapshotFrameOwnershipAndNoObjectDisposedException();
            return;
        }

        if (args.Length > 0 && args[0].Equals("inspect-mvs", StringComparison.OrdinalIgnoreCase))
        {
            CameraTest.InspectMvsMethods();
            CameraTest.BenchmarkBayerAndCopies();
            CameraTest.TestHikHighSpeedStreamingOptimization();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("blob", StringComparison.OrdinalIgnoreCase) || args[0].Equals("blob-spec", StringComparison.OrdinalIgnoreCase) || args[0].Equals("blobspec", StringComparison.OrdinalIgnoreCase)))
        {
            NewJobAndBlobSpecTests.RunTests();
            BlobCountingModeTests.RunTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("code-detection", StringComparison.OrdinalIgnoreCase) || args[0].Equals("code", StringComparison.OrdinalIgnoreCase) || args[0].Equals("qr", StringComparison.OrdinalIgnoreCase) || args[0].Equals("cdt", StringComparison.OrdinalIgnoreCase)))
        {
            CodeDetectionResultTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("object-counting", StringComparison.OrdinalIgnoreCase) || args[0].Equals("oc", StringComparison.OrdinalIgnoreCase) || args[0].Equals("objectcounting", StringComparison.OrdinalIgnoreCase)))
        {
            ObjectCountingTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("blister", StringComparison.OrdinalIgnoreCase) || args[0].Equals("pill", StringComparison.OrdinalIgnoreCase)))
        {
            ObjectCountingTests.Test_RealUserBlisterPack_PillCounting();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("android-camera", StringComparison.OrdinalIgnoreCase) || args[0].Equals("android", StringComparison.OrdinalIgnoreCase) || args[0].Equals("s24", StringComparison.OrdinalIgnoreCase)))
        {
            AndroidCameraProModeTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("speed", StringComparison.OrdinalIgnoreCase) || args[0].Equals("continuous-speed", StringComparison.OrdinalIgnoreCase) || args[0].Equals("continuous-render", StringComparison.OrdinalIgnoreCase) || args[0].Equals("static-ok", StringComparison.OrdinalIgnoreCase)))
        {
            ToolEditorContinuousRenderAndSpeedTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("slot-preview", StringComparison.OrdinalIgnoreCase) || args[0].Equals("pin-slot", StringComparison.OrdinalIgnoreCase) || args[0].Equals("continuous-slot", StringComparison.OrdinalIgnoreCase)))
        {
            ToolEditorContinuousSlotPreviewTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("queue-direction", StringComparison.OrdinalIgnoreCase) || args[0].Equals("queue-dir", StringComparison.OrdinalIgnoreCase) || args[0].Equals("reverse-queue", StringComparison.OrdinalIgnoreCase)))
        {
            ToolEditorQueueDirectionTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("column", StringComparison.OrdinalIgnoreCase) || args[0].Equals("column-resize", StringComparison.OrdinalIgnoreCase) || args[0].Equals("editor-column", StringComparison.OrdinalIgnoreCase)))
        {
            ToolEditorColumnResizeTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("inspection-log", StringComparison.OrdinalIgnoreCase) || args[0].Equals("history", StringComparison.OrdinalIgnoreCase) || args[0].Equals("spc", StringComparison.OrdinalIgnoreCase)))
        {
            InspectionLogPersistenceTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("tab-lock", StringComparison.OrdinalIgnoreCase) || args[0].Equals("continuous-tab", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hide-tabbar", StringComparison.OrdinalIgnoreCase)))
        {
            MainWindowContinuousTabLockTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("plc-queue", StringComparison.OrdinalIgnoreCase) || args[0].Equals("continuous-queue", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-continuous", StringComparison.OrdinalIgnoreCase)))
        {
            PlcContinuousQueueTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("reset-queue", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hmi-queue", StringComparison.OrdinalIgnoreCase)))
        {
            PlcResetQueueAndHmiTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("plc-isolation", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-conflict", StringComparison.OrdinalIgnoreCase)))
        {
            PlcConflictAndHmiIsolationTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("sc", StringComparison.OrdinalIgnoreCase) || args[0].Equals("sc-roi", StringComparison.OrdinalIgnoreCase)))
        {
            SurfaceCompareAndCaliperRoiTests.RunTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("sc-repro", StringComparison.OrdinalIgnoreCase))
        {
            SurfaceCompareAndCaliperRoiTests.Test_ReproduceUserJobBlackTemplate();
            return;
        }

        if (args.Length > 0 && args[0].Equals("backup", StringComparison.OrdinalIgnoreCase))
        {
            SystemConfigBackupAndOqcDbMatchTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("mask", StringComparison.OrdinalIgnoreCase) || args[0].Equals("preprocess-mask", StringComparison.OrdinalIgnoreCase) || args[0].Equals("roi-mask", StringComparison.OrdinalIgnoreCase)))
        {
            PreprocessRoiMaskingTest.RunTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("mvp3", StringComparison.OrdinalIgnoreCase) || args[0].Equals("int8", StringComparison.OrdinalIgnoreCase) || args[0].Equals("mvp-int8", StringComparison.OrdinalIgnoreCase) || args[0].Equals("shape3", StringComparison.OrdinalIgnoreCase)))
        {
            MvpShapeMatch3AndInt8Tests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("mvp2", StringComparison.OrdinalIgnoreCase))
        {
            MvpShapeMatch2PreprocessTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("contour", StringComparison.OrdinalIgnoreCase))
        {
            ContourCompareTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("config", StringComparison.OrdinalIgnoreCase) || args[0].Equals("config-persist", StringComparison.OrdinalIgnoreCase)))
        {
            ReleaseConfigPersistenceTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("calib", StringComparison.OrdinalIgnoreCase))
        {
            ToolCalibFactorTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("pdf", StringComparison.OrdinalIgnoreCase))
        {
            PdfSourceTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("newjob", StringComparison.OrdinalIgnoreCase))
        {
            NewJobDefaultToolsTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("roi", StringComparison.OrdinalIgnoreCase))
        {
            PerformanceOptimizationTests.RunRoiEditRegressionTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("origin", StringComparison.OrdinalIgnoreCase))
        {
            OriginTemplateJobTest.RunTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("undistort", StringComparison.OrdinalIgnoreCase) || args[0].Equals("origin-undistort", StringComparison.OrdinalIgnoreCase)))
        {
            UndistortPipelineTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("productassign", StringComparison.OrdinalIgnoreCase))
        {
            ProductAssignAndCodeSyncTest.RunTests();
            RemoteServerAndJobManagerTests.RunTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("oqc", StringComparison.OrdinalIgnoreCase) || args[0].Equals("crosshair", StringComparison.OrdinalIgnoreCase)))
        {
            OqcLiveViewOnJobLoadTests.RunTests();
            CrosshairOverlayTests.RunTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("hmi", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hmi-test", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hmi-shortcut", StringComparison.OrdinalIgnoreCase)))
        {
            HmiDesignerPersistenceTests.RunAllTests();
            HmiStateAndLifecycleTests.RunAllTests();
            HmiButtonShortcutTests.RunAllTests();
            HmiDesignerUiOverhaulTests.RunAllTests();
            HmiButtonPlcReliabilityTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("hmi-reliability", StringComparison.OrdinalIgnoreCase) || args[0].Equals("hmi-plc", StringComparison.OrdinalIgnoreCase)))
        {
            HmiButtonPlcReliabilityTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("plc", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-tests", StringComparison.OrdinalIgnoreCase)))
        {
            PlcTests.RunAllTestsAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("signal", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-signal", StringComparison.OrdinalIgnoreCase)))
        {
            PlcSignalTypeTests.RunAllTestsAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("handshake", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-handshake", StringComparison.OrdinalIgnoreCase)))
        {
            PlcHandshakePersistenceTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("numeric", StringComparison.OrdinalIgnoreCase) || args[0].Equals("word", StringComparison.OrdinalIgnoreCase) || args[0].Equals("int16", StringComparison.OrdinalIgnoreCase) || args[0].Equals("handshake-numeric", StringComparison.OrdinalIgnoreCase)))
        {
            PlcHandshakeNumericModeTests.RunAllTestsAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("delay", StringComparison.OrdinalIgnoreCase) || args[0].Equals("handshake-delay", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-delay", StringComparison.OrdinalIgnoreCase)))
        {
            PlcHandshakeDelayTests.RunAllTestsAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("sld", StringComparison.OrdinalIgnoreCase) || args[0].Equals("segment-line", StringComparison.OrdinalIgnoreCase)))
        {
            SegmentLineDistanceSelectionTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("preprocess-fft", StringComparison.OrdinalIgnoreCase) || args[0].Equals("fft", StringComparison.OrdinalIgnoreCase) || args[0].Equals("histogram", StringComparison.OrdinalIgnoreCase)))
        {
            PreprocessFftAndHistogramTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("preprocess-filters", StringComparison.OrdinalIgnoreCase) || args[0].Equals("filters", StringComparison.OrdinalIgnoreCase)))
        {
            PreprocessExpandedFiltersTests.RunAllTests();
            PreprocessFftAndHistogramTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("image-output", StringComparison.OrdinalIgnoreCase) || args[0].Equals("imageoutput", StringComparison.OrdinalIgnoreCase) || args[0].Equals("result-table", StringComparison.OrdinalIgnoreCase)))
        {
            PreprocessAndImageOutputTests.RunTests();
        PreprocessExpandedFiltersTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("mask-overlay", StringComparison.OrdinalIgnoreCase) || args[0].Equals("preprocess-mask-overlay", StringComparison.OrdinalIgnoreCase)))
        {
            PreprocessMaskOverlayTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("plc-layout", StringComparison.OrdinalIgnoreCase) || args[0].Equals("plc-status", StringComparison.OrdinalIgnoreCase)))
        {
            ToolEditorLayoutAndPlcStatusTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("job-plc-params", StringComparison.OrdinalIgnoreCase) || args[0].Equals("stop-step", StringComparison.OrdinalIgnoreCase)))
        {
            JobRunParametersPlcTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("stop-ea", StringComparison.OrdinalIgnoreCase) || args[0].Equals("stopea", StringComparison.OrdinalIgnoreCase)))
        {
            StopEaTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("camera-roi", StringComparison.OrdinalIgnoreCase) || args[0].Equals("job-camera-roi", StringComparison.OrdinalIgnoreCase)))
        {
            JobCameraHardwareRoiTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("graph-node", StringComparison.OrdinalIgnoreCase) || args[0].Equals("node-status", StringComparison.OrdinalIgnoreCase)))
        {
            GraphNodeLayoutAndStatusTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("lighting", StringComparison.OrdinalIgnoreCase) || args[0].Equals("vilsz", StringComparison.OrdinalIgnoreCase)))
        {
            LightingControllerTests.RunAllTests();
            LightingServerClientTests.RunTests();
            LightingPatternTests.RunTests();
            VilSzLightingControllerTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("perf-pipeline", StringComparison.OrdinalIgnoreCase) || args[0].Equals("perf", StringComparison.OrdinalIgnoreCase) || args[0].Equals("multi-worker", StringComparison.OrdinalIgnoreCase)))
        {
            ParallelPerformancePipelineTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("queue-sync", StringComparison.OrdinalIgnoreCase) || args[0].Equals("sync-queue", StringComparison.OrdinalIgnoreCase)))
        {
            ContinuousQueueSyncRegressionTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("disk-guard", StringComparison.OrdinalIgnoreCase) || args[0].Equals("disk-space", StringComparison.OrdinalIgnoreCase) || args[0].Equals("session-folder", StringComparison.OrdinalIgnoreCase)))
        {
            DiskSpaceGuardAndSessionImageFolderTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("plugin-arch", StringComparison.OrdinalIgnoreCase) || args[0].Equals("tool-registry", StringComparison.OrdinalIgnoreCase)))
        {
            VisionToolPluginArchitectureTests.RunAllTests();
            return;
        }

        if (args.Length > 0 && (args[0].Equals("multicam", StringComparison.OrdinalIgnoreCase) || args[0].Equals("multicamera", StringComparison.OrdinalIgnoreCase)))
        {
            MultiCameraApproach1Tests.RunAllTests();
            return;
        }

        if (args.Length > 0 && args[0].Equals("ocr", StringComparison.OrdinalIgnoreCase))
        {
            OcrDetectorTests.RunTests();
            return;
        }

        HikApiTest.PrintApi();
        CameraTest.TestCameraParametersJobSerialization();
        CameraTest.TestNativeMatPoolAndMetadata();
        CameraTest.TestPlcMotionSyncService();
        CameraTest.TestRollDefectManagerAndShiftRegister();
        CameraTest.TestPhase5IndustrialHandshakeAndSoakTest();
        CameraTest.TestIndustrialUIAndQueueVisualization();
        CameraTest.TestDirectAddressSupport();
        CameraTest.TestZeroAllocationLiveViewAndMemoryOptimization();
        CameraTest.TestContinuousEngineHandshakeBypass();
        CameraTest.TestSystemMonitorAndNonBlockingRender();
        CameraTest.TestInspectionLogAndSpcEngine();
        CameraTest.TestFlowCanvasNodeRenameAndDownstreamReferences();
        CaliperAndLineTest.RunTests();
        ColorDiffTest.RunTests();
        RecentJobsAndCalibrationTest.RunTests();
        IconGenerator.GenerateAppIcons();
        ContinuousPipelineTest.RunTestsAsync().GetAwaiter().GetResult();
        PlcTagCsvServiceTest.RunTests();
        PlcTests.RunAllTestsAsync().GetAwaiter().GetResult();
        ManualInspectionTest.RunTests();
        LightingControllerTests.RunAllTests();
        LightingServerClientTests.RunTests();
        LightingPatternTests.RunTests();
        VilSzLightingControllerTests.RunAllTests();
        PreprocessRoiMaskingTest.RunTests();
        OriginTemplateJobTest.RunTests();
        ProductAssignAndCodeSyncTest.RunTests();
        PlcBridgeTest.RunTestsAsync().GetAwaiter().GetResult();
        RemoteServerAndJobManagerTests.RunTests();
        PreviewQualityTests.RunTests();
        NewJobAndBlobSpecTests.RunTests();
        UrlImageSourceAndRecentJobTests.RunTests();
        BlobCountingModeTests.RunTests();
        OqcLiveViewOnJobLoadTests.RunTests();
        CrosshairOverlayTests.RunTests();
        PreprocessAndImageOutputTests.RunTests();
        PreprocessExpandedFiltersTests.RunAllTests();
        PreprocessFftAndHistogramTests.RunAllTests();
        SurfaceCompareAndCaliperRoiTests.RunTests();
        OcrDetectorTests.RunTests();
        OtaUpdateServiceTests.RunAllTests();
        OtaPublisherServiceTests.RunAllTests();
        DocumentationSystemTests.RunAllTests();
        ChessboardRobustnessTests.RunAllTests();
        ChessboardCalibrationMismatchTests.RunAllTests();
        LicenseSystemTests.RunAllTests();
        DotnetRuntimeTests.RunAllTests();
        NewJobDefaultToolsTests.RunAllTests();
        UndistortPipelineTests.RunAllTests();
        UndistortResolutionTests.RunAll();
        PerformanceOptimizationTests.RunAllTests();
        ContinuousFlowRegressionTests.RunAllTests();
        ToolEditorAndOqcUxTests.RunAllTests();
        TimingAccountingTests.RunAllTests();
        PdfSourceTests.RunAllTests();
        SystemConfigBackupAndOqcDbMatchTests.RunAllTests();
        ToolCalibFactorTests.RunAllTests();
        ReleaseConfigPersistenceTests.RunAllTests();
        MvpShapeMatch2PreprocessTests.RunAllTests();
        MvpShapeMatch3AndInt8Tests.RunAllTests();
        ContourCompareTests.RunAllTests();
        HmiDesignerPersistenceTests.RunAllTests();
        HmiStateAndLifecycleTests.RunAllTests();
        HmiButtonShortcutTests.RunAllTests();
        HmiDesignerUiOverhaulTests.RunAllTests();
        PlcSignalTypeTests.RunAllTestsAsync().GetAwaiter().GetResult();
        PlcHandshakePersistenceTests.RunAllTests();
        PlcHandshakeNumericModeTests.RunAllTestsAsync().GetAwaiter().GetResult();
        PlcHandshakeDelayTests.RunAllTestsAsync().GetAwaiter().GetResult();
        ToolEditorColumnResizeTests.RunAllTests();
        MainWindowContinuousTabLockTests.RunAllTests();
        ToolEditorContinuousSlotPreviewTests.RunAllTests();
        SegmentLineDistanceSelectionTests.RunAllTests();
        PreprocessMaskOverlayTests.RunAllTests();
        ToolEditorLayoutAndPlcStatusTests.RunAllTests();
        JobRunParametersPlcTests.RunAllTests();
        JobCameraHardwareRoiTests.RunAllTests();
        GraphNodeLayoutAndStatusTests.RunAllTests();
        ParallelPerformancePipelineTests.RunAllTests();
        ContinuousQueueSyncRegressionTests.RunAllTests();
        HmiButtonPlcReliabilityTests.RunAllTests();
        AiAssistantAndMcpTests.RunAllTests();
        RollDefectPartSequenceTests.RunAllTests();
    }
}
