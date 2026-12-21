using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class DiskSpaceGuardAndSessionImageFolderTests
{
    private sealed class FakeDriveSpaceProbe : IDriveSpaceProbe
    {
        private readonly Dictionary<string, (long FreeBytes, long TotalBytes)> _drives = new(StringComparer.OrdinalIgnoreCase);

        public void SetDrive(string driveRoot, double freeGb, double totalGb)
        {
            const double gb = 1024.0 * 1024.0 * 1024.0;
            _drives[driveRoot] = ((long)(freeGb * gb), (long)(totalGb * gb));
        }

        public bool TryGetDriveInfo(string driveRoot, out long availableFreeBytes, out long totalSizeBytes)
        {
            if (_drives.TryGetValue(driveRoot, out var entry))
            {
                availableFreeBytes = entry.FreeBytes;
                totalSizeBytes = entry.TotalBytes;
                return true;
            }
            availableFreeBytes = 0;
            totalSizeBytes = 0;
            return false;
        }
    }

    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("💾 RUNNING DISK SPACE GUARD & SESSION IMAGE FOLDER TESTS");
        Console.WriteLine("=========================================================");

        Test_01_DiskSpaceGuard_Thresholds_Ok_Warning_Critical();
        Test_02_DiskSpaceGuard_MultiDrive_Deduplication_And_UncSafety();
        Test_03_ImageOutputPathHelper_ProductDateSession_And_Sanitize();
        Test_04_ImageOutputPipeline_SavesToProductDateSession_And_RecordsInSpcSession().GetAwaiter().GetResult();
        Test_05_InspectionLogViewModel_OpenSessionImageFolder_ExactAndFallback();
        Test_06_MainWindow_ToolEditor_InspectionLog_XamlAndAlertDismissLogic();

        Console.WriteLine("✅ ALL DISK SPACE GUARD & SESSION IMAGE FOLDER TESTS PASSED (6/6)!");
        Console.WriteLine("=========================================================\n");
    }

    private static void Test_01_DiskSpaceGuard_Thresholds_Ok_Warning_Critical()
    {
        Console.Write("--- [1/6] Thresholds Ok / Warning / Critical / Disabled... ");
        var probe = new FakeDriveSpaceProbe();
        var svc = new DiskSpaceGuardService(probe);
        var settings = new DiskSpaceGuardSettings
        {
            IsEnabled = true,
            WarningFreePercent = 15.0,
            WarningFreeGb = 10.0,
            CriticalFreePercent = 5.0,
            CriticalFreeGb = 3.0
        };

        // OK: 80/200 GB (40%)
        probe.SetDrive(@"D:\", 80.0, 200.0);
        var snapOk = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapOk.WorstLevel == DiskSpaceStatusLevel.Ok, $"Expected Ok, got {snapOk.WorstLevel}");
        Assert(!snapOk.IsAlertActive, "IsAlertActive must be false when Ok");
        Assert(string.IsNullOrEmpty(snapOk.AlertMessage), "AlertMessage must be empty when Ok");
        Assert(snapOk.CompactBadgeText.Contains("D:") && snapOk.CompactBadgeText.Contains("80.0"), $"Unexpected badge: {snapOk.CompactBadgeText}");

        // Warning by %: 25/200 GB (12.5% <= 15%, even though 25 GB > 10 GB)
        probe.SetDrive(@"D:\", 25.0, 200.0);
        var snapWarnPct = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapWarnPct.WorstLevel == DiskSpaceStatusLevel.Warning, $"Expected Warning by %, got {snapWarnPct.WorstLevel}");
        Assert(snapWarnPct.IsAlertActive, "Warning must set IsAlertActive=true");
        Assert(snapWarnPct.AlertMessage.Contains("D:"), "AlertMessage must mention drive D:");

        // Warning by GB: 8/30 GB (26.7% > 15%, but 8 GB <= 10 GB)
        probe.SetDrive(@"D:\", 8.0, 30.0);
        var snapWarnGb = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapWarnGb.WorstLevel == DiskSpaceStatusLevel.Warning, $"Expected Warning by GB, got {snapWarnGb.WorstLevel}");

        // Critical by %: 8/200 GB (4.0% <= 5%)
        probe.SetDrive(@"D:\", 8.0, 200.0);
        var snapCritPct = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapCritPct.WorstLevel == DiskSpaceStatusLevel.Critical, $"Expected Critical by %, got {snapCritPct.WorstLevel}");
        Assert(snapCritPct.IsAlertActive, "Critical must set IsAlertActive=true");
        Assert(snapCritPct.AlertMessage.Contains("NGHIÊM TRỌNG"), "Critical alert message must highlight severity");

        // Critical by GB: 2/20 GB (10% > 5%, but 2 GB <= 3 GB)
        probe.SetDrive(@"D:\", 2.0, 20.0);
        var snapCritGb = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapCritGb.WorstLevel == DiskSpaceStatusLevel.Critical, $"Expected Critical by GB, got {snapCritGb.WorstLevel}");

        // Disabled: must report Ok (no alert banner) even when critically low
        settings.IsEnabled = false;
        var snapDisabled = svc.EvaluatePaths(new[] { @"D:\VisionOutput" }, settings);
        Assert(snapDisabled.WorstLevel == DiskSpaceStatusLevel.Ok, $"Expected Ok when disabled, got {snapDisabled.WorstLevel}");
        Assert(!snapDisabled.IsAlertActive, "IsAlertActive must be false when disabled");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_DiskSpaceGuard_MultiDrive_Deduplication_And_UncSafety()
    {
        Console.Write("--- [2/6] Multi-drive dedup, worst-drive selection & UNC safety... ");
        var probe = new FakeDriveSpaceProbe();
        probe.SetDrive(@"C:\", 120.0, 250.0); // OK
        probe.SetDrive(@"D:\", 4.0, 500.0);   // Critical (0.8%)

        var svc = new DiskSpaceGuardService(probe);
        var snap = svc.EvaluatePaths(new[]
        {
            @"C:\VisionOutput\Job1",
            @"C:\VisionOutput\Job2", // duplicate C:
            @"\\server\share\images", // UNC ignored safely
            "",
            @"D:\NG_Images\{ProductName}\{YYYY}" // placeholder stripped safely
        });

        Assert(snap.Drives.Count == 2, $"Expected 2 unique local drives (C, D), got {snap.Drives.Count}");
        Assert(snap.WorstLevel == DiskSpaceStatusLevel.Critical, $"Expected Critical from D:, got {snap.WorstLevel}");
        Assert(snap.PrimaryDrive != null && snap.PrimaryDrive.DriveRoot.Equals(@"D:\", StringComparison.OrdinalIgnoreCase),
            $"PrimaryDrive should be D:\\, got {snap.PrimaryDrive?.DriveRoot}");
        Assert(snap.PrimaryDrive!.MonitoredPath.Equals(@"D:\NG_Images", StringComparison.OrdinalIgnoreCase),
            $"Placeholder should be trimmed cleanly, got {snap.PrimaryDrive.MonitoredPath}");

        Console.WriteLine("PASSED");
    }

    private static void Test_03_ImageOutputPathHelper_ProductDateSession_And_Sanitize()
    {
        Console.Write("--- [3/6] ImageOutputPathHelper sanitize & midnight session date stability... ");
        string cleaned = ImageOutputPathHelper.SanitizePathSegment("  PCB A/B:C*D?\"<>|... ", "Fallback");
        Assert(cleaned == "PCB_A_B_C_D", $"Expected 'PCB_A_B_C_D', got '{cleaned}'");

        string fallback = ImageOutputPathHelper.SanitizePathSegment("///...", "DefaultProduct");
        Assert(fallback == "DefaultProduct", $"Expected fallback 'DefaultProduct', got '{fallback}'");

        var io = new ImageOutputDefinition
        {
            Name = "IMG_OUT1",
            SaveFolderPath = @"D:\VisionOutput",
            OrganizeByProductDateSession = true
        };
        var cfg = new VisionConfig { ProductName = "Board X/1", ProductCode = "BX1" };
        var sessionStart = new DateTime(2026, 12, 20, 23, 55, 00);
        var afterMidnight = new DateTime(2026, 12, 21, 00, 05, 00);
        var ctx = new ImageOutputSessionContext("SES-20261220-235500", sessionStart, cfg.ProductName);

        string resolved = ImageOutputPathHelper.ResolveOutputDirectory(io, cfg, ctx, afterMidnight);
        string expected = Path.Combine(@"D:\VisionOutput", "Board_X_1", "2026-12-20", "SES-20261220-235500");
        Assert(string.Equals(resolved, expected, StringComparison.OrdinalIgnoreCase),
            $"Expected '{expected}', got '{resolved}'");

        // Khi tắt tùy chọn chia thư mục -> trả về SaveFolderPath gốc
        io.OrganizeByProductDateSession = false;
        string flat = ImageOutputPathHelper.ResolveOutputDirectory(io, cfg, ctx, afterMidnight);
        Assert(string.Equals(flat, @"D:\VisionOutput", StringComparison.OrdinalIgnoreCase),
            $"Expected flat path 'D:\\VisionOutput', got '{flat}'");

        Console.WriteLine("PASSED");
    }

    private static async Task Test_04_ImageOutputPipeline_SavesToProductDateSession_And_RecordsInSpcSession()
    {
        Console.Write("--- [4/6] Pipeline saves under Product/Date/Session & SPC records folder... ");
        string tempRoot = Path.Combine(Path.GetTempPath(), $"VisionDiskGuard_{Guid.NewGuid():N}");
        string historyDir = Path.Combine(tempRoot, "History");
        string outputRoot = Path.Combine(tempRoot, "VisionOutput");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using var logSvc = new InspectionLogService(historyDir);
            var session = await logSvc.StartSessionAsync("PCB_A10", "", "FR4");
            var sessionCtx = new ImageOutputSessionContext(session.SessionCode, session.StartTime, session.ProductName);

            var cfg = new VisionConfig
            {
                ProductName = "PCB_A10",
                ProductCode = "A10",
                ImageOutputs = new List<ImageOutputDefinition>
                {
                    new ImageOutputDefinition
                    {
                        Name = "IMG_OUT1",
                        SaveFolderPath = outputRoot,
                        FileNameFormat = "test_ng_01",
                        Format = ImageOutputFormat.PNG,
                        EnableOutput = true,
                        IncludeOverlay = false,
                        ShowResultTable = false,
                        SaveCondition = ImageOutputCondition.Always,
                        OrganizeByProductDateSession = true
                    }
                }
            };

            var svc = new InspectionService(
                new ImagePreprocessor(),
                new PatternMatcher(),
                new DistanceCalculator(),
                new LineDetector(),
                new DefectDetector());

            using var src = new Mat(80, 80, MatType.CV_8UC3, new Scalar(40, 80, 120));
            var options = new InspectionExecutionOptions { SessionContext = sessionCtx };
            var result = svc.Inspect(src, cfg, dbManagerOverride: null, options: options);
            Assert(result.ImageOutputs.Count == 1 && result.ImageOutputs[0].Saved, "ImageOutput should enqueue");

            string expectedFolder = Path.Combine(outputRoot, "PCB_A10", session.StartTime.ToString("yyyy-MM-dd"), session.SessionCode);
            string savedPath = result.ImageOutputs[0].SavedFilePath;
            Assert(string.Equals(Path.GetDirectoryName(savedPath), expectedFolder, StringComparison.OrdinalIgnoreCase),
                $"Expected saved folder '{expectedFolder}', got '{Path.GetDirectoryName(savedPath)}'");

            await AsyncImageSaver.Instance.FlushAsync(5000);
            for (int i = 0; i < 30 && !File.Exists(savedPath); i++)
            {
                await Task.Delay(50);
            }
            Assert(File.Exists(savedPath), $"Saved image file must exist at '{savedPath}'");

            logSvc.EnqueueInspectionResult(result, cfg, 1);
            await logSvc.EndSessionAsync();

            // Reload from disk to verify persistence in sessions_index.json
            using var logSvcReload = new InspectionLogService(historyDir);
            var sessions = await logSvcReload.GetAllSessionsAsync();
            var reloaded = sessions.FirstOrDefault(s => s.Id == session.Id);
            Assert(reloaded != null, "Reloaded session must exist");
            Assert(string.Equals(reloaded!.ImageOutputFolderPath, expectedFolder, StringComparison.OrdinalIgnoreCase),
                $"Reloaded ImageOutputFolderPath mismatch: '{reloaded.ImageOutputFolderPath}'");
            Assert(reloaded.ImageOutputFolders.Any(f => string.Equals(f, expectedFolder, StringComparison.OrdinalIgnoreCase)),
                "Reloaded ImageOutputFolders must contain expected folder");

            // Backward compatibility: legacy JSON without ImageOutputFolderPath/ImageOutputFolders
            var legacy = JsonSerializer.Deserialize<InspectionSessionRecord>("{\"Id\":\"legacy1\",\"SessionCode\":\"SES-OLD\",\"ProductName\":\"OldProd\"}");
            Assert(legacy != null && legacy.ImageOutputFolderPath == "" && legacy.ImageOutputFolders.Count == 0,
                "Legacy JSON session must deserialize with safe empty defaults");

            Console.WriteLine("PASSED");
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static void Test_05_InspectionLogViewModel_OpenSessionImageFolder_ExactAndFallback()
    {
        Console.Write("--- [5/6] InspectionLogViewModel open session folder (exact + fallback)... ");
        string tempRoot = Path.Combine(Path.GetTempPath(), $"VisionOpenFolder_{Guid.NewGuid():N}");
        string historyDir = Path.Combine(tempRoot, "History");
        string productDir = Path.Combine(tempRoot, "VisionOutput", "ProdX");
        string dateDir = Path.Combine(productDir, "2026-12-21");
        string exactSessionDir = Path.Combine(dateDir, "SES-EXACT");
        string missingSessionDir = Path.Combine(dateDir, "SES-EMPTY");
        Directory.CreateDirectory(exactSessionDir);

        try
        {
            Exception? staEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    using var logSvc = new InspectionLogService(historyDir);
                    using var vm = new InspectionLogViewModel(logSvc);

                    var openedPaths = new List<string>();
                    string? promptExpected = null;
                    string? promptParent = null;

                    vm.OpenFolderAction = p => openedPaths.Add(p);
                    vm.ConfirmOpenParentFolderAction = (exp, parent) =>
                    {
                        promptExpected = exp;
                        promptParent = parent;
                        return true;
                    };

                    var exactSession = new InspectionSessionRecord
                    {
                        Id = "s1",
                        SessionCode = "SES-EXACT",
                        ProductName = "ProdX",
                        StartTime = new DateTime(2026, 12, 21, 8, 0, 0),
                        ImageOutputFolderPath = exactSessionDir,
                        ImageOutputFolders = new List<string> { exactSessionDir }
                    };

                    vm.OpenSessionImageFolderCommand.Execute(exactSession);
                    Assert(openedPaths.Count == 1 && string.Equals(openedPaths[0], exactSessionDir, StringComparison.OrdinalIgnoreCase),
                        $"Expected exact folder opened, got: {string.Join(", ", openedPaths)}");
                    Assert(promptExpected == null, "Should not prompt for parent when exact session folder exists");

                    // Fallback to parent date folder when session has no saved NG images yet
                    var emptySession = new InspectionSessionRecord
                    {
                        Id = "s2",
                        SessionCode = "SES-EMPTY",
                        ProductName = "ProdX",
                        StartTime = new DateTime(2026, 12, 21, 9, 0, 0),
                        ImageOutputFolderPath = missingSessionDir,
                        ImageOutputFolders = new List<string> { missingSessionDir }
                    };

                    vm.SelectedSession = emptySession;
                    vm.OpenSelectedSessionImageFolderCommand.Execute(null);
                    Assert(string.Equals(promptExpected, missingSessionDir, StringComparison.OrdinalIgnoreCase),
                        $"Expected prompt expectedPath '{missingSessionDir}', got '{promptExpected}'");
                    Assert(string.Equals(promptParent, dateDir, StringComparison.OrdinalIgnoreCase),
                        $"Expected prompt parentPath '{dateDir}', got '{promptParent}'");
                    Assert(openedPaths.Count == 2 && string.Equals(openedPaths[1], dateDir, StringComparison.OrdinalIgnoreCase),
                        "Confirmed fallback must open parent date directory");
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
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static void Test_06_MainWindow_ToolEditor_InspectionLog_XamlAndAlertDismissLogic()
    {
        Console.Write("--- [6/6] XAML checks (MainWindow/ToolEditor/InspectionLog) & alert dismiss escalation... ");
        string root = FindRepoRoot();

        // MainWindow.xaml: DiskSpaceAlertBanner Grid.Row="1", TabControl Grid.Row="2", StatusBar Grid.Row="3"
        var mainDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "MainWindow.xaml"));
        var banner = FindByName(mainDoc, "DiskSpaceAlertBanner");
        var tabs = FindByName(mainDoc, "MainNavigationTabControl");
        Assert(banner != null, "MainWindow.xaml must contain DiskSpaceAlertBanner");
        Assert((string?)banner!.Attribute("Grid.Row") == "1", "DiskSpaceAlertBanner must be Grid.Row=1");
        Assert(tabs != null && (string?)tabs.Attribute("Grid.Row") == "2", "MainNavigationTabControl must be Grid.Row=2");
        Assert(FindByName(mainDoc, "BtnOpenDiskAlertFolder") != null, "MainWindow must contain BtnOpenDiskAlertFolder");
        Assert(FindByName(mainDoc, "BtnDismissDiskAlert") != null, "MainWindow must contain BtnDismissDiskAlert");

        // ToolEditorView.xaml: DiskSpaceStatusBadge, TxtDiskSpaceStatus, embeds ImageSourceAndOutputPanel
        var editorDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml"));
        Assert(FindByName(editorDoc, "DiskSpaceStatusBadge") != null, "ToolEditorView.xaml must contain DiskSpaceStatusBadge");
        Assert(FindByName(editorDoc, "TxtDiskSpaceStatus") != null, "ToolEditorView.xaml must contain TxtDiskSpaceStatus");
        var imgOutPanelDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolPanels", "ImageSourceAndOutputPanel.xaml"));
        Assert(FindByName(imgOutPanelDoc, "ChkImageOutputOrganizeBySession") != null, "ImageSourceAndOutputPanel.xaml must contain ChkImageOutputOrganizeBySession");

        // InspectionLogWindow.xaml: BtnOpenSelectedSessionImages & BtnOpenRowImageFolder
        var logDoc = XDocument.Load(Path.Combine(root, "VisionInspectionApp.UI", "Views", "InspectionLogWindow.xaml"));
        Assert(FindByName(logDoc, "BtnOpenSelectedSessionImages") != null, "InspectionLogWindow.xaml must contain BtnOpenSelectedSessionImages");
        Assert(FindByName(logDoc, "BtnOpenRowImageFolder") != null, "InspectionLogWindow.xaml must contain BtnOpenRowImageFolder");

        // Verify MainWindowViewModel dismiss + Critical re-escalation logic
        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                var te = new ToolEditorViewModel();
                var probe = new FakeDriveSpaceProbe();
                var mainVm = new MainWindowViewModel(te, null!, null!, null!, null!, null!);

                var warnSnap = new DiskSpaceGuardSnapshot(
                    DateTime.Now, DiskSpaceStatusLevel.Warning,
                    new DiskDriveStatus(@"D:\", @"D:\VisionOutput", 10, 100, 10, 100, 10, DiskSpaceStatusLevel.Warning, "warn"),
                    Array.Empty<DiskDriveStatus>(), "warning msg", "D: 10.0 GB (!)", "tip");
                mainVm.ApplyDiskSpaceGuardBanner(warnSnap);
                Assert(mainVm.IsDiskSpaceAlertVisible && mainVm.DiskSpaceAlertSeverity == "Warning", "Warning banner must show");

                // Simulate user dismissing Warning via command when ToolEditor level is Warning
                var field = typeof(ToolEditorViewModel).GetField("_diskSpaceLevel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                field?.SetValue(te, DiskSpaceStatusLevel.Warning);
                mainVm.DismissDiskAlertCommand.Execute(null);
                Assert(!mainVm.IsDiskSpaceAlertVisible, "Dismissing Warning should hide banner");

                // Re-applying Warning stays dismissed
                mainVm.ApplyDiskSpaceGuardBanner(warnSnap);
                Assert(!mainVm.IsDiskSpaceAlertVisible, "Repeated Warning should stay dismissed");

                // Escalating to Critical MUST re-open the banner immediately
                var critSnap = warnSnap with { WorstLevel = DiskSpaceStatusLevel.Critical, AlertMessage = "critical msg" };
                mainVm.ApplyDiskSpaceGuardBanner(critSnap);
                Assert(mainVm.IsDiskSpaceAlertVisible && mainVm.DiskSpaceAlertSeverity == "Critical",
                    "Escalating from Warning to Critical must re-open banner");

                // Returning to Ok clears alert and resets dismiss memory
                var okSnap = warnSnap with { WorstLevel = DiskSpaceStatusLevel.Ok, AlertMessage = "" };
                mainVm.ApplyDiskSpaceGuardBanner(okSnap);
                Assert(!mainVm.IsDiskSpaceAlertVisible, "Ok snapshot must hide banner");
                mainVm.ApplyDiskSpaceGuardBanner(warnSnap);
                Assert(mainVm.IsDiskSpaceAlertVisible, "After Ok recovery, new Warning must show again");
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

    private static XElement? FindByName(XDocument doc, string name)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return doc.Descendants().FirstOrDefault(e => string.Equals((string?)e.Attribute(x + "Name"), name, StringComparison.Ordinal));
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

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }
}
