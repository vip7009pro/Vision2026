using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.Tools;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.Tools;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class VisionToolPluginArchitectureTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=================================================================");
        Console.WriteLine("🧩 RUNNING VISION TOOL PLUGIN & DECOMPOSITION ARCHITECTURE TESTS");
        Console.WriteLine("=================================================================");

        Test_01_RegistryCompleteness_EveryVisionConfigDefinitionListIsRegistered();
        Test_02_RegistryLifecycle_CloneRemoveRenamePruneUndo_AllTools();
        Test_03_ExecutorRegistry_PipelineExecution_And_OriginFailShortCircuit();
        Test_04_PropertyPanelRegistry_And_ExtractedToolPanelsLoadCleanly();
        Test_05_RootDirectoryCleanliness_And_GodFilesDecomposed();

        Console.WriteLine("✅ ALL VISION TOOL PLUGIN ARCHITECTURE TESTS PASSED (5/5)!");
        Console.WriteLine("=================================================================\n");
    }

    private static void Test_01_RegistryCompleteness_EveryVisionConfigDefinitionListIsRegistered()
    {
        Console.Write("--- [1/5] VisionToolRegistry covers 100% of VisionConfig tool lists... ");
        var config = new VisionConfig();
        var registry = VisionToolRegistry.Default;
        var registeredCollections = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var desc in registry.All)
        {
            var col = desc.GetCollection(config);
            if (col != null)
            {
                registeredCollections.Add(col);
            }
        }

        // Các danh sách hạ tầng không phải node trên graph
        var nonToolLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(VisionConfig.Plcs),
            nameof(VisionConfig.PlcTags),
            nameof(VisionConfig.Databases)
        };

        var missing = new List<string>();
        foreach (var prop in typeof(VisionConfig).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (nonToolLists.Contains(prop.Name)) continue;
            if (!prop.PropertyType.IsGenericType) continue;
            if (prop.PropertyType.GetGenericTypeDefinition() != typeof(List<>)) continue;

            var value = prop.GetValue(config);
            if (value == null || !registeredCollections.Contains(value))
            {
                missing.Add(prop.Name);
            }
        }

        Assert(missing.Count == 0, $"Unregistered VisionConfig tool lists found: {string.Join(", ", missing)}");
        Assert(registry.All.Count >= 40, $"Expected >= 40 registered tool descriptors, got {registry.All.Count}");
        Console.WriteLine($"PASSED ({registry.All.Count} tools registered)");
    }

    private static void Test_02_RegistryLifecycle_CloneRemoveRenamePruneUndo_AllTools()
    {
        Console.Write("--- [2/5] Registry CRUD (Clone/Rename/Remove/Prune/Snapshot/Alias)... ");
        var reg = VisionToolRegistry.Default;
        var opts = new JsonSerializerOptions();
        var cfg = new VisionConfig();

        // ObjectCounting + typo alias "ObjectCouting"
        cfg.ObjectCountings.Add(new ObjectCountingDefinition { Name = "OC1", NominalCount = 5 });
        Assert(reg.CloneDefinition(cfg, "ObjectCouting", "OC1", "OC2", opts), "Clone ObjectCounting via alias failed");
        Assert(cfg.ObjectCountings.Count == 2, "Expected 2 ObjectCountings after clone");
        Assert(reg.RenameDefinition(cfg, "ObjectCounting", "OC2", "OC2_RENAMED"), "Rename ObjectCounting failed");
        var ocSnap = reg.CaptureSnapshot(cfg, "ObjectCounting", "OC2_RENAMED");
        Assert(ocSnap != null, "CaptureSnapshot ObjectCounting failed");
        Assert(reg.RemoveDefinition(cfg, "ObjectCouting", "OC2_RENAMED"), "Remove ObjectCounting via alias failed");
        Assert(reg.RestoreSnapshot(cfg, "ObjectCounting", ocSnap!, "OC2_RENAMED"), "RestoreSnapshot ObjectCounting failed");
        Assert(cfg.ObjectCountings.Any(x => x.Name == "OC2_RENAMED"), "Restored ObjectCounting missing");

        // PlcBatchRead & PlcBatchWrite (previously missing from GraphOps/Config switches!)
        cfg.PlcBatchReads.Add(new PlcBatchReadDefinition { Name = "PBR1" });
        cfg.PlcBatchWrites.Add(new PlcBatchWriteDefinition { Name = "PBW1" });
        Assert(reg.CloneDefinition(cfg, "PlcBatchRead", "PBR1", "PBR2", opts), "Clone PlcBatchRead failed");
        Assert(reg.CloneDefinition(cfg, "PlcBatchWrite", "PBW1", "PBW2", opts), "Clone PlcBatchWrite failed");
        Assert(reg.RemoveDefinition(cfg, "PlcBatchRead", "PBR1"), "Remove PlcBatchRead failed");
        Assert(reg.RemoveDefinition(cfg, "PlcBatchWrite", "PBW1"), "Remove PlcBatchWrite failed");

        // DBNode (uses RefName instead of Name)
        cfg.DbNodes.Add(new DbNodeDefinition { RefName = "DB1" });
        Assert(reg.CloneDefinition(cfg, "Database", "DB1", "DB2", opts), "Clone DBNode via alias failed");
        Assert(reg.RenameDefinition(cfg, "DBNode", "DB2", "DB2_X"), "Rename DBNode failed");
        Assert(cfg.DbNodes.Any(x => x.RefName == "DB2_X"), "Renamed DBNode missing");
        Assert(reg.RemoveDefinition(cfg, "DBNode", "DB2_X"), "Remove DBNode failed");

        // Origin singleton rename
        cfg.Origin.Name = "OriginOld";
        Assert(reg.RenameDefinition(cfg, "Origin", "OriginOld", "OriginNew"), "Rename Origin failed");
        Assert(cfg.Origin.Name == "OriginNew", "Origin.Name should update");

        // PruneAllOrphans
        cfg.ImageOutputs.Add(new ImageOutputDefinition { Name = "OUT_ORPHAN" });
        cfg.ContourCompares.Add(new ContourCompareDefinition { Name = "CC_KEEP" });
        cfg.TextNodes.Add(new TextNodeDefinition { Name = "TXT_ORPHAN" });
        var validRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CC_KEEP", "OC1" };
        int pruned = reg.PruneAllOrphans(cfg, validRefs);
        Assert(pruned >= 5, $"Expected >= 5 orphans pruned, got {pruned}");
        Assert(cfg.ContourCompares.Count == 1 && cfg.ContourCompares[0].Name == "CC_KEEP", "Kept tool must remain");
        Assert(cfg.ImageOutputs.Count == 0 && cfg.TextNodes.Count == 0 && cfg.PlcBatchReads.Count == 0 && cfg.PlcBatchWrites.Count == 0,
            "All orphans must be pruned");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_ExecutorRegistry_PipelineExecution_And_OriginFailShortCircuit()
    {
        Console.Write("--- [3/5] VisionToolExecutorRegistry & Origin-NG short-circuit... ");
        var execReg = VisionToolExecutorRegistry.Default;
        Assert(execReg.All.Count >= 24, $"Expected >= 24 pipeline executors, got {execReg.All.Count}");
        Assert(execReg.TryGet("BlobDetection", out _), "BlobDetection executor missing");
        Assert(execReg.TryGet("SurfaceCompare", out _), "SurfaceCompare executor missing");
        Assert(execReg.TryGet("ContourCompare", out _), "ContourCompare executor missing");
        Assert(execReg.TryGet("ObjectCounting", out _), "ObjectCounting executor missing");

        var cfg = new VisionConfig();
        cfg.Points.Add(new PointDefinition { Name = "P1", MatchScoreThreshold = 0.8 });
        cfg.Lines.Add(new LineToolDefinition { Name = "L1" });
        cfg.BlobDetections.Add(new BlobDetectionDefinition { Name = "B1" });
        cfg.SurfaceCompares.Add(new SurfaceCompareDefinition { Name = "SC1" });
        cfg.ContourCompares.Add(new ContourCompareDefinition { Name = "CC1" });
        cfg.ObjectCountings.Add(new ObjectCountingDefinition { Name = "OC1", NominalCount = 2 });
        cfg.CodeDetections.Add(new CodeDetectionDefinition { Name = "CD1", ExpectedText = "ABC" });
        cfg.Ocrs.Add(new OcrDefinition { Name = "OCR1", ExpectedText = "123" });
        cfg.Distances.Add(new LineDistance { Name = "D1", PointA = "P1", PointB = "P2" });
        cfg.SegmentLineDistances.Add(new SegmentLineDistance { Name = "SLD1", LineA = "L1", LineB = "L2" });

        var failResult = new InspectionResult();
        execReg.PopulateAllOriginFailed(cfg, failResult);
        Assert(failResult.Points.Count == 1 && !failResult.Points[0].Pass, "Origin-fail must populate failed Point");
        Assert(failResult.Lines.Count == 1 && !failResult.Lines[0].Found, "Origin-fail must populate failed Line");
        Assert(failResult.BlobDetections.Count == 1 && !failResult.BlobDetections[0].Pass, "Origin-fail must populate failed Blob");
        Assert(failResult.SurfaceCompares.Count == 1 && !failResult.SurfaceCompares[0].Pass, "Origin-fail must populate failed SurfaceCompare");
        Assert(failResult.ContourCompares.Count == 1 && !failResult.ContourCompares[0].Pass, "Origin-fail must populate failed ContourCompare");
        Assert(failResult.ObjectCountings.Count == 1 && !failResult.ObjectCountings[0].Pass, "Origin-fail must populate failed ObjectCounting");
        Assert(failResult.CodeDetections.Count == 1 && !failResult.CodeDetections[0].Pass, "Origin-fail must populate failed CodeDetection");
        Assert(failResult.Ocrs.Count == 1 && !failResult.Ocrs[0].Pass, "Origin-fail must populate failed OCR");
        Assert(failResult.Distances.Count == 1 && double.IsNaN(failResult.Distances[0].Value), "Origin-fail must populate NaN Distance");
        Assert(failResult.SegmentLineDistances.Count == 1 && double.IsNaN(failResult.SegmentLineDistances[0].Value), "Origin-fail must populate NaN SLD");

        // Ensure real InspectionService runs cleanly with decomposed VisionEngine files
        var svc = new InspectionService(new ImagePreprocessor(), new PatternMatcher(), new DistanceCalculator(), new LineDetector(), new DefectDetector());
        using var mat = new Mat(100, 100, MatType.CV_8UC3, new Scalar(120, 120, 120));
        var res = svc.Inspect(mat, new VisionConfig());
        Assert(res != null, "InspectionService.Inspect returned null");

        Console.WriteLine($"PASSED ({execReg.All.Count} executors)");
    }

    private static void Test_04_PropertyPanelRegistry_And_ExtractedToolPanelsLoadCleanly()
    {
        Console.Write("--- [4/5] ToolPropertyPanelRegistry & 8 modular XAML UserControls load... ");
        string root = FindRepoRoot();
        var panelReg = ToolPropertyPanelRegistry.Default;
        var distinctTypes = panelReg.DistinctPanelViewTypes;
        Assert(distinctTypes.Count >= 8, $"Expected >= 8 distinct extracted panel UserControls, got {distinctTypes.Count}");

        // Verify ToolEditorView.xaml embeds all 8 UserControls
        var editorDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml"));
        foreach (var t in distinctTypes)
        {
            Assert(editorDoc.Descendants().Any(e => e.Name.LocalName == t.Name),
                $"ToolEditorView.xaml must embed <toolPanels:{t.Name} />");
        }

        // Verify every panel in registry also exists in VisionToolRegistry
        foreach (var p in panelReg.All)
        {
            Assert(VisionToolRegistry.Default.TryGet(p.ToolType, out _),
                $"PropertyPanel '{p.ToolType}' is not registered in VisionToolRegistry.Default");
        }

        // Instantiate all 8 UserControls on STA thread (validates XAML + ToolPanelResources.xaml)
        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                foreach (var t in distinctTypes)
                {
                    var ctrl = Activator.CreateInstance(t);
                    Assert(ctrl is System.Windows.Controls.UserControl, $"{t.Name} must instantiate as UserControl");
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
        Console.WriteLine("PASSED");
    }

    private static void Test_05_RootDirectoryCleanliness_And_GodFilesDecomposed()
    {
        Console.Write("--- [5/5] Root cleanliness & God-Files decomposition checks... ");
        string root = FindRepoRoot();

        // Root must be clean of old scratch files
        string[] forbiddenRootFiles =
        {
            "fix.cs", "original.cs", "ReplaceScript.cs", "temp_class1.cs", "temp_class1_new.cs",
            "TestExtract.cs", "fix_crosshairs.py", "fix_encoding.py", "fix_themes.py",
            "fix_last_run.ps1", "test.png", "test_90.png", "test_large.png"
        };
        foreach (var f in forbiddenRootFiles)
        {
            Assert(!File.Exists(Path.Combine(root, f)), $"Root directory must no longer contain '{f}'");
        }
        Assert(File.Exists(Path.Combine(root, "VisionInspectionApp.slnx")), "VisionInspectionApp.slnx must remain at root");
        Assert(File.Exists(Path.Combine(root, "CONTEXT.md")), "CONTEXT.md must remain at root");
        Assert(File.Exists(Path.Combine(root, "ROADMAP.md")), "ROADMAP.md must remain at root");

        // VisionEngine/Class1.cs must be gone and replaced by focused files
        string veDir = Path.Combine(root, "VisionInspectionApp.VisionEngine");
        Assert(!File.Exists(Path.Combine(veDir, "Class1.cs")), "VisionEngine/Class1.cs must be removed");
        foreach (var f in new[] { "Geometry2D.cs", "LineDetector.cs", "ShapeModelTrainers.cs", "ImagePreprocessor.cs", "PatternMatcher.cs", "CoordinateAndDistance.cs", "DefectDetector.cs" })
        {
            Assert(File.Exists(Path.Combine(veDir, f)), $"VisionEngine/{f} must exist");
        }

        // Check major size reductions on all 4 remaining God-Files
        int engineLines = File.ReadAllLines(Path.Combine(root, "VisionInspectionApp.UI", "ViewModels", "ToolEditorViewModel.Engine.cs")).Length;
        int viewLines = File.ReadAllLines(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml")).Length;
        int vmLines = File.ReadAllLines(Path.Combine(root, "VisionInspectionApp.UI", "ViewModels", "ToolEditorViewModel.cs")).Length;
        int pipeLines = File.ReadAllLines(Path.Combine(root, "VisionInspectionApp.Application", "Services", "InspectionService.Pipeline.cs")).Length;

        Assert(engineLines < 2500, $"ToolEditorViewModel.Engine.cs should be < 2500 lines, got {engineLines}");
        Assert(viewLines < 2600, $"ToolEditorView.xaml should be < 2600 lines, got {viewLines}");
        Assert(vmLines < 3800, $"ToolEditorViewModel.cs should be < 3800 lines, got {vmLines}");
        Assert(pipeLines < 2800, $"InspectionService.Pipeline.cs should be < 2800 lines, got {pipeLines}");

        Console.WriteLine($"PASSED (Engine={engineLines}L, View={viewLines}L, VM={vmLines}L, Pipeline={pipeLines}L)");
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
}
