using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Application.Services.MultiCamera;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.ViewModels.PLC;
using VisionInspectionApp.UI.Views.ToolPanels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class MultiCameraApproach1Tests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=================================================================");
        Console.WriteLine("📷 RUNNING MULTI-CAMERA APPROACH 1 TESTS (2×25MP / SHARED TRIGGER / PER-CAM PLC)");
        Console.WriteLine("=================================================================");

        Test_01_BackwardCompatibility_SingleCameraJob();
        Test_02_BranchResolver_And_CrossCameraGuard();
        Test_03_FrameSynchronizer_ExactMatch_TimeoutNg_And_ResetNoLeak();
        Test_04_MultiBranchInspection_IsolatedOriginNg_And_MasterJudge();
        Test_05_PerCameraPlcHandshake_Bit_NumericInt16_And_Both();
        Test_06_ImageOutputPath_MultiCameraSubfolders();
        Test_07_2x25MP_MemoryBudget_And_SoakTest();
        Test_08_UiAndXamlIntegrity_MultiCameraControls();
        Test_09_AddMultipleImageSources_AutoIncrementsRefName_And_SlotId();
        Test_10_MixedFileAndCameraSources_IsolatedPreview_And_GridTilesPopulated();
        Test_11_MultiOrigin_IndependentRoi_TemplateFile_And_TrainSnapshot();
        Test_12_OtherTools_SurfaceContourObjectCountingColorDiff_UseOwnBranchImage();
        Test_13_PostRun_MultiOrigin_SeparateResults_Overlays_And_NodeStatus();
        Test_14_ImageSource_And_ImageOutput_IsolatedPreview_Overlays_And_SavedOutput();
        Test_15_MultiCamera_GridZoomPanOverlay_And_20SlotPreview_SingleAndContinuous();
        Test_16_PerCameraPlc_CameraKeyAliasMatching_Camera1ToImageSource1_WritesOkNgNotIdle();
        Test_17_ContinuousSummary_ProcessedImageCount_UIThreadNotify_And_1x2VerticalLayout();

        Console.WriteLine("✅ ALL MULTI-CAMERA APPROACH 1 TESTS PASSED (17/17)!");
        Console.WriteLine("=================================================================\n");
    }

    private static void Test_01_BackwardCompatibility_SingleCameraJob()
    {
        Console.Write("--- [1/8] Backward compatibility with legacy 1-cam .job JSON... ");
        string legacyJson = """
        {
          "ProductCode": "LEGACY_01",
          "ProductName": "SingleCamPart",
          "PixelsPerMm": 10.0,
          "ImageSources": [
            { "Name": "Camera 1", "SourceType": 0 }
          ]
        }
        """;
        var cfg = JsonSerializer.Deserialize<VisionConfig>(legacyJson);
        Assert(cfg != null, "Deserialized config must not be null");
        Assert(!cfg!.IsMultiCameraJob, "Legacy 1-cam job must have IsMultiCameraJob == false");
        Assert(cfg.Origins != null && cfg.MasterJudges != null && cfg.MultiCameraSync != null, "New collections must default non-null");
        Assert(cfg.MultiCameraSync.SyncMode == MultiCameraSyncMode.HardwareLineParallel, "Default sync mode must be HardwareLineParallel");

        var svc = CreateInspectionService();
        using var mat = new Mat(120, 120, MatType.CV_8UC3, new Scalar(128, 128, 128));
        var res = svc.Inspect(mat, cfg);
        Assert(res != null, "Legacy Inspect(Mat, config) must succeed");

        var hs = new IndustrialHandshakeConfig();
        Assert(hs.CameraOutputs != null && hs.CameraOutputs.Count == 0, "Default CameraOutputs must be empty");
        Console.WriteLine("PASSED");
    }

    private static void Test_02_BranchResolver_And_CrossCameraGuard()
    {
        Console.Write("--- [2/8] Branch resolver & Cross-camera pixel guard... ");
        var cfg = BuildTwoCameraConfig();
        var resolved = ToolGraphBranchResolver.Resolve(cfg);

        Assert(resolved.CrossCameraViolations.Count == 0, $"Expected 0 cross-cam violations, got: {string.Join("; ", resolved.CrossCameraViolations)}");
        Assert(resolved.NodeBranchById["n_p1"] == "Camera 1", "P1 must belong to Camera 1");
        Assert(resolved.NodeBranchById["n_p2"] == "Camera 2", "P2 must belong to Camera 2");
        Assert(resolved.NodeBranchById["n_mj"] == BranchResolutionResult.MasterBranchKey, "MasterJudge must belong to __MASTER__");
        Assert(resolved.OriginNameByBranch["Camera 1"] == "Origin_Cam1", "Origin_Cam1 must bind to Camera 1");
        Assert(resolved.OriginNameByBranch["Camera 2"] == "Origin_Cam2", "Origin_Cam2 must bind to Camera 2");

        // ValidateNewEdge must block CAM1 pixel node -> CAM2 pixel node
        var nP1 = cfg.ToolGraph.Nodes.First(n => n.Id == "n_p1");
        var nP2 = cfg.ToolGraph.Nodes.First(n => n.Id == "n_p2");
        var nMj = cfg.ToolGraph.Nodes.First(n => n.Id == "n_mj");
        Assert(!ToolGraphBranchResolver.ValidateNewEdge(cfg, nP1, nP2, out var err) && !string.IsNullOrEmpty(err),
            "Cross-camera edge between pixel tools must be blocked");
        Assert(ToolGraphBranchResolver.ValidateNewEdge(cfg, nP1, nMj, out _),
            "Edge from CAM1 into MasterJudge must be allowed");

        // Adding invalid edge directly (e.g., from corrupted file) must be flagged in CrossCameraViolations
        cfg.ToolGraph.Edges.Add(new ToolGraphEdge { FromNodeId = "n_p1", ToNodeId = "n_p2" });
        var invalidResolved = ToolGraphBranchResolver.Resolve(cfg);
        Assert(invalidResolved.CrossCameraViolations.Count > 0, "Corrupted cross-camera edge must be detected");
        Console.WriteLine("PASSED");
    }

    private static void Test_03_FrameSynchronizer_ExactMatch_TimeoutNg_And_ResetNoLeak()
    {
        Console.Write("--- [3/8] MultiCameraFrameSynchronizer (Match / Timeout NG / Reset No-Leak)... ");
        var received = new List<MultiCameraFrameBundle>();
        using var sync = new MultiCameraFrameSynchronizer(
            new[] { "Camera 1", "Camera 2" },
            syncTimeoutMs: 120,
            emitNgOnSyncTimeout: true,
            maxInFlightBundles: 4,
            onBundleReady: b =>
            {
                lock (received) received.Add(b);
            });

        // Case A: Exact match
        var c1 = new Mat(64, 64, MatType.CV_8UC3, new Scalar(10, 20, 30));
        var c2 = new Mat(64, 64, MatType.CV_8UC3, new Scalar(40, 50, 60));
        Assert(sync.SubmitFrame("Camera 1", c1), "CAM1 frame 1 should be accepted");
        Assert(sync.SubmitFrame("Camera 2", c2), "CAM2 frame 1 should be accepted");

        Assert(received.Count == 1, $"Expected 1 matched bundle, got {received.Count}");
        Assert(!received[0].IsSyncTimeout && received[0].FramesByCamera.Count == 2, "Matched bundle must contain both cameras");
        received[0].Dispose();
        sync.NotifyBundleCompleted();
        Assert(c1.IsDisposed && c2.IsDisposed, "Bundle Dispose() must release all transferred Mats");

        // Case B: Missing Camera 2 -> Timeout NG
        var c1Late = new Mat(64, 64, MatType.CV_8UC3, new Scalar(1, 2, 3));
        sync.SubmitFrame("Camera 1", c1Late);
        Thread.Sleep(240);

        MultiCameraFrameBundle? timeoutBundle;
        lock (received) timeoutBundle = received.Count >= 2 ? received[1] : null;
        Assert(timeoutBundle != null, "Timeout bundle must be emitted after syncTimeoutMs");
        Assert(timeoutBundle!.IsSyncTimeout, "Timeout bundle must set IsSyncTimeout == true");
        Assert(timeoutBundle.MissingCameraKeys.Contains("Camera 2", StringComparer.OrdinalIgnoreCase), "MissingCameraKeys must report Camera 2");
        timeoutBundle.Dispose();
        sync.NotifyBundleCompleted();
        Assert(c1Late.IsDisposed, "Timed-out bundle Dispose() must release surviving Mat");

        // Case C: Reset while pending frame exists -> immediate dispose, zero leak
        var pendingMat = new Mat(64, 64, MatType.CV_8UC3, new Scalar(9, 9, 9));
        sync.SubmitFrame("Camera 1", pendingMat);
        long prevEpoch = sync.CurrentEpoch;
        sync.Reset();
        Assert(sync.CurrentEpoch > prevEpoch, "Reset must increment Epoch");
        Assert(pendingMat.IsDisposed, "Reset must immediately dispose pending Mat");
        Assert(sync.PendingFrameCount == 0, "PendingFrameCount must be 0 after Reset");

        Console.WriteLine("PASSED");
    }

    private static void Test_04_MultiBranchInspection_IsolatedOriginNg_And_MasterJudge()
    {
        Console.Write("--- [4/8] Multi-branch pipeline, isolated Origin NG & MasterJudge... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionMultiCamTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            // Create a synthetic image with a distinct high-contrast cross template for CAM2 Origin
            using var cam1Img = new Mat(200, 200, MatType.CV_8UC3, new Scalar(30, 30, 30));
            using var cam2Img = new Mat(200, 200, MatType.CV_8UC3, new Scalar(30, 30, 30));
            Cv2.Rectangle(cam2Img, new Rect(60, 60, 60, 60), new Scalar(255, 255, 255), -1);
            Cv2.Circle(cam2Img, new Point(90, 90), 15, new Scalar(0, 0, 255), -1);

            string tplCam2Path = Path.Combine(tempDir, "origin_cam2.png");
            string tplCam1Path = Path.Combine(tempDir, "origin_cam1.png");
            using (var tpl2 = new Mat(cam2Img, new Rect(55, 55, 70, 70)))
            {
                Cv2.ImWrite(tplCam2Path, tpl2);
            }
            // Template for CAM1 does NOT exist in cam1Img (solid dark) -> CAM1 Origin NG!
            using (var tpl1 = new Mat(60, 60, MatType.CV_8UC3, new Scalar(255, 255, 255)))
            {
                Cv2.Circle(tpl1, new Point(30, 30), 20, new Scalar(0, 255, 0), -1);
                Cv2.ImWrite(tplCam1Path, tpl1);
            }

            var cfg = BuildTwoCameraConfig();
            cfg.Points.Clear();
            cfg.Origins.Clear();
            cfg.Origins.Add(new PointDefinition
            {
                Name = "Origin_Cam1",
                TemplateImageFile = tplCam1Path,
                TemplateRoi = new Roi { X = 10, Y = 10, Width = 60, Height = 60 },
                SearchRoi = new Roi { X = 0, Y = 0, Width = 200, Height = 200 },
                MatchScoreThreshold = 0.8
            });
            cfg.Origins.Add(new PointDefinition
            {
                Name = "Origin_Cam2",
                TemplateImageFile = tplCam2Path,
                TemplateRoi = new Roi { X = 55, Y = 55, Width = 70, Height = 70 },
                SearchRoi = new Roi { X = 0, Y = 0, Width = 200, Height = 200 },
                MatchScoreThreshold = 0.7
            });
            cfg.MasterJudges = new List<MasterJudgeDefinition>
            {
                new()
                {
                    Name = "MasterJudge1",
                    Mode = MasterJudgeMode.AllPass,
                    PassPlcCode = 2,
                    NgPlcCode = 3,
                    BranchNgPlcCodes = new Dictionary<string, short>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CAM1"] = 11,
                        ["CAM2"] = 12
                    }
                }
            };

            var svc = CreateInspectionService();
            var frames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase)
            {
                ["Camera 1"] = cam1Img,
                ["Camera 2"] = cam2Img
            };

            var resAll = svc.Inspect(frames, cfg);
            Assert(resAll.BranchResults.ContainsKey("Camera 1") && resAll.BranchResults.ContainsKey("Camera 2"), "Both BranchResults must exist");
            Assert(!resAll.BranchResults["Camera 1"].IsPass, "CAM1 must fail because its Origin template is missing");
            Assert(resAll.BranchResults["Camera 2"].IsPass, "CAM2 MUST remain isolated and PASS even when CAM1 Origin fails!");
            Assert(!resAll.Pass, "MasterJudge(AllPass) must fail when CAM1 fails");
            Assert(resAll.MasterJudge != null && resAll.MasterJudge.PlcNumericCode == 11,
                $"Expected BranchNgPlcCode=11 for CAM1-only NG, got {resAll.MasterJudge?.PlcNumericCode}");

            // AnyPass mode
            cfg.MasterJudges[0].Mode = MasterJudgeMode.AnyPass;
            var mjAny = InspectionService.EvaluateMasterJudge(cfg, resAll.BranchResults);
            Assert(mjAny.IsPass && mjAny.PlcNumericCode == 2, "MasterJudge(AnyPass) must PASS when CAM2 passed");

            // CustomExpression mode
            cfg.MasterJudges[0].Mode = MasterJudgeMode.CustomExpression;
            cfg.MasterJudges[0].CustomExpression = "CAM1 || CAM2";
            var mjOr = InspectionService.EvaluateMasterJudge(cfg, resAll.BranchResults);
            Assert(mjOr.IsPass, "CustomExpression 'CAM1 || CAM2' must PASS");

            cfg.MasterJudges[0].CustomExpression = "CAM1 && CAM2";
            var mjAnd = InspectionService.EvaluateMasterJudge(cfg, resAll.BranchResults);
            Assert(!mjAnd.IsPass && mjAnd.PlcNumericCode == 11, "CustomExpression 'CAM1 && CAM2' must FAIL with code 11");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_05_PerCameraPlcHandshake_Bit_NumericInt16_And_Both()
    {
        Console.Write("--- [5/8] Per-camera PLC Handshake (Bit / Int16 / Both / Data-Before-Strobe)... ");
        var mockPlc = new RecordingMockPlcService();
        var hsCfg = new IndustrialHandshakeConfig
        {
            PlcId = "PLC1",
            IsEnabled = true,
            NonBlockingMode = true,
            ReadyTagName = "M101",
            BusyTagName = "M102",
            DoneTagName = "M103",
            PassTagName = "M104",
            NgTagName = "M105",
            PlcAckTagName = "",
            ResultWordTagName = "D100",
            PassNumericValue = 2,
            NgNumericValue = 3,
            IdleNumericValue = 0,
            ClearResultWordOnReady = true,
            ResultOutputMode = PlcResultOutputMode.Both,
            PassSignalType = PlcSignalType.Level,
            NgSignalType = PlcSignalType.Level,
            DoneSignalType = PlcSignalType.Level,
            CameraOutputs = new ObservableCollection<PerCameraPlcOutputConfig>
            {
                new() { CameraKey = "Camera 1", IsEnabled = true, PassTagName = "M114", NgTagName = "M115", ResultWordTagName = "D101", PassNumericValue = 10, NgNumericValue = 11, IdleNumericValue = 0 },
                new() { CameraKey = "Camera 2", IsEnabled = true, PassTagName = "M116", NgTagName = "M117", ResultWordTagName = "D102", PassNumericValue = 20, NgNumericValue = 21, IdleNumericValue = 0 }
            }
        };

        using var sm = new IndustrialHandshakeStateMachine(mockPlc, "PLC1");
        sm.ApplyConfig(hsCfg);

        // SetReady must reset Master + Per-Camera Idle words
        sm.SetReadyAsync().GetAwaiter().GetResult();
        Assert(mockPlc.Writes.Any(w => w.Tag == "D101" && Equals(w.Value, (short)0)), "SetReady must reset D101 to Idle 0");
        Assert(mockPlc.Writes.Any(w => w.Tag == "D102" && Equals(w.Value, (short)0)), "SetReady must reset D102 to Idle 0");
        mockPlc.Writes.Clear();

        var outcome = PlcHandshakeOutcome.FromMulti(
            overallIsPass: false,
            overallNumericCodeOverride: 3,
            cameraPassMap: new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Camera 1"] = true,
                ["Camera 2"] = false
            });

        bool ok = sm.CompleteHandshakeAsync(outcome).GetAwaiter().GetResult();
        Assert(ok, "CompleteHandshakeAsync(Both) must succeed");

        int doneIdx = mockPlc.Writes.FindIndex(w => w.Tag == "M103" && Equals(w.Value, true));
        Assert(doneIdx >= 0, "Done strobe M103=true must be emitted");

        // Verify Master & Per-Camera values AND Data-Before-Strobe ordering
        AssertWrittenBefore(mockPlc.Writes, "M105", true, doneIdx, "Master NG bit");
        AssertWrittenBefore(mockPlc.Writes, "D100", (short)3, doneIdx, "Master NG word");
        AssertWrittenBefore(mockPlc.Writes, "M114", true, doneIdx, "CAM1 OK bit");
        AssertWrittenBefore(mockPlc.Writes, "M115", false, doneIdx, "CAM1 NG bit");
        AssertWrittenBefore(mockPlc.Writes, "D101", (short)10, doneIdx, "CAM1 OK word");
        AssertWrittenBefore(mockPlc.Writes, "M116", false, doneIdx, "CAM2 OK bit");
        AssertWrittenBefore(mockPlc.Writes, "M117", true, doneIdx, "CAM2 NG bit");
        AssertWrittenBefore(mockPlc.Writes, "D102", (short)21, doneIdx, "CAM2 NG word");

        // EnsureIndustrialTagsRegistered on real PlcManagerService registers per-cam tags
        string tempPlcCfg = Path.Combine(Path.GetTempPath(), $"plc_mc_test_{Guid.NewGuid():N}.json");
        try
        {
            using var mgr = new PlcManagerService(tempPlcCfg);
            mgr.Plcs.Add(new PlcModel { Id = "PLC1", Name = "PLC1", Enabled = true });
            mgr.IndustrialConfig.Handshake.CopyFrom(hsCfg);
            mgr.EnsureIndustrialTagsRegistered();
            foreach (var tagName in new[] { "M114", "M115", "D101", "M116", "M117", "D102" })
            {
                Assert(mgr.Tags.Any(t => string.Equals(t.Address, tagName, StringComparison.OrdinalIgnoreCase)),
                    $"EnsureIndustrialTagsRegistered must register {tagName}");
            }
        }
        finally
        {
            try { if (File.Exists(tempPlcCfg)) File.Delete(tempPlcCfg); } catch { }
            try { if (File.Exists(tempPlcCfg + ".backup")) File.Delete(tempPlcCfg + ".backup"); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_06_ImageOutputPath_MultiCameraSubfolders()
    {
        Console.Write("--- [6/8] ImageOutputPathHelper 1-cam vs multi-cam subfolders... ");
        var dt = new DateTime(2026, 12, 21, 14, 30, 0);
        string singleDir = ImageOutputPathHelper.BuildSessionImageFolderPath(@"C:\VisionOutput", "Sensor A", dt, "S001");
        Assert(singleDir == Path.Combine(@"C:\VisionOutput", "Sensor_A", "2026-12-21", "S001"),
            $"1-cam folder changed unexpectedly: {singleDir}");

        string cam1Dir = ImageOutputPathHelper.BuildSessionImageFolderPath(@"C:\VisionOutput", "Sensor A", dt, "S001", "Camera 1");
        string cam2Dir = ImageOutputPathHelper.BuildSessionImageFolderPath(@"C:\VisionOutput", "Sensor A", dt, "S001", "Camera 2");
        Assert(cam1Dir == Path.Combine(@"C:\VisionOutput", "Sensor_A", "2026-12-21", "S001", "Camera_1"), $"Unexpected cam1 dir: {cam1Dir}");
        Assert(cam2Dir == Path.Combine(@"C:\VisionOutput", "Sensor_A", "2026-12-21", "S001", "Camera_2"), $"Unexpected cam2 dir: {cam2Dir}");
        Console.WriteLine("PASSED");
    }

    private static void Test_07_2x25MP_MemoryBudget_And_SoakTest()
    {
        Console.Write("--- [7/8] 2×25MP worker cap & MultiCameraFrameSynchronizer soak test... ");
        var perf = new PerformanceSettings();
        int workers50Mp = perf.ResolveEffectiveWorkerCountForMultiCamera(processorCount: 16, activeCameraCount: 2, totalMegapixels: 50.0);
        Assert(workers50Mp >= 1 && workers50Mp <= 3, $"2×25MP worker count must be capped <= 3, got {workers50Mp}");

        long memBefore = GC.GetTotalMemory(forceFullCollection: true);
        int bundlesCompleted = 0;
        MultiCameraFrameSynchronizer? sync = null;
        sync = new MultiCameraFrameSynchronizer(
            new[] { "Camera 1", "Camera 2" },
            syncTimeoutMs: 250,
            emitNgOnSyncTimeout: true,
            maxInFlightBundles: 4,
            onBundleReady: b =>
            {
                try
                {
                    Assert(!b.IsSyncTimeout && b.FramesByCamera.Count == 2, "Soak bundle must be complete");
                    Interlocked.Increment(ref bundlesCompleted);
                }
                finally
                {
                    b.Dispose();
                    sync?.NotifyBundleCompleted();
                }
            });
        using (sync)
        {
            for (int i = 0; i < 10; i++)
            {
                using var m1 = new Mat(512, 512, MatType.CV_8UC3, new Scalar(i * 10, 20, 30));
                using var m2 = new Mat(512, 512, MatType.CV_8UC3, new Scalar(30, i * 10, 20));
                sync.SubmitFrame("Camera 1", m1.Clone());
                sync.SubmitFrame("Camera 2", m2.Clone());
            }
        }

        Assert(bundlesCompleted == 10, $"Expected 10 soak bundles, got {bundlesCompleted}");
        long memAfter = GC.GetTotalMemory(forceFullCollection: true);
        long growthMb = Math.Max(0, (memAfter - memBefore) / (1024 * 1024));
        Assert(growthMb < 25, $"Unexpected managed memory growth: {growthMb} MB");
        Console.WriteLine($"PASSED (workers50MP={workers50Mp}, bundles=10, delta={growthMb}MB)");
    }

    private static void Test_08_UiAndXamlIntegrity_MultiCameraControls()
    {
        Console.Write("--- [8/8] STA UI & XAML integrity (MasterJudgePanel, Swimlanes, PLC Grid)... ");
        string root = FindRepoRoot();

        var editorDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml"));
        foreach (var required in new[] { "GroupBoxesLayer", "MultiCameraPreviewGrid", "MasterJudgePanel", "NodeShadowLayer", "DiskSpaceStatusBadge", "RecentPartsQueueBlock" })
        {
            Assert(editorDoc.Descendants().Any(e =>
                e.Name.LocalName == required ||
                e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == required)),
                $"ToolEditorView.xaml missing required element '{required}'");
        }

        var plcDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "PLC", "PlcManagerWindow.xaml"));
        Assert(plcDoc.Descendants().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "DgPerCameraPlcOutputs")),
            "PlcManagerWindow.xaml must contain DgPerCameraPlcOutputs");

        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                var panel = new MasterJudgePanel();
                Assert(panel != null, "MasterJudgePanel must instantiate cleanly");

                var mockPlc = new RecordingMockPlcService();
                var plcVm = new PlcManagerViewModel(mockPlc);
                plcVm.AddDefaultTwoCameraOutputsCommand.Execute(null);
                Assert(plcVm.Handshake.CameraOutputs.Count == 2, "AddDefaultTwoCameraOutputs must add CAM1 and CAM2 rows");
                Assert(plcVm.Handshake.CameraOutputs[0].PassTagName == "M114" && plcVm.Handshake.CameraOutputs[0].ResultWordTagName == "D101",
                    "CAM1 default FX5U tags mismatch");
                Assert(plcVm.Handshake.CameraOutputs[1].PassTagName == "M116" && plcVm.Handshake.CameraOutputs[1].ResultWordTagName == "D102",
                    "CAM2 default FX5U tags mismatch");
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staEx != null) throw staEx;

        Console.WriteLine("PASSED");
    }

    private static void Test_09_AddMultipleImageSources_AutoIncrementsRefName_And_SlotId()
    {
        Console.Write("--- [9/10] Dragging multiple ImageSource/MasterJudge nodes auto-increments RefName & SlotId... ");
        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                vm.AddNode("ImageSource", new System.Windows.Point(100, 100));
                vm.AddNode("ImageSource", new System.Windows.Point(100, 380));
                vm.AddNode("MasterJudge", new System.Windows.Point(500, 240));

                var srcNodes = vm.Nodes.Where(n => n.Type == "ImageSource").ToList();
                Assert(srcNodes.Count == 2, $"Expected 2 ImageSource nodes, got {srcNodes.Count}");
                Assert(srcNodes[0].RefName == "ImageSource1", $"Expected ImageSource1, got '{srcNodes[0].RefName}'");
                Assert(srcNodes[1].RefName == "ImageSource2", $"Expected ImageSource2, got '{srcNodes[1].RefName}'");

                var cfg = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                    .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(vm) as VisionConfig;
                Assert(cfg != null && cfg.ImageSources.Count == 2, "Expected 2 ImageSourceDefinitions in _config");
                Assert(cfg!.ImageSources[0].CameraSlotId == "CAM1" && cfg.ImageSources[1].CameraSlotId == "CAM2",
                    $"Expected CAM1/CAM2 slot IDs, got {cfg.ImageSources[0].CameraSlotId}/{cfg.ImageSources[1].CameraSlotId}");
                Assert(cfg.IsMultiCameraJob, "IsMultiCameraJob must be true after adding 2 ImageSource nodes");
                Assert(vm.MultiCameraPreviewTiles.Count == 2, $"Expected 2 preview tiles, got {vm.MultiCameraPreviewTiles.Count}");
                Assert(cfg.MasterJudges.Count == 1 && cfg.MasterJudges[0].Name == "MasterJudge1",
                    "MasterJudge1 definition must be auto-created");
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staEx != null) throw staEx;
        Console.WriteLine("PASSED");
    }

    private static void Test_10_MixedFileAndCameraSources_IsolatedPreview_And_GridTilesPopulated()
    {
        Console.Write("--- [10/10] Mixed File + Camera sources isolate previews and populate 1x2/2x2 tiles... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionMcMixed_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string fileImgPath = Path.Combine(tempDir, "cam1_red.png");
            using (var redMat = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 0, 220)))
            {
                Cv2.ImWrite(fileImgPath, redMat);
            }

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.AddNode("ImageSource", new System.Windows.Point(80, 80));
                    vm.AddNode("ImageSource", new System.Windows.Point(80, 340));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;

                    cfg.ImageSources[0].SourceType = ImageSourceType.File;
                    cfg.ImageSources[0].FilePath = fileImgPath;
                    cfg.ImageSources[1].SourceType = ImageSourceType.Camera;
                    cfg.ImageSources[1].CameraIndex = -2; // Simulator

                    // Seed cache for Camera 2 (blue) distinctly from File 1 (red)
                    var setCache = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetMethod("SetImageSourceCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    using var blueCamMat = new Mat(100, 140, MatType.CV_8UC3, new Scalar(220, 40, 0));
                    setCache.Invoke(vm, new object?[] { "ImageSource2", "camera", blueCamMat });

                    // Switch layout to 1x2 -> both tiles MUST have distinct bitmaps (160x120 vs 140x100)
                    vm.SetPreviewLayoutCommand.Execute("Grid1x2");
                    Assert(vm.IsGrid1x2PreviewLayout, "Preview layout must be Grid1x2");
                    Assert(vm.MultiCameraPreviewTiles.Count == 2, "Must have 2 tiles");
                    var t1 = vm.MultiCameraPreviewTiles[0];
                    var t2 = vm.MultiCameraPreviewTiles[1];
                    Assert(t1.PreviewBitmap != null, "Tile 1 (File) PreviewBitmap must be populated");
                    Assert(t2.PreviewBitmap != null, "Tile 2 (Camera) PreviewBitmap must be populated");
                    Assert(t1.PreviewBitmap!.PixelWidth == 160 && t2.PreviewBitmap!.PixelWidth == 140,
                        $"Expected distinct tile widths (160 vs 140), got ({t1.PreviewBitmap.PixelWidth} vs {t2.PreviewBitmap.PixelWidth})");

                    // Switching to 2x2 must keep both tiles populated
                    vm.SetPreviewLayoutCommand.Execute("Grid2x2");
                    Assert(vm.IsGrid2x2PreviewLayout, "Preview layout must be Grid2x2");
                    Assert(t1.PreviewBitmap != null && t2.PreviewBitmap != null, "2x2 tiles must remain populated");

                    // Ensure Camera source in multi-camera mode does NOT steal shared File image when cache is cleared
                    var clearCache = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetMethod("ClearImageSourceCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    clearCache.Invoke(vm, new object?[] { "ImageSource2" });
                    using var fileClone = vm.LoadImageFromSourceForPreview(cfg.ImageSources[0]);
                    Assert(fileClone != null && !fileClone.Empty(), "File source must load its own image");
                    vm.SetSharedImageForDisplay(fileClone!, cfg.ImageSources[0]);
                    using var camAttempt = vm.LoadImageFromSourceForPreview(cfg.ImageSources[1]);
                    Assert(camAttempt == null, "Multi-camera Camera source must NOT fall back to _sharedImage holding File source 1!");
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_11_MultiOrigin_IndependentRoi_TemplateFile_And_TrainSnapshot()
    {
        Console.Write("--- [11/12] Multi-Origin independent ROI, template file & Train snapshot... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionMultiOrigin_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string img1Path = Path.Combine(tempDir, "cam1.png");
            string img2Path = Path.Combine(tempDir, "cam2.png");
            using (var m1 = new Mat(150, 200, MatType.CV_8UC3, new Scalar(0, 0, 220))) Cv2.ImWrite(img1Path, m1);
            using (var m2 = new Mat(240, 300, MatType.CV_8UC3, new Scalar(220, 50, 0))) Cv2.ImWrite(img2Path, m2);

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 50));
                    vm.AddNode("Origin", new System.Windows.Point(280, 50));
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 320));
                    vm.AddNode("Origin", new System.Windows.Point(280, 320));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;

                    cfg.ImageSources[0].FilePath = img1Path;
                    cfg.ImageSources[1].FilePath = img2Path;

                    var cam1Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource1");
                    var cam2Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource2");
                    var oriNodes = vm.Nodes.Where(n => n.Type == "Origin").ToList();
                    Assert(oriNodes.Count == 2, $"Expected 2 Origin nodes, got {oriNodes.Count}");
                    Assert(!string.Equals(oriNodes[0].RefName, oriNodes[1].RefName, StringComparison.OrdinalIgnoreCase),
                        $"Origin nodes must have distinct RefNames, got '{oriNodes[0].RefName}' and '{oriNodes[1].RefName}'");

                    // Connect ImageSource1 -> Origin1, ImageSource2 -> Origin2
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam1Node, oriNodes[0], "Out", "Image"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam2Node, oriNodes[1], "Out", "Image"));
                    vm.RefreshGraphBranchMetadata();

                    // Put cam1 image into global _sharedImage to simulate real user bug
                    using (var cam1Snap = vm.LoadImageFromSourceForPreview(cfg.ImageSources[0]))
                    {
                        vm.SetSharedImageForDisplay(cam1Snap!, cfg.ImageSources[0]);
                    }

                    // Select Origin2 and modify SearchRoi & TemplateRoi via ApplyRoiForLabel
                    var ori1Def = vm.ResolveOriginDef(oriNodes[0].RefName)!;
                    var ori2Def = vm.ResolveOriginDef(oriNodes[1].RefName)!;
                    Assert(!ReferenceEquals(ori1Def, ori2Def), "Origin1 and Origin2 must map to distinct PointDefinition instances!");

                    var orig1SearchBefore = ori1Def.SearchRoi;
                    vm.SelectedNode = oriNodes[1];
                    var applyRoi = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetMethod("ApplyRoiForLabel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    applyRoi.Invoke(vm, new object[] { "Origin S", new Roi { X = 12, Y = 24, Width = 88, Height = 66 } });

                    Assert(ori2Def.SearchRoi.X == 12 && ori2Def.SearchRoi.Width == 88, "Origin2 SearchRoi must update");
                    Assert(ori1Def.SearchRoi.X == orig1SearchBefore.X && ori1Def.SearchRoi.Width == orig1SearchBefore.Width,
                        "Editing Origin2 ROI must NOT mutate Origin1 ROI!");

                    // Verify snapshot for Origin2 returns ImageSource2 (300x240 blue), NOT ImageSource1 (200x150 red)
                    using var ori2Snap = vm.GetWorkingImageSnapshotForNode(oriNodes[1]);
                    Assert(ori2Snap.Width == 300 && ori2Snap.Height == 240,
                        $"Expected Origin2 working snapshot 300x240 (CAM2), got {ori2Snap.Width}x{ori2Snap.Height}");

                    // Verify distinct template filenames
                    string f1 = VisionInspectionApp.UI.ViewModels.ToolEditorViewModel.BuildOriginTemplateFileName(ori1Def, cfg);
                    string f2 = VisionInspectionApp.UI.ViewModels.ToolEditorViewModel.BuildOriginTemplateFileName(ori2Def, cfg);
                    Assert(f1 == "origin.png" && f2 != "origin.png" && f2.StartsWith("origin_"),
                        $"Expected distinct origin template filenames, got '{f1}' and '{f2}'");
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_12_OtherTools_SurfaceContourObjectCountingColorDiff_UseOwnBranchImage()
    {
        Console.Write("--- [12/12] All other tools (Point/SC/CC/OC/ColorDiff/Preprocess) use own branch snapshot... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionAllToolsBranch_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string img1Path = Path.Combine(tempDir, "cam1.png");
            string img2Path = Path.Combine(tempDir, "cam2.png");
            using (var m1 = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 0, 200))) Cv2.ImWrite(img1Path, m1);
            using (var m2 = new Mat(220, 320, MatType.CV_8UC3, new Scalar(200, 50, 0))) Cv2.ImWrite(img2Path, m2);

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 50));
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 350));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;
                    cfg.ImageSources[0].FilePath = img1Path;
                    cfg.ImageSources[1].FilePath = img2Path;

                    var cam2Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource2");
                    string[] toolTypes = { "Point", "SurfaceCompare", "ContourCompare", "ObjectCounting", "ColorDiff", "Preprocess" };
                    var created = new List<VisionInspectionApp.UI.ViewModels.ToolGraphNodeViewModel>();
                    for (int i = 0; i < toolTypes.Length; i++)
                    {
                        vm.AddNode(toolTypes[i], new System.Windows.Point(280 + i * 180, 350));
                        var nd = vm.Nodes.Last();
                        vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam2Node, nd, "Out", "Image"));
                        created.Add(nd);
                    }
                    vm.RefreshGraphBranchMetadata();

                    // Put cam1 image into global _sharedImage
                    using (var cam1Snap = vm.LoadImageFromSourceForPreview(cfg.ImageSources[0]))
                    {
                        vm.SetSharedImageForDisplay(cam1Snap!, cfg.ImageSources[0]);
                    }

                    // Every tool wired to CAM2 must get CAM2 (320x220), NEVER CAM1 (160x120)
                    foreach (var nd in created)
                    {
                        using var s = vm.GetWorkingImageSnapshotForNode(nd);
                        Assert(s.Width == 320 && s.Height == 220,
                            $"Tool '{nd.Type}' ({nd.RefName}) wired to ImageSource2 got {s.Width}x{s.Height} instead of 320x220!");
                    }
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_13_PostRun_MultiOrigin_SeparateResults_Overlays_And_NodeStatus()
    {
        Console.Write("--- [13/13] Post-run Multi-Origin: distinct results, preview, ROIs, labels, status... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionMultiOriginPostRun_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string img1Path = Path.Combine(tempDir, "cam1.png");
            string img2Path = Path.Combine(tempDir, "cam2.png");
            string tpl1Path = Path.Combine(tempDir, "origin.png");
            string tpl2Path = Path.Combine(tempDir, "origin_origin2.png");

            // CAM1 (200x150): dark bg with bright white square at (30,30)-(70,70)
            using (var m1 = new Mat(150, 200, MatType.CV_8UC3, new Scalar(20, 20, 20)))
            {
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(30, 30, 40, 40), new Scalar(245, 245, 245), -1);
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(40, 40, 20, 20), new Scalar(40, 40, 220), -1);
                Cv2.ImWrite(img1Path, m1);
                using var tpl1 = new Mat(m1, new OpenCvSharp.Rect(30, 30, 40, 40));
                Cv2.ImWrite(tpl1Path, tpl1);
            }

            // CAM2 (300x240): dark bg with distinct marker at (170,120)-(220,170)
            using (var m2 = new Mat(240, 300, MatType.CV_8UC3, new Scalar(15, 30, 15)))
            {
                Cv2.Circle(m2, new OpenCvSharp.Point(195, 145), 22, new Scalar(250, 220, 30), -1);
                Cv2.Rectangle(m2, new OpenCvSharp.Rect(185, 135, 20, 20), new Scalar(255, 60, 255), -1);
                Cv2.ImWrite(img2Path, m2);
                using var tpl2 = new Mat(m2, new OpenCvSharp.Rect(170, 120, 50, 50));
                Cv2.ImWrite(tpl2Path, tpl2);
            }

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 50));
                    vm.AddNode("Origin", new System.Windows.Point(280, 50));
                    vm.AddNode("ImageSource", new System.Windows.Point(50, 320));
                    vm.AddNode("Origin", new System.Windows.Point(280, 320));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;

                    cfg.ImageSources[0].FilePath = img1Path;
                    cfg.ImageSources[1].FilePath = img2Path;

                    var cam1Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource1");
                    var cam2Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource2");
                    var oriNodes = vm.Nodes.Where(n => n.Type == "Origin").ToList();
                    var ori1Node = oriNodes[0];
                    var ori2Node = oriNodes[1];

                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam1Node, ori1Node, "Out", "Image"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam2Node, ori2Node, "Out", "Image"));
                    vm.RefreshGraphBranchMetadata();

                    var ori1Def = vm.ResolveOriginDef(ori1Node.RefName)!;
                    var ori2Def = vm.ResolveOriginDef(ori2Node.RefName)!;

                    ori1Def.SearchRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 };
                    ori1Def.TemplateRoi = new Roi { X = 30, Y = 30, Width = 40, Height = 40 };
                    ori1Def.TemplateImageFile = tpl1Path;
                    ori1Def.MatchScoreThreshold = 0.7;

                    ori2Def.SearchRoi = new Roi { X = 140, Y = 95, Width = 120, Height = 110 };
                    ori2Def.TemplateRoi = new Roi { X = 170, Y = 120, Width = 50, Height = 50 };
                    ori2Def.TemplateImageFile = tpl2Path;
                    ori2Def.MatchScoreThreshold = 0.7;

                    vm.SyncToolGraphToConfig();

                    // Run real multi-camera InspectionService.Inspect
                    var svc = CreateInspectionService();
                    using var f1 = Cv2.ImRead(img1Path);
                    using var f2 = Cv2.ImRead(img2Path);
                    var frames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase)
                    {
                        [cfg.ImageSources[0].Name] = f1,
                        [cfg.ImageSources[1].Name] = f2
                    };
                    var result = svc.Inspect(frames, cfg);

                    Assert(result.OriginsByName.Count == 2, $"Expected 2 origins in OriginsByName, got {result.OriginsByName.Count}");
                    var r1 = result.GetOriginResult(ori1Node.RefName);
                    var r2 = result.GetOriginResult(ori2Node.RefName);
                    Assert(r1 != null && r2 != null, "Both Origin1 and Origin2 results must exist in OriginsByName");
                    Assert(r1!.Pass && r2!.Pass, $"Expected both origins to PASS, got r1={r1.Pass} ({r1.Score:F3}), r2={r2.Pass} ({r2.Score:F3})");
                    Assert(Math.Abs(r2.Position.X - r1.Position.X) > 100,
                        $"Origin2 X ({r2.Position.X:F1}) must differ significantly from Origin1 X ({r1.Position.X:F1})");

                    // Test independent node statuses (force Origin1 NG, Origin2 OK in a synthetic check)
                    var syntheticRes = new InspectionResult { Pass = false };
                    syntheticRes.Origin = new PointMatchResult(ori1Node.RefName, new Point2d(50, 50), new OpenCvSharp.Rect(30, 30, 40, 40), 0.2, 0.7, false, 0);
                    syntheticRes.OriginsByName[ori1Node.RefName] = syntheticRes.Origin;
                    syntheticRes.OriginsByName[ori2Node.RefName] = new PointMatchResult(ori2Node.RefName, new Point2d(195, 145), new OpenCvSharp.Rect(170, 120, 50, 50), 0.95, 0.7, true, 0);

                    var st1 = VisionInspectionApp.UI.Services.GraphNodeStatusEvaluator.Evaluate(ori1Node, syntheticRes);
                    var st2 = VisionInspectionApp.UI.Services.GraphNodeStatusEvaluator.Evaluate(ori2Node, syntheticRes);
                    Assert(st1 == VisionInspectionApp.UI.ViewModels.NodeExecutionStatus.Ng && st2 == VisionInspectionApp.UI.ViewModels.NodeExecutionStatus.Ok,
                        $"Expected independent node status (Origin1=NG, Origin2=OK), got {st1} / {st2}");

                    var summaryText = VisionInspectionApp.UI.Services.InspectionResultSummaryBuilder.BuildOriginScoreText(syntheticRes);
                    Assert(summaryText.Contains(ori1Node.RefName) && summaryText.Contains(ori2Node.RefName),
                        $"Expected summary text to list both origins, got: {summaryText}");

                    // Simulate post-run UI state: _lastRun = result, _cachedFinalPreviewImage = CAM1 (200x150)
                    var lastRunField = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_lastRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var cachedPreviewField = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_cachedFinalPreviewImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    lastRunField.SetValue(vm, result);
                    cachedPreviewField.SetValue(vm, VisionInspectionApp.UI.Services.MatExtensions.ToBitmapSourceForDisplay(f1));

                    // Select Origin2 and refresh previews
                    vm.SelectedNode = ori2Node;
                    vm.RefreshPreviewsNow();

                    var previewBmp = vm.SelectedNodePreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(previewBmp != null &&
                           previewBmp.PixelWidth == 300 &&
                           previewBmp.PixelHeight == 240,
                        $"Expected Origin2 post-run preview 300x240 (CAM2), got {previewBmp?.PixelWidth}x{previewBmp?.PixelHeight}");

                    var searchOverlay = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayRectItem>()
                        .FirstOrDefault(r => string.Equals(r.Label, "Origin S", StringComparison.OrdinalIgnoreCase));
                    Assert(searchOverlay != null && searchOverlay.X == 140 && searchOverlay.Width == 120,
                        $"Expected Origin2 SearchRoi overlay at X=140, W=120; got X={searchOverlay?.X}, W={searchOverlay?.Width}");

                    var ptOverlay = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>()
                        .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Label));
                    Assert(ptOverlay != null && ptOverlay.Label!.StartsWith(ori2Node.RefName, StringComparison.OrdinalIgnoreCase),
                        $"Expected Origin2 point overlay label starting with '{ori2Node.RefName}', got '{ptOverlay?.Label}'");

                    // Also ensure EnsureTemplatePathsAbsolute handles config.Origins
                    ori2Def.TemplateImageFile = string.Empty;
                    var ensureTpl = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetMethod("EnsureTemplatePathsAbsolute", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    // Test safe invocation (no exception when job folder unset)
                    ensureTpl.Invoke(vm, new object[] { cfg });
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_14_ImageSource_And_ImageOutput_IsolatedPreview_Overlays_And_SavedOutput()
    {
        Console.Write("--- [14/14] ImageSource & ImageOutput isolated preview, overlays & saved camera subfolders... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "VisionImgSrcOutIso_" + Guid.NewGuid().ToString("N")[..8]);
        string outRoot = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outRoot);
        try
        {
            string img1Path = Path.Combine(tempDir, "cam1.png");
            string img2Path = Path.Combine(tempDir, "cam2.png");
            string tpl1Path = Path.Combine(tempDir, "origin.png");
            string tpl2Path = Path.Combine(tempDir, "origin_origin2.png");

            // CAM1 (200x150)
            using (var m1 = new Mat(150, 200, MatType.CV_8UC3, new Scalar(25, 25, 25)))
            {
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(30, 30, 40, 40), new Scalar(245, 245, 245), -1);
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(40, 40, 20, 20), new Scalar(40, 40, 220), -1);
                Cv2.ImWrite(img1Path, m1);
                using var tpl1 = new Mat(m1, new OpenCvSharp.Rect(30, 30, 40, 40));
                Cv2.ImWrite(tpl1Path, tpl1);
            }

            // CAM2 (320x240)
            using (var m2 = new Mat(240, 320, MatType.CV_8UC3, new Scalar(15, 35, 15)))
            {
                Cv2.Circle(m2, new OpenCvSharp.Point(205, 145), 22, new Scalar(250, 220, 30), -1);
                Cv2.Rectangle(m2, new OpenCvSharp.Rect(195, 135, 20, 20), new Scalar(255, 60, 255), -1);
                Cv2.ImWrite(img2Path, m2);
                using var tpl2 = new Mat(m2, new OpenCvSharp.Rect(180, 120, 50, 50));
                Cv2.ImWrite(tpl2Path, tpl2);
            }

            string savedPath1 = string.Empty;
            string savedPath2 = string.Empty;

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.PreprocessPreviewEnabled = true; // default thực tế khi người dùng mở app

                    vm.AddNode("ImageSource", new System.Windows.Point(40, 40));
                    vm.AddNode("Origin", new System.Windows.Point(260, 40));
                    vm.AddNode("ImageOutput", new System.Windows.Point(480, 40));

                    vm.AddNode("ImageSource", new System.Windows.Point(40, 320));
                    vm.AddNode("Origin", new System.Windows.Point(260, 320));
                    vm.AddNode("ImageOutput", new System.Windows.Point(480, 320));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;

                    cfg.ProductName = "IsoProd";
                    cfg.ImageSources[0].FilePath = img1Path;
                    cfg.ImageSources[1].FilePath = img2Path;

                    var cam1Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource1");
                    var cam2Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource2");
                    var oriNodes = vm.Nodes.Where(n => n.Type == "Origin").ToList();
                    var ori1Node = oriNodes[0];
                    var ori2Node = oriNodes[1];
                    var ioNodes = vm.Nodes.Where(n => n.Type == "ImageOutput").ToList();
                    var io1Node = ioNodes[0];
                    var io2Node = ioNodes[1];

                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam1Node, ori1Node, "Out", "Image"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(ori1Node, io1Node, "Out", "In"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam2Node, ori2Node, "Out", "Image"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(ori2Node, io2Node, "Out", "In"));

                    var ori1Def = vm.ResolveOriginDef(ori1Node.RefName)!;
                    var ori2Def = vm.ResolveOriginDef(ori2Node.RefName)!;
                    ori1Def.SearchRoi = new Roi { X = 12, Y = 14, Width = 96, Height = 92 };
                    ori1Def.TemplateRoi = new Roi { X = 30, Y = 30, Width = 40, Height = 40 };
                    ori1Def.TemplateImageFile = tpl1Path;
                    ori1Def.MatchScoreThreshold = 0.7;

                    ori2Def.SearchRoi = new Roi { X = 150, Y = 95, Width = 120, Height = 110 };
                    ori2Def.TemplateRoi = new Roi { X = 180, Y = 120, Width = 50, Height = 50 };
                    ori2Def.TemplateImageFile = tpl2Path;
                    ori2Def.MatchScoreThreshold = 0.7;

                    var io1Def = cfg.ImageOutputs.First(x => string.Equals(x.Name, io1Node.RefName, StringComparison.OrdinalIgnoreCase));
                    io1Def.InputNodeName = ori1Node.RefName;
                    io1Def.SaveFolderPath = outRoot;
                    io1Def.OrganizeByProductDateSession = true;
                    io1Def.EnableOutput = true;
                    io1Def.IncludeOverlay = false;
                    io1Def.ShowResultTable = false;
                    io1Def.Format = ImageOutputFormat.PNG;
                    io1Def.FileNameFormat = "cam1_out";

                    var io2Def = cfg.ImageOutputs.First(x => string.Equals(x.Name, io2Node.RefName, StringComparison.OrdinalIgnoreCase));
                    io2Def.InputNodeName = ori2Node.RefName;
                    io2Def.SaveFolderPath = outRoot;
                    io2Def.OrganizeByProductDateSession = true;
                    io2Def.EnableOutput = true;
                    io2Def.IncludeOverlay = false;
                    io2Def.ShowResultTable = false;
                    io2Def.Format = ImageOutputFormat.PNG;
                    io2Def.FileNameFormat = "cam2_out";

                    vm.RefreshGraphBranchMetadata();
                    vm.SyncToolGraphToConfig();

                    // Ép _sharedImage chứa ảnh CAM2 (320x240) giống tình huống sau khi thêm và chọn ảnh cho ImageSource2
                    using (var cam2Snap = vm.LoadImageFromSourceForPreview(cfg.ImageSources[1]))
                    {
                        Assert(cam2Snap != null && !cam2Snap.Empty(), "CAM2 snapshot must load");
                        vm.SetSharedImageForDisplay(cam2Snap!, cfg.ImageSources[1]);
                    }

                    // 1) Click lại ImageSource1 khi PreprocessPreviewEnabled=true => PHẢI hiện 200x150 (CAM1) và CHỈ overlay CAM1
                    vm.SelectedNode = cam1Node;
                    vm.RefreshPreviewsNow();
                    var src1Bmp = vm.SelectedNodePreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(src1Bmp != null && src1Bmp.PixelWidth == 200 && src1Bmp.PixelHeight == 150,
                        $"Click ImageSource1 expected 200x150 (CAM1), got {src1Bmp?.PixelWidth}x{src1Bmp?.PixelHeight}");
                    var src1Rects = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayRectItem>().ToList();
                    Assert(src1Rects.Any(r => r.Label == "Origin S" && r.X == 12 && r.Width == 96),
                        "ImageSource1 overlay must contain CAM1 SearchRoi (X=12, W=96)");
                    Assert(!src1Rects.Any(r => r.X == 150 && r.Width == 120),
                        "ImageSource1 overlay must NOT leak CAM2 SearchRoi (X=150, W=120)");

                    // 2) Click ImageSource2 => PHẢI hiện 320x240 (CAM2) và CHỈ overlay CAM2
                    vm.SelectedNode = cam2Node;
                    vm.RefreshPreviewsNow();
                    var src2Bmp = vm.SelectedNodePreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(src2Bmp != null && src2Bmp.PixelWidth == 320 && src2Bmp.PixelHeight == 240,
                        $"Click ImageSource2 expected 320x240 (CAM2), got {src2Bmp?.PixelWidth}x{src2Bmp?.PixelHeight}");
                    var src2Rects = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayRectItem>().ToList();
                    Assert(src2Rects.Any(r => r.Label == "Origin S" && r.X == 150 && r.Width == 120),
                        "ImageSource2 overlay must contain CAM2 SearchRoi (X=150, W=120)");
                    Assert(!src2Rects.Any(r => r.X == 12 && r.Width == 96),
                        "ImageSource2 overlay must NOT leak CAM1 SearchRoi (X=12, W=96)");

                    // 3) Thêm ImageSource3 chưa chọn file => PHẢI trả null (KHÔNG clone _sharedImage của CAM2!)
                    vm.AddNode("ImageSource", new System.Windows.Point(40, 600));
                    var cam3Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource3");
                    vm.UpdateSharedImageForImageSource(cfg.ImageSources.First(s => s.Name == "ImageSource3"));
                    vm.SelectedNode = cam3Node;
                    vm.RefreshPreviewsNow();
                    Assert(vm.SelectedNodePreviewImage == null,
                        $"Empty ImageSource3 must have null preview, got {vm.SelectedNodePreviewImage?.Width}x{vm.SelectedNodePreviewImage?.Height}");

                    // 4) Chọn ImageOutput1 (input = Origin của CAM1) trước Run khi _sharedImage vẫn là CAM2 => PHẢI hiện 200x150 (CAM1)
                    vm.SelectedNode = io1Node;
                    vm.RefreshPreviewsNow();
                    var io1BmpPre = vm.SelectedNodePreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(io1BmpPre != null && io1BmpPre.PixelWidth == 200 && io1BmpPre.PixelHeight == 150,
                        $"ImageOutput1 (pre-run) expected 200x150 (CAM1), got {io1BmpPre?.PixelWidth}x{io1BmpPre?.PixelHeight}");
                    var io1PreRects = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayRectItem>().ToList();
                    Assert(io1PreRects.Any(r => r.Label == "Origin S" && r.X == 12 && r.Width == 96),
                        "ImageOutput1 overlay (pre-run) must contain CAM1 SearchRoi");
                    Assert(!io1PreRects.Any(r => r.X == 150 && r.Width == 120),
                        "ImageOutput1 overlay (pre-run) must NOT contain CAM2 SearchRoi");

                    // 5) Chạy InspectionService.Inspect đa nhánh thật => ImageOutput1 & ImageOutput2 lưu đúng thư mục con và đúng kích thước ảnh
                    var svc = CreateInspectionService();
                    using var f1 = Cv2.ImRead(img1Path);
                    using var f2 = Cv2.ImRead(img2Path);
                    var frames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase)
                    {
                        [cfg.ImageSources[0].Name] = f1,
                        [cfg.ImageSources[1].Name] = f2
                    };
                    var runOpts = new InspectionExecutionOptions
                    {
                        SessionContext = new ImageOutputSessionContext("SES_ISO", new DateTime(2026, 12, 22, 9, 0, 0), "IsoProd")
                    };
                    var result = svc.Inspect(frames, cfg, options: runOpts);

                    var io1Res = result.ImageOutputs.FirstOrDefault(x => string.Equals(x.Name, io1Node.RefName, StringComparison.OrdinalIgnoreCase));
                    var io2Res = result.ImageOutputs.FirstOrDefault(x => string.Equals(x.Name, io2Node.RefName, StringComparison.OrdinalIgnoreCase));
                    Assert(io1Res != null && io1Res.Saved && io1Res.SavedFilePath.Contains("ImageSource1", StringComparison.OrdinalIgnoreCase),
                        $"ImageOutput1 must save inside ImageSource1 folder, got '{io1Res?.SavedFilePath}'");
                    Assert(io2Res != null && io2Res.Saved && io2Res.SavedFilePath.Contains("ImageSource2", StringComparison.OrdinalIgnoreCase),
                        $"ImageOutput2 must save inside ImageSource2 folder, got '{io2Res?.SavedFilePath}'");
                    savedPath1 = io1Res!.SavedFilePath;
                    savedPath2 = io2Res!.SavedFilePath;

                    // 6) Sau Run: chọn ImageOutput1 khi _lastRun != null & _sharedImage là CAM2 => vẫn PHẢI hiện 200x150 và nhãn Origin (CAM1)
                    var lastRunField = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_lastRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    lastRunField.SetValue(vm, result);
                    vm.SelectedNode = io1Node;
                    vm.RefreshPreviewsNow();
                    var io1BmpPost = vm.SelectedNodePreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(io1BmpPost != null && io1BmpPost.PixelWidth == 200 && io1BmpPost.PixelHeight == 150,
                        $"ImageOutput1 (post-run) expected 200x150 (CAM1), got {io1BmpPost?.PixelWidth}x{io1BmpPost?.PixelHeight}");
                    var io1Pts = vm.SelectedNodeOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>()
                        .Where(p => !string.IsNullOrWhiteSpace(p.Label)).ToList();
                    Assert(io1Pts.Any(p => p.Label!.StartsWith(ori1Node.RefName + ":", StringComparison.OrdinalIgnoreCase)),
                        $"ImageOutput1 post-run overlay must contain '{ori1Node.RefName}:' label");
                    Assert(!io1Pts.Any(p => p.Label!.StartsWith(ori2Node.RefName + ":", StringComparison.OrdinalIgnoreCase)),
                        $"ImageOutput1 post-run overlay must NOT contain '{ori2Node.RefName}:' label");
                }
                catch (Exception ex)
                {
                    staEx = new Exception(ex.ToString(), ex);
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;

            // Chờ AsyncImageSaver ghi file xong và xác minh kích thước ảnh từng camera
            var swWait = System.Diagnostics.Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 3000 && (!File.Exists(savedPath1) || !File.Exists(savedPath2)))
            {
                Thread.Sleep(50);
            }
            Assert(File.Exists(savedPath1), $"Saved ImageOutput1 file missing: {savedPath1}");
            Assert(File.Exists(savedPath2), $"Saved ImageOutput2 file missing: {savedPath2}");
            using (var s1 = Cv2.ImRead(savedPath1))
            {
                Assert(s1.Width == 200 && s1.Height == 150, $"Saved ImageOutput1 expected 200x150, got {s1.Width}x{s1.Height}");
            }
            using (var s2 = Cv2.ImRead(savedPath2))
            {
                Assert(s2.Width == 320 && s2.Height == 240, $"Saved ImageOutput2 expected 320x240, got {s2.Width}x{s2.Height}");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_15_MultiCamera_GridZoomPanOverlay_And_20SlotPreview_SingleAndContinuous()
    {
        Console.Write("--- [15/15] Grid Zoom/Pan+Overlay & 20-slot 1x1/1x2/2x2 preview (Run Once & Continuous)... ");
        string root = FindRepoRoot();

        // 1) Kiểm tra cấu trúc XAML của MultiCameraPreviewGridControl và ToolEditorView.xaml
        string gridCtrlPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolPanels", "MultiCameraPreviewGridControl.xaml");
        Assert(File.Exists(gridCtrlPath), "MultiCameraPreviewGridControl.xaml must exist");
        var gridDoc = XDocument.Load(gridCtrlPath);
        Assert(gridDoc.Descendants().Any(e => e.Name.LocalName == "ImageViewerControl"),
            "MultiCameraPreviewGridControl must host ImageViewerControl for Zoom/Pan + Overlay");

        string editorPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var editorDoc = XDocument.Load(editorPath);
        foreach (var reqName in new[] { "MultiCameraPreviewGrid", "RecentSlotLayoutSwitcher", "RecentSlotMultiCameraPreviewGrid", "BtnRecentSlotLayout1x1", "BtnRecentSlotLayout1x2", "BtnRecentSlotLayout2x2" })
        {
            Assert(editorDoc.Descendants().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == reqName)),
                $"ToolEditorView.xaml missing '{reqName}'");
        }
        int editorLines = File.ReadAllLines(editorPath).Length;
        Assert(editorLines < 2600, $"ToolEditorView.xaml must stay < 2600 lines (got {editorLines})");

        string tempDir = Path.Combine(Path.GetTempPath(), "VisionSlotMultiCam_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string img1Path = Path.Combine(tempDir, "cam1.png");
            string img2Path = Path.Combine(tempDir, "cam2.png");
            string tpl1Path = Path.Combine(tempDir, "origin.png");
            string tpl2Path = Path.Combine(tempDir, "origin_origin2.png");

            using (var m1 = new Mat(150, 200, MatType.CV_8UC3, new Scalar(25, 25, 25)))
            {
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(30, 30, 40, 40), new Scalar(245, 245, 245), -1);
                Cv2.Rectangle(m1, new OpenCvSharp.Rect(40, 40, 20, 20), new Scalar(40, 40, 220), -1);
                Cv2.ImWrite(img1Path, m1);
                using var tpl1 = new Mat(m1, new OpenCvSharp.Rect(30, 30, 40, 40));
                Cv2.ImWrite(tpl1Path, tpl1);
            }
            using (var m2 = new Mat(240, 320, MatType.CV_8UC3, new Scalar(15, 35, 15)))
            {
                Cv2.Circle(m2, new OpenCvSharp.Point(205, 145), 22, new Scalar(250, 220, 30), -1);
                Cv2.Rectangle(m2, new OpenCvSharp.Rect(195, 135, 20, 20), new Scalar(255, 60, 255), -1);
                Cv2.ImWrite(img2Path, m2);
                using var tpl2 = new Mat(m2, new OpenCvSharp.Rect(180, 120, 50, 50));
                Cv2.ImWrite(tpl2Path, tpl2);
            }

            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    vm.AddNode("ImageSource", new System.Windows.Point(40, 40));
                    vm.AddNode("Origin", new System.Windows.Point(260, 40));
                    vm.AddNode("ImageSource", new System.Windows.Point(40, 320));
                    vm.AddNode("Origin", new System.Windows.Point(260, 320));

                    var cfg = (VisionConfig)typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                        .GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm)!;

                    cfg.ImageSources[0].FilePath = img1Path;
                    cfg.ImageSources[1].FilePath = img2Path;

                    var cam1Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource1");
                    var cam2Node = vm.Nodes.First(n => n.Type == "ImageSource" && n.RefName == "ImageSource2");
                    var oriNodes = vm.Nodes.Where(n => n.Type == "Origin").ToList();
                    var ori1Node = oriNodes[0];
                    var ori2Node = oriNodes[1];

                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam1Node, ori1Node, "Out", "Image"));
                    vm.Edges.Add(new VisionInspectionApp.UI.ViewModels.ToolGraphEdgeViewModel(cam2Node, ori2Node, "Out", "Image"));

                    var ori1Def = vm.ResolveOriginDef(ori1Node.RefName)!;
                    var ori2Def = vm.ResolveOriginDef(ori2Node.RefName)!;
                    ori1Def.SearchRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 };
                    ori1Def.TemplateRoi = new Roi { X = 30, Y = 30, Width = 40, Height = 40 };
                    ori1Def.TemplateImageFile = tpl1Path;
                    ori1Def.MatchScoreThreshold = 0.7;

                    ori2Def.SearchRoi = new Roi { X = 150, Y = 95, Width = 120, Height = 110 };
                    ori2Def.TemplateRoi = new Roi { X = 180, Y = 120, Width = 50, Height = 50 };
                    ori2Def.TemplateImageFile = tpl2Path;
                    ori2Def.MatchScoreThreshold = 0.7;

                    vm.RefreshGraphBranchMetadata();
                    vm.SyncToolGraphToConfig();

                    var svc = CreateInspectionService();
                    using var f1 = Cv2.ImRead(img1Path);
                    using var f2 = Cv2.ImRead(img2Path);
                    var frames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase)
                    {
                        [cfg.ImageSources[0].Name] = f1,
                        [cfg.ImageSources[1].Name] = f2
                    };
                    var result = svc.Inspect(frames, cfg);

                    // 2) BranchDetailResults tách biệt từng nhánh + BuildForBranch đúng Origin từng camera
                    Assert(result.BranchDetailResults.Count == 2,
                        $"Expected 2 BranchDetailResults, got {result.BranchDetailResults.Count}");
                    var ov1 = VisionInspectionApp.UI.Services.RecentSlotOverlayBuilder.BuildForBranch(result, cfg, "ImageSource1", 200, 150);
                    var ov2 = VisionInspectionApp.UI.Services.RecentSlotOverlayBuilder.BuildForBranch(result, cfg, "ImageSource2", 320, 240);
                    Assert(ov1.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>().Any(p => (p.Label ?? "").StartsWith(ori1Node.RefName + ":", StringComparison.OrdinalIgnoreCase)) &&
                           !ov1.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>().Any(p => (p.Label ?? "").StartsWith(ori2Node.RefName + ":", StringComparison.OrdinalIgnoreCase)),
                        "CAM1 BuildForBranch overlay must contain only Origin1");
                    Assert(ov2.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>().Any(p => (p.Label ?? "").StartsWith(ori2Node.RefName + ":", StringComparison.OrdinalIgnoreCase)) &&
                           !ov2.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>().Any(p => (p.Label ?? "").StartsWith(ori1Node.RefName + ":", StringComparison.OrdinalIgnoreCase)),
                        "CAM2 BuildForBranch overlay must contain only Origin2");

                    // 3) Main MultiCameraPreviewTiles có cả ảnh lẫn overlay kết quả từng nhánh
                    vm.UpdateMultiCameraTileFromMat("ImageSource1", f1, cfg.ImageSources[0]);
                    vm.UpdateMultiCameraTileFromMat("ImageSource2", f2, cfg.ImageSources[1]);
                    vm.UpdateMultiCameraPreviewTilesFromResult(result);
                    Assert(vm.MultiCameraPreviewTiles.Count == 2, "Expected 2 main preview tiles");
                    Assert(vm.MultiCameraPreviewTiles.All(t => t.PreviewBitmap != null && t.OverlayItems.Count > 0),
                        "Every main preview tile must have both image and branch overlays");

                    // 4) Đẩy vào thanh 20 nấc kèm đủ 2 frame camera
                    vm.PushRecentPartInspectionResult(result, f1, null, frames);

                    // 5) Chế độ KHÔNG chạy liên tục (Run Once): click nấc 0 => CÓ overlay kết quả trên cả 1x1 & tiles 1x2/2x2
                    vm.IsRunningFolderFlow = false;
                    vm.SelectRecentPartSlotCommand.Execute("0");
                    Assert(vm.SelectedNodePreviewImage != null, "Non-continuous slot click must display preview image");
                    Assert(vm.SelectedNodeOverlayItems != null && vm.SelectedNodeOverlayItems.Count > 0,
                        "Non-continuous slot click (OK or NG) MUST display result overlays!");
                    Assert(vm.MultiCameraPreviewTiles.Count == 2 && vm.MultiCameraPreviewTiles.All(t => t.PreviewBitmap != null && t.OverlayItems.Count > 0),
                        "Non-continuous slot click must populate main grid tiles with overlays");
                    Assert(vm.RecentSlotMultiCameraTiles.Count == 2 && vm.RecentSlotMultiCameraTiles.All(t => t.PreviewBitmap != null && t.OverlayItems.Count > 0),
                        "Non-continuous slot click must populate 20-slot grid tiles with overlays");

                    // 6) Chế độ chạy liên tục: bật 1x2 & 2x2 trên thanh 20 nấc, rồi Focus vào CAM2
                    vm.IsRunningFolderFlow = true;
                    vm.SelectRecentPartSlotCommand.Execute("0");
                    vm.SetRecentSlotPreviewLayoutCommand.Execute("Grid1x2");
                    Assert(!vm.IsRecentSlotSinglePreviewLayout && vm.RecentSlotPreviewGridColumns == 1,
                        "20-slot Grid1x2 must switch out of single layout with 1 column (vertical stack: Cam 1 top, Cam 2 bottom)");
                    Assert(vm.RecentSlotMultiCameraTiles.Count == 2 && vm.RecentSlotMultiCameraTiles.All(t => t.PreviewBitmap != null && t.OverlayItems.Count > 0),
                        "20-slot Grid1x2 tiles must have both image and overlays");

                    vm.SetRecentSlotPreviewLayoutCommand.Execute("Grid2x2");
                    Assert(!vm.IsRecentSlotSinglePreviewLayout && vm.RecentSlotPreviewGridColumns == 2,
                        "20-slot Grid2x2 must stay grid layout with 2 columns");

                    var cam2Tile = vm.RecentSlotMultiCameraTiles.First(t => string.Equals(t.CameraKey, "ImageSource2", StringComparison.OrdinalIgnoreCase));
                    vm.FocusRecentSlotCameraTileCommand.Execute(cam2Tile);
                    Assert(vm.IsRecentSlotSinglePreviewLayout, "FocusRecentSlotCameraTile must switch back to 1x1");
                    var focusedBmp = vm.RecentSlotPreviewImage as System.Windows.Media.Imaging.BitmapSource;
                    Assert(focusedBmp != null && focusedBmp.PixelWidth == 320 && focusedBmp.PixelHeight == 240,
                        $"Focused CAM2 tile expected 320x240, got {focusedBmp?.PixelWidth}x{focusedBmp?.PixelHeight}");
                    Assert(vm.RecentSlotOverlayItems.OfType<VisionInspectionApp.UI.Controls.OverlayPointItem>()
                            .Any(p => (p.Label ?? "").StartsWith(ori2Node.RefName + ":", StringComparison.OrdinalIgnoreCase)),
                        "Focused CAM2 1x1 preview must display Origin2 overlay");

                    // 7) Verify 1-cam non-continuous slot click also renders overlays (OK case)
                    var vmSingle = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();
                    var singleRes = new InspectionResult { Pass = true };
                    singleRes.Origin = new PointMatchResult("Origin", new Point2d(50, 50), new OpenCvSharp.Rect(30, 30, 40, 40), 0.96, 0.7, true, 0);
                    singleRes.OriginsByName["Origin"] = singleRes.Origin;
                    vmSingle.PushRecentPartInspectionResult(singleRes, f1);
                    vmSingle.SelectRecentPartSlotCommand.Execute("0");
                    Assert(vmSingle.SelectedNodeOverlayItems != null && vmSingle.SelectedNodeOverlayItems.Count > 0,
                        "Single-cam OK slot click MUST also render result overlays!");
                }
                catch (Exception ex)
                {
                    staEx = new Exception(ex.ToString(), ex);
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staEx != null) throw staEx;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Console.WriteLine("PASSED");
    }

    private static void Test_16_PerCameraPlc_CameraKeyAliasMatching_Camera1ToImageSource1_WritesOkNgNotIdle()
    {
        Console.Write("--- [16/16] Per-camera PLC CameraKey alias matching ('Camera 1'/'Camera 2' <-> 'ImageSource1'/'ImageSource2')... ");

        // 1) Unit test trực tiếp TryResolveCameraKey không cần BuildPlcHandshakeOutcome
        var rawMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["ImageSource1"] = true,
            ["ImageSource2"] = false
        };
        Assert(IndustrialHandshakeStateMachine.TryResolveCameraKey("Camera 1", rawMap, out var k1, out var p1) && p1 && k1 == "ImageSource1",
            $"Expected 'Camera 1' -> 'ImageSource1' (true), got '{k1}' ({p1})");
        Assert(IndustrialHandshakeStateMachine.TryResolveCameraKey("Camera 2", rawMap, out var k2, out var p2) && !p2 && k2 == "ImageSource2",
            $"Expected 'Camera 2' -> 'ImageSource2' (false), got '{k2}' ({p2})");
        Assert(IndustrialHandshakeStateMachine.TryResolveCameraKey("CAM1", rawMap, out var k3, out var p3) && p3,
            $"Expected 'CAM1' -> true, got '{k3}' ({p3})");
        Assert(IndustrialHandshakeStateMachine.TryResolveCameraKey("camera_2", rawMap, out var k4, out var p4) && !p4,
            $"Expected 'camera_2' -> false, got '{k4}' ({p4})");

        // 2) End-to-end với đúng cấu hình trên ảnh người dùng gửi:
        //    Camera 1: M504/M505, D244 (OK=2, NG=3, Idle=1)
        //    Camera 2: M106/M107, D242 (OK=4, NG=5, Idle=6)
        var mockPlc = new RecordingMockPlcService();
        var hsCfg = new IndustrialHandshakeConfig
        {
            PlcId = "PLC1",
            IsEnabled = true,
            NonBlockingMode = true,
            ReadyTagName = "M101",
            BusyTagName = "M102",
            DoneTagName = "M103",
            PassTagName = "M104",
            NgTagName = "M105",
            PlcAckTagName = "",
            ResultWordTagName = "D100",
            PassNumericValue = 2,
            NgNumericValue = 3,
            IdleNumericValue = 0,
            ClearResultWordOnReady = true,
            ResultOutputMode = PlcResultOutputMode.Both,
            PassSignalType = PlcSignalType.Level,
            NgSignalType = PlcSignalType.Level,
            DoneSignalType = PlcSignalType.Level,
            CameraOutputs = new ObservableCollection<PerCameraPlcOutputConfig>
            {
                new() { CameraKey = "Camera 1", IsEnabled = true, PassTagName = "M504", NgTagName = "M505", ResultWordTagName = "D244", PassNumericValue = 2, NgNumericValue = 3, IdleNumericValue = 1 },
                new() { CameraKey = "Camera 2", IsEnabled = true, PassTagName = "M106", NgTagName = "M107", ResultWordTagName = "D242", PassNumericValue = 4, NgNumericValue = 5, IdleNumericValue = 6 }
            }
        };

        using var sm = new IndustrialHandshakeStateMachine(mockPlc, "PLC1");
        sm.ApplyConfig(hsCfg);

        // SetReady phải ghi Idle (1 và 6)
        sm.SetReadyAsync().GetAwaiter().GetResult();
        Assert(mockPlc.Writes.Any(w => w.Tag == "D244" && Equals(w.Value, (short)1)), "SetReady must write Idle=1 to D244");
        Assert(mockPlc.Writes.Any(w => w.Tag == "D242" && Equals(w.Value, (short)6)), "SetReady must write Idle=6 to D242");
        mockPlc.Writes.Clear();

        // Chạy CompleteHandshakeAsync bằng rawMap (chỉ có ImageSource1/ImageSource2)
        var rawOutcome = PlcHandshakeOutcome.FromMulti(overallIsPass: false, overallNumericCodeOverride: 3, cameraPassMap: rawMap);
        bool okRaw = sm.CompleteHandshakeAsync(rawOutcome).GetAwaiter().GetResult();
        Assert(okRaw, "CompleteHandshakeAsync(rawMap) must succeed");

        int doneIdx = mockPlc.Writes.FindIndex(w => w.Tag == "M103" && Equals(w.Value, true));
        Assert(doneIdx >= 0, "Done M103 must be emitted");

        int d244Idx = mockPlc.Writes.FindIndex(w => w.Tag == "D244" && Equals(w.Value, (short)2));
        int d242Idx = mockPlc.Writes.FindIndex(w => w.Tag == "D242" && Equals(w.Value, (short)5));
        int m504Idx = mockPlc.Writes.FindIndex(w => w.Tag == "M504" && Equals(w.Value, true));
        int m505Idx = mockPlc.Writes.FindIndex(w => w.Tag == "M505" && Equals(w.Value, false));
        int m106Idx = mockPlc.Writes.FindIndex(w => w.Tag == "M106" && Equals(w.Value, false));
        int m107Idx = mockPlc.Writes.FindIndex(w => w.Tag == "M107" && Equals(w.Value, true));

        Assert(d244Idx >= 0 && d244Idx < doneIdx, $"D244 must write OK=2 before Done (idx={d244Idx}, done={doneIdx})");
        Assert(d242Idx >= 0 && d242Idx < doneIdx, $"D242 must write NG=5 before Done (idx={d242Idx}, done={doneIdx})");
        Assert(m504Idx >= 0 && m504Idx < doneIdx && m505Idx >= 0 && m505Idx < doneIdx, "M504=true/M505=false must write before Done");
        Assert(m106Idx >= 0 && m106Idx < doneIdx && m107Idx >= 0 && m107Idx < doneIdx, "M106=false/M107=true must write before Done");

        // 3) Kiểm tra BuildPlcHandshakeOutcome cũng sinh đủ alias Camera 1 / Camera 2
        var res = new InspectionResult { Pass = false };
        res.BranchResults["ImageSource1"] = new CameraBranchResult { CameraSourceName = "ImageSource1", CameraSlotId = "CAM1", IsPass = true };
        res.BranchResults["ImageSource2"] = new CameraBranchResult { CameraSourceName = "ImageSource2", CameraSlotId = "CAM2", IsPass = false };
        var built = VisionInspectionApp.UI.ViewModels.ToolEditorViewModel.BuildPlcHandshakeOutcome(res);
        Assert(built.CameraPassMap != null &&
               built.CameraPassMap.TryGetValue("Camera 1", out var b1) && b1 &&
               built.CameraPassMap.TryGetValue("Camera 2", out var b2) && !b2,
            "BuildPlcHandshakeOutcome must populate Camera 1 / Camera 2 aliases");

        Console.WriteLine("PASSED");
    }

    private static VisionConfig BuildTwoCameraConfig()
    {
        return new VisionConfig
        {
            ProductCode = "MC_TEST",
            ProductName = "TwoCamProduct",
            ImageSources = new List<ImageSourceDefinition>
            {
                new() { Name = "Camera 1", CameraSlotId = "CAM1", IsEnabled = true, BranchAccentColor = "#3B82F6" },
                new() { Name = "Camera 2", CameraSlotId = "CAM2", IsEnabled = true, BranchAccentColor = "#10B981" }
            },
            Origins = new List<PointDefinition>
            {
                new() { Name = "Origin_Cam1" },
                new() { Name = "Origin_Cam2" }
            },
            Points = new List<PointDefinition>
            {
                new() { Name = "P1" },
                new() { Name = "P2" }
            },
            MasterJudges = new List<MasterJudgeDefinition>
            {
                new() { Name = "MasterJudge1", Mode = MasterJudgeMode.AllPass }
            },
            ToolGraph = new ToolGraph
            {
                Nodes = new List<ToolGraphNode>
                {
                    new() { Id = "n_cam1", Type = "ImageSource", RefName = "Camera 1" },
                    new() { Id = "n_o1", Type = "BranchOrigin", RefName = "Origin_Cam1" },
                    new() { Id = "n_p1", Type = "Point", RefName = "P1" },
                    new() { Id = "n_cam2", Type = "ImageSource", RefName = "Camera 2" },
                    new() { Id = "n_o2", Type = "BranchOrigin", RefName = "Origin_Cam2" },
                    new() { Id = "n_p2", Type = "Point", RefName = "P2" },
                    new() { Id = "n_mj", Type = "MasterJudge", RefName = "MasterJudge1" }
                },
                Edges = new List<ToolGraphEdge>
                {
                    new() { FromNodeId = "n_cam1", ToNodeId = "n_o1" },
                    new() { FromNodeId = "n_o1", ToNodeId = "n_p1" },
                    new() { FromNodeId = "n_p1", ToNodeId = "n_mj" },
                    new() { FromNodeId = "n_cam2", ToNodeId = "n_o2" },
                    new() { FromNodeId = "n_o2", ToNodeId = "n_p2" },
                    new() { FromNodeId = "n_p2", ToNodeId = "n_mj" }
                }
            }
        };
    }

    private static InspectionService CreateInspectionService()
        => new(new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector());

    private static void AssertWrittenBefore(List<(string Tag, object Value)> writes, string tag, object expected, int beforeIndex, string label)
    {
        int idx = writes.FindIndex(w => string.Equals(w.Tag, tag, StringComparison.OrdinalIgnoreCase) && Equals(w.Value, expected));
        Assert(idx >= 0, $"{label}: expected {tag}={expected} to be written");
        Assert(idx < beforeIndex, $"{label}: expected {tag}={expected} (idx={idx}) BEFORE Done M103 (idx={beforeIndex})");
    }

    private static void Test_17_ContinuousSummary_ProcessedImageCount_UIThreadNotify_And_1x2VerticalLayout()
    {
        Console.Write("--- [17/17] Continuous summary ProcessedImageCount UI-thread notify & 1x2 vertical stack layout... ");
        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                var vm = new VisionInspectionApp.UI.ViewModels.ToolEditorViewModel();

                // 1) Verify 1x2 layout stacks vertically (1 column x 2 rows) on BOTH Main Preview and 20-Slot Preview
                vm.SetPreviewLayoutCommand.Execute("Single");
                Assert(vm.PreviewGridColumns == 1, $"Main Single expected 1 col, got {vm.PreviewGridColumns}");
                vm.SetPreviewLayoutCommand.Execute("Grid1x2");
                Assert(vm.PreviewGridColumns == 1, $"Main Grid1x2 expected 1 col (vertical stack), got {vm.PreviewGridColumns}");
                vm.SetPreviewLayoutCommand.Execute("Grid2x2");
                Assert(vm.PreviewGridColumns == 2, $"Main Grid2x2 expected 2 cols, got {vm.PreviewGridColumns}");

                vm.SetRecentSlotPreviewLayoutCommand.Execute("Single");
                Assert(vm.RecentSlotPreviewGridColumns == 1, $"20-slot Single expected 1 col, got {vm.RecentSlotPreviewGridColumns}");
                vm.SetRecentSlotPreviewLayoutCommand.Execute("Grid1x2");
                Assert(vm.RecentSlotPreviewGridColumns == 1, $"20-slot Grid1x2 expected 1 col (vertical stack), got {vm.RecentSlotPreviewGridColumns}");
                vm.SetRecentSlotPreviewLayoutCommand.Execute("Grid2x2");
                Assert(vm.RecentSlotPreviewGridColumns == 2, $"20-slot Grid2x2 expected 2 cols, got {vm.RecentSlotPreviewGridColumns}");

                // 2) Verify RecordContinuousPartCompleted never prematurely stamps _lastNotifiedProcessedImageCount
                //    before UpdateContinuousStats/SyncContinuousSummaryMetrics raises PropertyChanged on the UI thread.
                int uiThreadId = Environment.CurrentManagedThreadId;
                int processedNotifyCount = 0;
                int lastNotifiedVal = -1;
                var notifyThreadIds = new List<int>();
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.ProcessedImageCount))
                    {
                        Interlocked.Increment(ref processedNotifyCount);
                        Volatile.Write(ref lastNotifiedVal, vm.ProcessedImageCount);
                        lock (notifyThreadIds) notifyThreadIds.Add(Environment.CurrentManagedThreadId);
                    }
                };

                var okRes = new InspectionResult { Pass = true };
                var ngRes = new InspectionResult { Pass = false };

                // Background increments without immediate stats sync must NOT stamp _lastNotifiedProcessedImageCount
                var lastField = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                    .GetField("_lastNotifiedProcessedImageCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                Task.Run(() =>
                {
                    vm.RecordContinuousPartCompleted(okRes, updateStatsNow: false);
                    vm.RecordContinuousPartCompleted(ngRes, updateStatsNow: false);
                    vm.RecordContinuousPartCompleted(okRes, updateStatsNow: false);
                }).GetAwaiter().GetResult();

                Assert((int)lastField.GetValue(vm)! == -1,
                    "Background increments must not stamp _lastNotifiedProcessedImageCount before UI sync");

                // Calling SyncContinuousSummaryMetrics on UI thread must fire ProcessedImageCount and match OK+NG
                var syncMethod = typeof(VisionInspectionApp.UI.ViewModels.ToolEditorViewModel)
                    .GetMethod("SyncContinuousSummaryMetrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                syncMethod.Invoke(vm, null);

                Assert(processedNotifyCount == 1, $"Expected 1 ProcessedImageCount notification after sync, got {processedNotifyCount}");
                Assert(lastNotifiedVal == 3 && vm.ProcessedImageCount == 3, $"Expected ProcessedImageCount=3, got {vm.ProcessedImageCount}");
                Assert(vm.ContinuousOkCount == 2 && vm.ContinuousNgCount == 1,
                    $"Expected OK=2 NG=1, got OK={vm.ContinuousOkCount} NG={vm.ContinuousNgCount}");
                Assert(notifyThreadIds.All(id => id == uiThreadId), "ProcessedImageCount notification must fire on UI thread");

                // Calling RecordContinuousPartCompleted(..., updateStatsNow: true) synchronously raises PropertyChanged each time
                vm.RecordContinuousPartCompleted(okRes, updateStatsNow: true);
                vm.RecordContinuousPartCompleted(ngRes, updateStatsNow: true);
                Assert(processedNotifyCount == 3, $"Expected 3 total notifications, got {processedNotifyCount}");
                Assert(vm.ProcessedImageCount == vm.ContinuousOkCount + vm.ContinuousNgCount && vm.ProcessedImageCount == 5,
                    $"Expected ProcessedImageCount == OK+NG == 5, got {vm.ProcessedImageCount}");

                // 3) Source-level guard for UI-thread coalescing & single-flight multi-cam render
                string root = FindRepoRoot();
                string slotSrc = File.ReadAllText(Path.Combine(root, "VisionInspectionApp.UI", "ViewModels", "ToolEditorViewModel.ContinuousSlotPreview.cs"));
                int recStart = slotSrc.IndexOf("public void RecordContinuousPartCompleted", StringComparison.Ordinal);
                int syncStart = slotSrc.IndexOf("private void SyncContinuousSummaryMetrics", StringComparison.Ordinal);
                Assert(recStart >= 0 && syncStart > recStart, "Could not locate RecordContinuousPartCompleted / SyncContinuousSummaryMetrics");
                string recBody = slotSrc.Substring(recStart, syncStart - recStart);
                Assert(!recBody.Contains("_lastNotifiedProcessedImageCount") && !recBody.Contains("OnPropertyChanged(nameof(ProcessedImageCount))"),
                    "RecordContinuousPartCompleted must NOT stamp _lastNotifiedProcessedImageCount or raise PropertyChanged directly from background thread");

                string queueSrc = File.ReadAllText(Path.Combine(root, "VisionInspectionApp.UI", "ViewModels", "Engine", "ToolEditorViewModel.RecentPartsAndQueue.cs"));
                Assert(queueSrc.Contains("_isContinuousStatsUpdatePending") && queueSrc.Contains("DispatcherPriority.DataBind"),
                    "UpdateContinuousStats must coalesce background updates using DispatcherPriority.DataBind");

                string multiSrc = File.ReadAllText(Path.Combine(root, "VisionInspectionApp.UI", "ViewModels", "ToolEditorViewModel.MultiCamera.cs"));
                Assert(multiSrc.Contains("uiRenderInFlight") && multiSrc.Contains("ApplyContinuousNoRenderPreview()"),
                    "StartMultiCameraContinuousFlow must use single-flight uiRenderInFlight and skip heavy clone/render when EnableCanvasRendering is false");

                string xamlSrc = File.ReadAllText(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml"));
                Assert(xamlSrc.Contains("xếp dọc") && !xamlSrc.Contains("Xem 2 camera song song (1x2)") && !xamlSrc.Contains("Xem song song 2 camera của nấc 20 nấc"),
                    "1x2 button ToolTips in ToolEditorView.xaml must reflect vertical stack layout");
            }
            catch (Exception ex)
            {
                staEx = new Exception(ex.ToString(), ex);
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staEx != null) throw staEx;
        Console.WriteLine("PASSED");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VisionInspectionApp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate VisionInspectionApp.slnx");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private sealed class RecordingMockPlcService : IPlcManagerService
    {
        public List<(string Tag, object Value)> Writes { get; } = new();
        public ObservableCollection<PlcModel> Plcs { get; } = new() { new PlcModel { Id = "PLC1", Name = "PLC1", Enabled = true, State = PlcConnectionState.Connected } };
        public ObservableCollection<PlcTag> Tags { get; } = new();
        public PlcTagCache Cache { get; } = new();
        public IPlcLogger Logger { get; } = new PlcLogger();
        public PlcPollingEngine PollingEngine => throw new NotSupportedException();
        public PlcIndustrialConfig IndustrialConfig { get; set; } = new();
        public string ConfigFilePath => string.Empty;
        public bool IsPollingActive => false;

        public event EventHandler<TagChangedEventArgs>? OnTagChanged { add { } remove { } }
        public event EventHandler<BatchPolledEventArgs>? OnBatchPolled { add { } remove { } }
        public event EventHandler<string>? OnConnected { add { } remove { } }
        public event EventHandler<string>? OnDisconnected { add { } remove { } }
        public event EventHandler<(string PlcId, string Message)>? OnError { add { } remove { } }
        public event EventHandler<PlcIndustrialConfig>? OnIndustrialConfigChanged { add { } remove { } }

        public void EnsureIndustrialTagsRegistered() { }
        public void LoadConfig(IEnumerable<PlcModel> plcs, IEnumerable<PlcTag> tags) { }
        public void SaveGlobalConfig() { }
        public void LoadGlobalConfig() { }
        public IPlcDriver? GetDriver(string plcId) => null;
        public IPlcDriver? GetDriverByName(string plcName) => null;
        public bool IsPlcConnected(string plcId) => true;
        public PlcTagValue? GetTagValue(string plcId, string tagName) => Cache.Get(plcId, tagName);
        public Task<object?> ReadTagValueAsync(string plcId, string tagOrAddress, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public Task<bool> WriteTagValueAsync(string plcId, string tagName, object value, CancellationToken cancellationToken = default)
        {
            Writes.Add((tagName, value));
            Cache.Set(plcId, tagName, value, TagQuality.Good);
            return Task.FromResult(true);
        }

        public IReadOnlyList<PlcTag> GetAllTagsToPoll() => Tags;
        public void AcquirePollingLock(string sourceId) { }
        public void ReleasePollingLock(string sourceId) { }
        public Task StartPollingAsync() => Task.CompletedTask;
        public Task StopPollingAsync() => Task.CompletedTask;
        public Task ConnectAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AutoConnectStartupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAllAsync() => Task.CompletedTask;
        public void RegisterDynamicTagProvider(string providerId, Func<IEnumerable<PlcTag>> provider) { }
        public void UnregisterDynamicTagProvider(string providerId) { }
        public void RequestScanInterval(string sourceId, int intervalMs) { }
        public void ReleaseScanInterval(string sourceId) { }
        public int GetEffectiveMinScanInterval(int baseScanMs) => baseScanMs;
        public bool EnsureTagRegistered(string? plcId, string? addressOrName, PlcDataType dataType = PlcDataType.Bool, string? description = null, string category = "Trigger") => true;
        public void Dispose() { }
    }
}
