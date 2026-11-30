using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class InspectionLogPersistenceTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("================================================================");
        Console.WriteLine("  INSPECTION LOG PERSISTENCE & VIEWMODEL TESTS (NaN / SPC)");
        Console.WriteLine("================================================================");

        var tests = new (string Name, Func<Task> Run)[]
        {
            ("1. Save & Reload session containing double.NaN / Infinity measurements", Test_SaveAndReload_WithNaNAndInfinityAsync),
            ("2. Periodic flush & StartSession auto-closes previous session without losing parts", Test_PeriodicFlushAndAutoClosePreviousSessionAsync),
            ("3. InspectionLogViewModel loads NaN session & shows MissingPartsNotice for legacy missing file", Test_ViewModel_LoadsPartsAndHandlesLegacyMissingFileAsync),
            ("4. InspectionLogExporter handles NaN/Infinity cleanly in JSON, CSV, and Excel XML", Test_Exporter_WithNaNAndInfinityAsync),
            ("5. Verify existing saved History directory on disk loads cleanly (read-only)", Test_VerifyRealHistoryDirectoryReadOnlyAsync),
        };

        int passed = 0;
        int failed = 0;

        foreach (var (name, run) in tests)
        {
            try
            {
                run().GetAwaiter().GetResult();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {name}");
                Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine("----------------------------------------------------------------");
        Console.WriteLine($"InspectionLogPersistenceTests Summary: {passed}/{tests.Length} PASSED, {failed} FAILED");
        if (failed > 0)
        {
            Environment.ExitCode = 1;
        }
    }

    private static string CreateTempHistoryDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Vision2026_InspectionLogTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }

    private static InspectionResult CreateOkResult(double distVal = 12.345)
    {
        var res = new InspectionResult { Pass = true };
        res.Distances.Add(new DistanceCheckResult("D1", "P1", "P2", distVal, 12.3, 0.5, 0.5, true));
        res.Angles.Add(new AngleResult("A1", "L1", "L2", 90.02, 90.0, 1.0, 1.0, true, true, default, default, default));
        return res;
    }

    private static InspectionResult CreateNgResultWithNaNAndInfinity()
    {
        var res = new InspectionResult { Pass = false };
        res.Distances.Add(new DistanceCheckResult("D1", "P1", "P2", double.NaN, 12.3, 0.5, 0.5, false));
        res.LineToLineDistances.Add(new SegmentDistanceResult("LL1", "L1", "L2", double.PositiveInfinity, 5.0, 0.2, 0.2, false, default, default));
        res.PointToLineDistances.Add(new SegmentDistanceResult("PL1", "P1", "L1", double.NegativeInfinity, 3.0, 0.2, 0.2, false, default, default));
        res.SegmentLineDistances.Add(new SegmentDistanceResult("SL1", "L1", "L2", double.NaN, 4.0, 0.2, 0.2, false, default, default));
        res.Angles.Add(new AngleResult("A1", "L1", "L2", double.NaN, 90.0, 1.0, 1.0, false, false, default, default, default));
        res.Diameters.Add(new DiameterResult("DIA1", "C1", false, double.NaN, 10.0, 0.3, 0.3, false, default, 0.0));
        res.EdgePairs.Add(new EdgePairResult("EP1", "L1", "L2", false, default, default, default, default, double.NaN, 8.0, 0.3, 0.3, false, default, default));
        res.EdgePairDetections.Add(new EdgePairDetectResult("EPD1", false, default, default, default, default, double.NaN, 6.0, 0.3, 0.3, false, default, default, new(), new()));
        res.LinePairDetections.Add(new LinePairDetectionResult("LPD1", false, default, default, default, default, double.NaN, 7.0, 0.3, 0.3, false, default, default));
        return res;
    }

    private static async Task Test_SaveAndReload_WithNaNAndInfinityAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string sessionId;
            using (var svc = new InspectionLogService(tempDir))
            {
                var session = await svc.StartSessionAsync("TestProd_NaN", "test.json", "SUS");
                sessionId = session.Id;

                var cfg = new VisionConfig { PixelsPerMm = 10.0 };
                svc.EnqueueInspectionResult(CreateOkResult(12.31), cfg, 1);
                svc.EnqueueInspectionResult(CreateNgResultWithNaNAndInfinity(), cfg, 2);
                svc.EnqueueInspectionResult(CreateOkResult(12.35), cfg, 3);

                var ended = await svc.EndSessionAsync();
                if (ended == null) throw new Exception("EndSessionAsync returned null.");
                if (ended.TotalParts != 3 || ended.PassParts != 2 || ended.FailParts != 1)
                    throw new Exception($"Unexpected counts: Total={ended.TotalParts}, OK={ended.PassParts}, NG={ended.FailParts}");
            }

            string partsFile = Path.Combine(tempDir, $"parts_{sessionId}.json");
            if (!File.Exists(partsFile))
                throw new Exception($"parts_{sessionId}.json was NOT created on disk!");

            // Reload from a brand new service instance (cold start from disk)
            using (var svc2 = new InspectionLogService(tempDir))
            {
                var sessions = await svc2.GetAllSessionsAsync();
                if (sessions.Count != 1) throw new Exception($"Expected 1 session, got {sessions.Count}");

                var parts = await svc2.GetPartsForSessionAsync(sessionId);
                if (parts.Count != 3) throw new Exception($"Expected 3 reloaded parts, got {parts.Count}");

                var ngPart = parts[1];
                if (ngPart.Pass) throw new Exception("Part #2 should be NG.");
                if (ngPart.Measurements.Count != 9)
                    throw new Exception($"Expected 9 measurements on NG part, got {ngPart.Measurements.Count}");

                var d1 = ngPart.Measurements.First(m => m.ItemName == "D1");
                if (!double.IsNaN(d1.MeasuredValue))
                    throw new Exception($"Expected D1 MeasuredValue=NaN, got {d1.MeasuredValue}");
                if (d1.FormattedValue != "N/A")
                    throw new Exception($"Expected FormattedValue='N/A' for NaN, got '{d1.FormattedValue}'");

                var ll1 = ngPart.Measurements.First(m => m.ItemName == "LL1");
                if (!double.IsPositiveInfinity(ll1.MeasuredValue))
                    throw new Exception($"Expected LL1 PositiveInfinity, got {ll1.MeasuredValue}");

                var pl1 = ngPart.Measurements.First(m => m.ItemName == "PL1");
                if (!double.IsNegativeInfinity(pl1.MeasuredValue))
                    throw new Exception($"Expected PL1 NegativeInfinity, got {pl1.MeasuredValue}");
            }
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    private static async Task Test_PeriodicFlushAndAutoClosePreviousSessionAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string session1Id;
            string session2Id;
            using (var svc = new InspectionLogService(tempDir))
            {
                var s1 = await svc.StartSessionAsync("ProdA", "", "-");
                session1Id = s1.Id;
                svc.EnqueueInspectionResult(CreateOkResult(12.2), new VisionConfig { PixelsPerMm = 10.0 }, 1);
                svc.EnqueueInspectionResult(CreateNgResultWithNaNAndInfinity(), new VisionConfig { PixelsPerMm = 10.0 }, 2);

                // Wait for background worker to process & auto-flush small session (<= 20 parts)
                var deadline = DateTime.UtcNow.AddSeconds(3);
                string s1File = Path.Combine(tempDir, $"parts_{session1Id}.json");
                while (!File.Exists(s1File) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                }

                if (!File.Exists(s1File))
                    throw new Exception("Periodic/idle flush did NOT persist parts file for active session!");

                // Start a second session WITHOUT calling EndSessionAsync on session 1
                await Task.Delay(15); // ensure distinct ms timestamp Id
                var s2 = await svc.StartSessionAsync("ProdB", "", "-");
                session2Id = s2.Id;
                svc.EnqueueInspectionResult(CreateOkResult(12.4), new VisionConfig { PixelsPerMm = 10.0 }, 1);
                await svc.EndSessionAsync();
            }

            using (var svc2 = new InspectionLogService(tempDir))
            {
                var parts1 = await svc2.GetPartsForSessionAsync(session1Id);
                var parts2 = await svc2.GetPartsForSessionAsync(session2Id);
                if (parts1.Count != 2) throw new Exception($"Expected 2 parts for session 1, got {parts1.Count}");
                if (parts2.Count != 1) throw new Exception($"Expected 1 part for session 2, got {parts2.Count}");
            }
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    private static async Task Test_ViewModel_LoadsPartsAndHandlesLegacyMissingFileAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string validSessionId;
            string legacySessionId = "20261119_141807_691";

            using (var svc = new InspectionLogService(tempDir))
            {
                var s = await svc.StartSessionAsync("GoodSession", "", "ALU");
                validSessionId = s.Id;
                var cfg = new VisionConfig { PixelsPerMm = 10.0 };
                svc.EnqueueInspectionResult(CreateOkResult(12.28), cfg, 1);
                svc.EnqueueInspectionResult(CreateOkResult(12.32), cfg, 2);
                svc.EnqueueInspectionResult(CreateNgResultWithNaNAndInfinity(), cfg, 3);
                await svc.EndSessionAsync();
            }

            // Inject a legacy session into sessions_index.json with TotalParts=100 but NO parts_<id>.json file
            string indexPath = Path.Combine(tempDir, "sessions_index.json");
            var existingSessions = System.Text.Json.JsonSerializer.Deserialize<List<InspectionSessionRecord>>(File.ReadAllText(indexPath))!;
            existingSessions.Add(new InspectionSessionRecord
            {
                Id = legacySessionId,
                SessionCode = "SES-LEGACY-MISSING",
                ProductName = "LegacyProduct",
                StartTime = DateTime.Now.AddDays(-1),
                EndTime = DateTime.Now.AddDays(-1).AddMinutes(10),
                TotalParts = 100,
                PassParts = 90,
                FailParts = 10,
                IsRunning = false
            });
            File.WriteAllText(indexPath, System.Text.Json.JsonSerializer.Serialize(existingSessions));

            // Run ViewModel on STA thread (needed for WPF PointCollection / Brush in RenderCharts)
            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    using var svc = new InspectionLogService(tempDir);
                    using var vm = new InspectionLogViewModel(svc);
                    // Wait briefly for ctor's background LoadSessionsAsync to settle
                    Thread.Sleep(150);

                    var validSession = vm.Sessions.First(x => x.Id == validSessionId);
                    if (vm.SelectedSession?.Id != validSession.Id)
                    {
                        vm.SelectedSession = validSession;
                        Thread.Sleep(150);
                    }
                    vm.LoadPartsForSessionAsync(validSession).GetAwaiter().GetResult();

                    if (vm.Parts.Count != 3)
                        throw new Exception($"Expected 3 Parts in ViewModel, got {vm.Parts.Count}");
                    if (vm.SelectedPart == null)
                        throw new Exception("SelectedPart should be auto-selected.");
                    if (vm.Measurements.Count == 0)
                        throw new Exception("Measurements should be populated for SelectedPart.");
                    if (vm.HasMissingPartsNotice)
                        throw new Exception("HasMissingPartsNotice should be false for valid session.");
                    if (vm.SpcResult == null || vm.SpcResult.TotalSamples != 2)
                        throw new Exception($"Expected SPC to analyze 2 valid samples (skipping 1 NaN), got '{vm.SpcResult?.TotalSamples}' (SelectedMeasurement='{vm.SelectedMeasurement}', Avail={vm.AvailableMeasurements.Count}, Status='{vm.StatusMessage}')");

                    // Now switch to legacy session with missing parts file
                    var legacySession = vm.Sessions.First(x => x.Id == legacySessionId);
                    vm.SelectedSession = legacySession;
                    Thread.Sleep(150);
                    vm.LoadPartsForSessionAsync(legacySession).GetAwaiter().GetResult();

                    if (vm.Parts.Count != 0)
                        throw new Exception($"Expected 0 Parts for legacy missing session, got {vm.Parts.Count}");
                    if (vm.SelectedPart != null || vm.Measurements.Count != 0)
                        throw new Exception("SelectedPart and Measurements must be cleared when switching to missing-parts session.");
                    if (!vm.HasMissingPartsNotice || string.IsNullOrWhiteSpace(vm.MissingPartsNotice))
                        throw new Exception("HasMissingPartsNotice must be true with descriptive message for legacy missing session.");
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();

            if (staEx != null) throw staEx;
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    private static async Task Test_Exporter_WithNaNAndInfinityAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string sessionId;
            InspectionSessionRecord session;
            IReadOnlyList<InspectionPartRecord> parts;
            using (var svc = new InspectionLogService(tempDir))
            {
                session = await svc.StartSessionAsync("ExportProd", "", "SUS");
                sessionId = session.Id;
                var cfg = new VisionConfig { PixelsPerMm = 10.0 };
                svc.EnqueueInspectionResult(CreateOkResult(12.30), cfg, 1);
                svc.EnqueueInspectionResult(CreateNgResultWithNaNAndInfinity(), cfg, 2);
                await svc.EndSessionAsync();
                parts = await svc.GetPartsForSessionAsync(sessionId);
            }

            string jsonPath = Path.Combine(tempDir, "out.json");
            string csvPath = Path.Combine(tempDir, "out.csv");
            string xlsPath = Path.Combine(tempDir, "out.xls");

            InspectionLogExporter.ExportToJson(session, parts, null, jsonPath);
            InspectionLogExporter.ExportToCsv(session, parts, csvPath);
            InspectionLogExporter.ExportToExcel(session, parts, null, xlsPath);

            string jsonText = File.ReadAllText(jsonPath);
            if (!jsonText.Contains("\"NaN\""))
                throw new Exception("ExportToJson did not serialize NaN literal.");

            string csvText = File.ReadAllText(csvPath);
            if (!csvText.Contains(",N/A,"))
                throw new Exception("ExportToCsv did not format NaN as N/A.");

            string xlsText = File.ReadAllText(xlsPath);
            if (xlsText.Contains("<Data ss:Type=\"Number\">NaN</Data>") || xlsText.Contains("<Data ss:Type=\"Number\">Infinity</Data>"))
                throw new Exception("ExportToExcel produced invalid numeric NaN/Infinity cell!");
            if (!xlsText.Contains("<Data ss:Type=\"String\">N/A</Data>"))
                throw new Exception("ExportToExcel did not format NaN/Infinity as String N/A cell.");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    private static async Task Test_VerifyRealHistoryDirectoryReadOnlyAsync()
    {
        string realDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VisionInspectionApp", "History");

        if (!Directory.Exists(realDir))
        {
            Console.WriteLine("       (Skipped: no real History directory on this machine)");
            return;
        }

        // Read-only verification on a snapshot of real sessions: never mutates realDir!
        string indexFile = Path.Combine(realDir, "sessions_index.json");
        if (!File.Exists(indexFile)) return;

        var sessions = System.Text.Json.JsonSerializer.Deserialize<List<InspectionSessionRecord>>(
            File.ReadAllText(indexFile)) ?? new();

        int withFile = 0;
        int missingFileWithParts = 0;
        int loadedSuccessfully = 0;

        var opts = new System.Text.Json.JsonSerializerOptions
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        foreach (var s in sessions.Where(x => x.TotalParts > 0))
        {
            string pf = Path.Combine(realDir, $"parts_{s.Id}.json");
            if (!File.Exists(pf))
            {
                missingFileWithParts++;
                continue;
            }

            withFile++;
            var loaded = System.Text.Json.JsonSerializer.Deserialize<List<InspectionPartRecord>>(
                File.ReadAllText(pf), opts);
            if (loaded != null && loaded.Count == s.TotalParts)
            {
                loadedSuccessfully++;
            }
            else
            {
                throw new Exception($"Mismatch loading real session {s.Id}: expected {s.TotalParts}, loaded {loaded?.Count}");
            }
        }

        Console.WriteLine($"       Real History audit: {sessions.Count} sessions, {withFile} valid parts files ({loadedSuccessfully}/{withFile} loaded 100%), {missingFileWithParts} legacy sessions missing parts file.");
        await Task.CompletedTask;
    }
}
