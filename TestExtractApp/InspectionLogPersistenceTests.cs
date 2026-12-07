using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.OQC;
using VisionInspectionApp.Application.PLC.Services;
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
            ("6. OQC Scan History saves & reloads entries after NaN/Infinity NG scan (no silent data loss)", Test_OqcScanHistory_NaNAndInfinityDoesNotBlockSavingAsync),
            ("7. OQC Scan History supports 200,000 entries with fast O(1) append & head-update dedup", Test_OqcScanHistory_Supports200000EntriesAndFastAppendAsync),
            ("8. OQC Scan History survives truncated NDJSON tail line & recovers from .bak", Test_OqcScanHistory_BackupRecoveryOnCorruptedPrimaryFileAsync),
            ("9. Session PLC timings (PureRun/Idle/StopWithError) persist, stay backward-compatible, and export to JSON/CSV/Excel", Test_SaveReloadAndExport_SessionPlcTimingsAsync),
            ("10. InspectionLogWindow XAML & InspectionLogViewModel display and live-update session PLC timings", Test_ViewModelAndXaml_DisplaysSessionPlcTimingsAsync),
            ("11. ToolEditorViewModel flushes PLC timings into InspectionLogService across Stop and Shift Restart", Test_ToolEditorViewModel_PersistsPlcTimingsIntoInspectionLogAndHandlesShiftRestartAsync),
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
            if (loaded != null && loaded.Count > 0)
            {
                loadedSuccessfully++;
            }
            else
            {
                throw new Exception($"Failed to load real session {s.Id}: expected >0 parts, loaded {loaded?.Count}");
            }
        }

        Console.WriteLine($"       Real History audit: {sessions.Count} sessions, {withFile} valid parts files ({loadedSuccessfully}/{withFile} loaded 100%), {missingFileWithParts} legacy sessions missing parts file.");
        await Task.CompletedTask;
    }

    private static Task Test_OqcScanHistory_NaNAndInfinityDoesNotBlockSavingAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string cfgPath = Path.Combine(tempDir, "oqc_cfg.json");
            string histPath = Path.Combine(tempDir, "oqc_scan_history.json");
            var svc = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);

            var entries = new List<OqcScanHistoryEntry>();

            // 5 PASS scans
            for (int i = 1; i <= 5; i++)
            {
                entries.Insert(0, new OqcScanHistoryEntry
                {
                    Time = DateTime.Now,
                    ScannedCode = $"CODE-OK-{i:D3}",
                    ProductName = "ProdOQC",
                    InspectResult = "PASS (OK)",
                    Success = true,
                    MeasurementDetails = new List<OqcMeasurementDetail>
                    {
                        new() { ToolName = "D1", HasNumericSpec = true, Spec = 10.0, Min = 9.5, Max = 10.5, Result = 10.01, Pass = true }
                    }
                });
                svc.SaveScanHistory(entries);
            }

            // 1 NG scan containing NaN / Infinity (previously broke ALL subsequent saves for the rest of the day!)
            entries.Insert(0, new OqcScanHistoryEntry
            {
                Time = DateTime.Now,
                ScannedCode = "CODE-NG-NAN",
                ProductName = "ProdOQC",
                InspectResult = "NG (LỖI)",
                Success = true,
                MeasurementDetails = new List<OqcMeasurementDetail>
                {
                    new() { ToolName = "D1", HasNumericSpec = true, Spec = 10.0, Min = 9.5, Max = 10.5, Result = double.NaN, Pass = false },
                    new() { ToolName = "L1", HasNumericSpec = true, Spec = 5.0, Min = 4.8, Max = 5.2, Result = double.PositiveInfinity, Pass = false },
                    new() { ToolName = "A1", HasNumericSpec = true, Spec = 90.0, Min = 89.0, Max = 91.0, Result = double.NegativeInfinity, Pass = false }
                }
            });
            svc.SaveScanHistory(entries);

            // 50 more scans throughout the rest of the day
            for (int i = 6; i <= 55; i++)
            {
                entries.Insert(0, new OqcScanHistoryEntry
                {
                    Time = DateTime.Now,
                    ScannedCode = $"CODE-OK-{i:D3}",
                    ProductName = "ProdOQC",
                    InspectResult = "PASS (OK)",
                    Success = true
                });
                svc.SaveScanHistory(entries);
            }

            // Reload from disk using a fresh service instance
            var svc2 = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);
            var loaded = svc2.LoadScanHistory();
            if (loaded.Count != 56)
                throw new Exception($"Expected 56 saved OQC entries, got {loaded.Count}");

            var nanEntry = loaded.FirstOrDefault(e => e.ScannedCode == "CODE-NG-NAN")
                ?? throw new Exception("NG entry with NaN measurement not found after reload!");
            if (!double.IsNaN(nanEntry.MeasurementDetails[0].Result))
                throw new Exception("Expected NaN to round-trip cleanly.");
            if (!double.IsPositiveInfinity(nanEntry.MeasurementDetails[1].Result))
                throw new Exception("Expected +Infinity to round-trip cleanly.");
            if (!double.IsNegativeInfinity(nanEntry.MeasurementDetails[2].Result))
                throw new Exception("Expected -Infinity to round-trip cleanly.");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
        return Task.CompletedTask;
    }

    private static Task Test_OqcScanHistory_Supports200000EntriesAndFastAppendAsync()
    {
        if (OqcScannerService.MaxScanHistoryCount != 200000)
            throw new Exception($"Expected MaxScanHistoryCount == 200000, got {OqcScannerService.MaxScanHistoryCount}");

        string tempDir = CreateTempHistoryDir();
        try
        {
            string cfgPath = Path.Combine(tempDir, "oqc_cfg.json");
            string histPath = Path.Combine(tempDir, "oqc_scan_history.json");
            var svc = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);

            // Tạo 200.005 bản ghi -> phải cắt đúng trần 200.000
            var baseTime = DateTime.Now;
            var entries = new List<OqcScanHistoryEntry>(200005);
            for (int i = 0; i < 200005; i++)
            {
                entries.Add(new OqcScanHistoryEntry
                {
                    Time = baseTime.AddSeconds(-i),
                    ScannedCode = $"LOT-{i:D6}",
                    ProductName = "Prod200K",
                    InspectResult = "PASS (OK)",
                    Success = true
                });
            }

            svc.SaveScanHistory(entries);

            // Giữ đúng 200.000 trong RAM rồi mô phỏng 1 lượt quét mới (chèn đầu + cập nhật trạng thái + cập nhật DB)
            entries.RemoveRange(200000, entries.Count - 200000);
            var newEntry = new OqcScanHistoryEntry
            {
                Time = DateTime.Now,
                ScannedCode = "LOT-NEWEST",
                ProductName = "Prod200K",
                InspectResult = "Đang kiểm tra...",
                Success = true
            };
            entries.Insert(0, newEntry);
            entries.RemoveAt(entries.Count - 1);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            svc.SaveScanHistory(entries); // O(1) append head insert

            newEntry.InspectResult = "PASS (OK)";
            svc.SaveScanHistory(entries); // O(1) append head update

            newEntry.DbLogStatus = "DB: OK";
            svc.SaveScanHistory(entries); // O(1) append head update (DB)
            sw.Stop();

            if (sw.ElapsedMilliseconds > 500)
                throw new Exception($"3x O(1) append at 200,000 records took too long: {sw.ElapsedMilliseconds}ms");

            // Nạp lại từ đĩa bằng instance mới
            var svc2 = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);
            var loaded = svc2.LoadScanHistory();
            if (loaded.Count != 200000)
                throw new Exception($"Expected 200,000 reloaded entries, got {loaded.Count}");
            if (loaded[0].ScannedCode != "LOT-NEWEST" || loaded[0].InspectResult != "PASS (OK)" || loaded[0].DbLogStatus != "DB: OK")
                throw new Exception($"Top entry mismatch after dedup reload: Code={loaded[0].ScannedCode}, Res={loaded[0].InspectResult}, DB={loaded[0].DbLogStatus}");
            if (loaded.Count(e => e.ScannedCode == "LOT-NEWEST") != 1)
                throw new Exception("Head update produced duplicate entries instead of deduplicating by HistoryEntryId!");

            Console.WriteLine($"       200,000-record O(1) 3x append time: {sw.ElapsedMilliseconds} ms (file size: {new FileInfo(histPath).Length / (1024.0 * 1024.0):F1} MB)");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
        return Task.CompletedTask;
    }

    private static Task Test_OqcScanHistory_BackupRecoveryOnCorruptedPrimaryFileAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string cfgPath = Path.Combine(tempDir, "oqc_cfg.json");
            string histPath = Path.Combine(tempDir, "oqc_scan_history.json");
            var svc = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);

            var list1 = new List<OqcScanHistoryEntry>
            {
                new() { ScannedCode = "BAK-001", ProductName = "P1", InspectResult = "PASS (OK)", Success = true },
                new() { ScannedCode = "BAK-002", ProductName = "P1", InspectResult = "PASS (OK)", Success = true },
                new() { ScannedCode = "BAK-003", ProductName = "P1", InspectResult = "PASS (OK)", Success = true }
            };
            svc.SaveScanHistory(list1);

            // 1) Mô phỏng mất điện đúng lúc ghi nối NDJSON (dòng cuối bị cắt ngang) -> phải giữ nguyên 3 bản ghi hợp lệ trước đó
            File.AppendAllText(histPath, "{\"ScannedCode\":\"TRUNCATED_POWER_LOSS");
            var svcMid = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);
            var afterTruncatedLine = svcMid.LoadScanHistory();
            if (afterTruncatedLine.Count != 3)
                throw new Exception($"Expected 3 valid entries when last NDJSON line is truncated, got {afterTruncatedLine.Count}");

            // 2) Kích hoạt full atomic rewrite (xóa 1 dòng -> tạo .bak với 3 dòng), rồi làm hỏng toàn bộ file chính -> phục hồi từ .bak
            list1.RemoveAt(2);
            svc.SaveScanHistory(list1);
            File.WriteAllText(histPath, "[{\"ScannedCode\":\"TOTAL_CORRUPT");

            var svc2 = new OqcScannerService(cfgPath, histPath, disableBackupSync: true);
            var recovered = svc2.LoadScanHistory();
            if (recovered.Count != 3)
                throw new Exception($"Expected automatic recovery of 3 entries from .bak, got {recovered.Count}");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
        return Task.CompletedTask;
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

    private static object? GetField(object target, string fieldName)
    {
        var type = target.GetType();
        FieldInfo? field = null;
        while (type is not null && field is null)
        {
            field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            type = type.BaseType;
        }
        if (field is null) throw new MissingFieldException($"Field '{fieldName}' không tồn tại trên {target.GetType().Name}.");
        return field.GetValue(target);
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

    private static async Task Test_SaveReloadAndExport_SessionPlcTimingsAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            string sessionId;
            InspectionSessionRecord endedSession;
            IReadOnlyList<InspectionPartRecord> parts;

            using (var svc = new InspectionLogService(tempDir))
            {
                var session = await svc.StartSessionAsync("TimingProd", "job.json", "SUS");
                sessionId = session.Id;

                svc.UpdateCurrentSessionPlcTiming(
                    TimeSpan.FromSeconds(125),
                    TimeSpan.FromSeconds(42),
                    TimeSpan.FromSeconds(18));
                svc.EnqueueInspectionResult(CreateOkResult(12.31), new VisionConfig { PixelsPerMm = 10.0 }, 1);

                endedSession = (await svc.EndSessionAsync())!;
                if (endedSession == null) throw new Exception("EndSessionAsync returned null.");
            }

            // Nạp lại từ đĩa bằng service mới
            using (var svc2 = new InspectionLogService(tempDir))
            {
                var reloaded = (await svc2.GetAllSessionsAsync()).First(s => s.Id == sessionId);
                if (Math.Abs(reloaded.PureRunSeconds - 125.0) > 0.01 ||
                    Math.Abs(reloaded.IdleSeconds - 42.0) > 0.01 ||
                    Math.Abs(reloaded.StopWithErrorSeconds - 18.0) > 0.01)
                {
                    throw new Exception($"Reloaded PLC seconds mismatch: Pure={reloaded.PureRunSeconds}, Idle={reloaded.IdleSeconds}, Stop={reloaded.StopWithErrorSeconds}");
                }

                if (reloaded.FormattedPureRunDuration != "00:02:05" ||
                    reloaded.FormattedIdleDuration != "00:00:42" ||
                    reloaded.FormattedStopWithErrorDuration != "00:00:18")
                {
                    throw new Exception($"Formatted PLC durations mismatch: {reloaded.FormattedPureRunDuration} / {reloaded.FormattedIdleDuration} / {reloaded.FormattedStopWithErrorDuration}");
                }

                parts = await svc2.GetPartsForSessionAsync(sessionId);
            }

            // Kiểm chứng tương thích ngược JSON cũ thiếu 3 trường mới
            string legacyJson = """[{"Id":"LEGACY_01","SessionCode":"SES-LEGACY","ProductName":"OldProd","TotalParts":5,"PassParts":5,"FailParts":0,"IsRunning":false}]""";
            var legacyList = System.Text.Json.JsonSerializer.Deserialize<List<InspectionSessionRecord>>(legacyJson)!;
            var legacy = legacyList[0];
            if (legacy.PureRunSeconds != 0 || legacy.IdleSeconds != 0 || legacy.StopWithErrorSeconds != 0 ||
                legacy.FormattedPureRunDuration != "00:00:00" ||
                legacy.FormattedIdleDuration != "00:00:00" ||
                legacy.FormattedStopWithErrorDuration != "00:00:00")
            {
                throw new Exception("Legacy JSON without PLC timing fields must default to 0 / 00:00:00.");
            }

            // Kiểm chứng xuất JSON / CSV / Excel
            string jsonPath = Path.Combine(tempDir, "timing_out.json");
            string csvPath = Path.Combine(tempDir, "timing_out.csv");
            string xlsPath = Path.Combine(tempDir, "timing_out.xls");
            InspectionLogExporter.ExportToJson(endedSession, parts, null, jsonPath);
            InspectionLogExporter.ExportToCsv(endedSession, parts, csvPath);
            InspectionLogExporter.ExportToExcel(endedSession, parts, null, xlsPath);

            string jsonText = File.ReadAllText(jsonPath);
            if (!jsonText.Contains("00:02:05") || !jsonText.Contains("00:00:42") || !jsonText.Contains("00:00:18"))
                throw new Exception("ExportToJson missing formatted PLC timing fields.");

            string csvText = File.ReadAllText(csvPath);
            if (!csvText.Contains("Pure Run Time,00:02:05") ||
                !csvText.Contains("Idle Time,00:00:42") ||
                !csvText.Contains("Stop Time (Error),00:00:18"))
            {
                throw new Exception("ExportToCsv missing Pure Run / Idle / Stop Time rows.");
            }

            string xlsText = File.ReadAllText(xlsPath);
            if (!xlsText.Contains("00:02:05") || !xlsText.Contains("00:00:42") || !xlsText.Contains("00:00:18"))
                throw new Exception("ExportToExcel missing Pure Run / Idle / Stop Time cells.");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    private static async Task Test_ViewModelAndXaml_DisplaysSessionPlcTimingsAsync()
    {
        string root = FindRepoRoot();
        string xamlPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "InspectionLogWindow.xaml");
        string xamlText = File.ReadAllText(xamlPath);
        var doc = XDocument.Parse(xamlText);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        XElement? FindByName(string name) => doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == name);

        if (FindByName("SessionsDataGrid") == null ||
            FindByName("SelectedSessionTimingBar") == null ||
            FindByName("TxtLogSessionDuration") == null ||
            FindByName("TxtLogSessionPureRun") == null ||
            FindByName("TxtLogSessionIdle") == null ||
            FindByName("TxtLogSessionStopTime") == null)
        {
            throw new Exception("InspectionLogWindow.xaml thiếu các phần tử UI hiển thị thời gian PLC của phiên.");
        }

        if (!xamlText.Contains("FormattedPureRunDuration") ||
            !xamlText.Contains("FormattedIdleDuration") ||
            !xamlText.Contains("FormattedStopWithErrorDuration"))
        {
            throw new Exception("InspectionLogWindow.xaml thiếu binding cột PureRun/Idle/StopWithError.");
        }

        string tempDir = CreateTempHistoryDir();
        try
        {
            string closedSessionId;
            using (var seedSvc = new InspectionLogService(tempDir))
            {
                var closed = await seedSvc.StartSessionAsync("ClosedProd", "", "-");
                closedSessionId = closed.Id;
                seedSvc.UpdateCurrentSessionPlcTiming(
                    TimeSpan.FromSeconds(65),
                    TimeSpan.FromSeconds(12),
                    TimeSpan.FromSeconds(5));
                await seedSvc.EndSessionAsync();
            }

            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    using var svc = new InspectionLogService(tempDir);
                    using var vm = new InspectionLogViewModel(svc);
                    Thread.Sleep(150);

                    var closedSession = vm.Sessions.First(s => s.Id == closedSessionId);
                    vm.SelectedSession = closedSession;

                    if (!vm.HasSelectedSession ||
                        vm.SelectedSessionPureRunText != "00:01:05" ||
                        vm.SelectedSessionIdleText != "00:00:12" ||
                        vm.SelectedSessionStopTimeText != "00:00:05")
                    {
                        throw new Exception($"Closed session timing summary mismatch: Pure={vm.SelectedSessionPureRunText}, Idle={vm.SelectedSessionIdleText}, Stop={vm.SelectedSessionStopTimeText}");
                    }

                    // Live-update cho phiên đang chạy
                    Thread.Sleep(25);
                    var liveSession = svc.StartSessionAsync("LiveProd", "", "-").GetAwaiter().GetResult();
                    Thread.Sleep(350);

                    var liveInVm = vm.Sessions.FirstOrDefault(s => s.Id == liveSession.Id);
                    if (liveInVm == null) throw new Exception("Live session was not added to ViewModel.Sessions.");
                    vm.SelectedSession = liveInVm;

                    svc.UpdateCurrentSessionPlcTiming(
                        TimeSpan.FromSeconds(9),
                        TimeSpan.FromSeconds(4),
                        TimeSpan.FromSeconds(2));
                    Thread.Sleep(350);

                    if (vm.SelectedSessionPureRunText != "00:00:09" ||
                        vm.SelectedSessionIdleText != "00:00:04" ||
                        vm.SelectedSessionStopTimeText != "00:00:02")
                    {
                        throw new Exception($"Live-update timing summary mismatch: Pure={vm.SelectedSessionPureRunText}, Idle={vm.SelectedSessionIdleText}, Stop={vm.SelectedSessionStopTimeText}");
                    }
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

    private static async Task Test_ToolEditorViewModel_PersistsPlcTimingsIntoInspectionLogAndHandlesShiftRestartAsync()
    {
        string tempDir = CreateTempHistoryDir();
        try
        {
            long fakeTicks = 0;
            var fakeTimer = new PlcContinuousSessionTimer(() => fakeTicks, TimeSpan.TicksPerSecond);

            using (var logSvc = new InspectionLogService(tempDir))
            {
                var vm = new ToolEditorViewModel();
                InjectField(vm, "_inspectionLogService", logSvc);
                vm.SetPlcSessionTimerForTest(fakeTimer);

                var sw = (System.Diagnostics.Stopwatch)GetField(vm, "_continuousStopwatch")!;
                sw.Restart();
                InjectField(vm, "_isRunningFolderFlow", true);
                InvokeMethod(vm, "StartPlcSessionTiming");
                InvokeMethod(vm, "EnsureInspectionLogSession");

                // Phiên 1: RUN 15s -> IDLE 4s -> STOP không lỗi 10s -> STOP+ERROR 6s
                vm.IsPlcRunActive = true;
                fakeTicks += TimeSpan.FromSeconds(15).Ticks;
                InvokeMethod(vm, "UpdateContinuousStats");

                vm.IsPlcRunActive = false;
                vm.IsPlcIdleActive = true;
                fakeTicks += TimeSpan.FromSeconds(4).Ticks;
                InvokeMethod(vm, "UpdateContinuousStats");

                vm.IsPlcIdleActive = false;
                vm.IsPlcStopActive = true;
                vm.IsPlcErrorActive = false;
                fakeTicks += TimeSpan.FromSeconds(10).Ticks;
                InvokeMethod(vm, "UpdateContinuousStats");

                vm.IsPlcStopActive = true;
                vm.IsPlcErrorActive = true;
                fakeTicks += TimeSpan.FromSeconds(6).Ticks;
                InvokeMethod(vm, "UpdateContinuousStats");

                // Chốt phiên 1 và mở phiên 2 giữa ca chạy (Reset Phiên)
                await Task.Delay(25);
                await vm.RestartInspectionLogSessionAsync();

                // Phiên 2: RUN 8s
                vm.IsPlcStopActive = false;
                vm.IsPlcErrorActive = false;
                vm.IsPlcRunActive = true;
                fakeTicks += TimeSpan.FromSeconds(8).Ticks;
                InvokeMethod(vm, "UpdateContinuousStats");

                // Dừng chạy liên tục -> flush & đóng phiên 2
                InvokeMethod(vm, "StopContinuousFlow");
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (logSvc.CurrentSession != null && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20);
                }
                if (logSvc.CurrentSession != null)
                {
                    await logSvc.EndSessionAsync();
                }
            }

            // Nạp lại từ đĩa kiểm chứng cả 2 phiên
            using (var verifySvc = new InspectionLogService(tempDir))
            {
                var sessions = (await verifySvc.GetAllSessionsAsync())
                    .OrderBy(s => s.StartTime)
                    .ToList();
                if (sessions.Count != 2)
                    throw new Exception($"Expected 2 persisted sessions, got {sessions.Count}");

                var s1 = sessions[0];
                var s2 = sessions[1];

                if (Math.Abs(s1.PureRunSeconds - 15.0) > 0.01 ||
                    Math.Abs(s1.IdleSeconds - 4.0) > 0.01 ||
                    Math.Abs(s1.StopWithErrorSeconds - 6.0) > 0.01)
                {
                    throw new Exception($"Session 1 timing mismatch: Pure={s1.PureRunSeconds}, Idle={s1.IdleSeconds}, Stop={s1.StopWithErrorSeconds}");
                }

                if (Math.Abs(s2.PureRunSeconds - 8.0) > 0.01 ||
                    Math.Abs(s2.IdleSeconds - 0.0) > 0.01 ||
                    Math.Abs(s2.StopWithErrorSeconds - 0.0) > 0.01)
                {
                    throw new Exception($"Session 2 timing mismatch (must not include Session 1): Pure={s2.PureRunSeconds}, Idle={s2.IdleSeconds}, Stop={s2.StopWithErrorSeconds}");
                }
            }
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
