using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;

namespace TestExtractApp;

/// <summary>
/// Kiểm thử tự động cho bộ điều khiển đèn VILIGHT VIL-SZ Series, chọn controller đa giao thức
/// và tương thích ngược với chương trình / Job cũ (Task 478).
/// </summary>
public static class VilSzLightingControllerTests
{
    private static int _passed;
    private static int _failed;

    public static void RunAllTests()
    {
        _passed = 0;
        _failed = 0;

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n══════════════════════════════════════════════════════════");
        Console.WriteLine("   💡 VILIGHT VIL-SZ & MULTI-CONTROLLER — UNIT TESTS");
        Console.WriteLine("══════════════════════════════════════════════════════════\n");
        Console.ResetColor();

        Test_01_VilSzProtocol_BuildCommandsAndValidation();
        Test_02_VilSzProtocol_ExtractAndParseResponses();
        Test_03_Service_VilSz_SingleChannelAndPartialReadMergeAsync().GetAwaiter().GetResult();
        Test_04_Service_VilSz_ReadAllAndFallbackAsync().GetAwaiter().GetResult();
        Test_05_Service_VilSz_Legacy8ChJobBatchAndFallbackAsync().GetAwaiter().GetResult();
        Test_06_Service_VilSz_UnsupportedAndTurnOffAllAsync().GetAwaiter().GetResult();
        Test_07_ServerClient_BridgeToVilSzHardwareAsync().GetAwaiter().GetResult();
        Test_08_PatternService_VilSzExecutionAsync().GetAwaiter().GetResult();
        Test_09_BackwardCompatibility_JsonAndViewModelPersistence();
        Test_10_XamlSelectorControlsAndBindings();

        Console.ForegroundColor = _failed == 0 ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"\n  RESULTS: {_passed} passed, {_failed} failed (Total: {_passed + _failed})\n");
        Console.ResetColor();

        if (_failed > 0)
            throw new Exception($"VilSzLightingControllerTests: {_failed} FAILED");
    }

    private static void Test_01_VilSzProtocol_BuildCommandsAndValidation()
    {
        Assert("BuildSetChannel CH1=100 ON", VilSzLightingProtocol.BuildSetChannel(0, 100, true), "SW1100HE");
        Assert("BuildSetChannel CH2=5 OFF zero-padded", VilSzLightingProtocol.BuildSetChannel(1, 5, false), "SW2005LE");
        Assert("BuildSetChannel CH4=255 ON", VilSzLightingProtocol.BuildSetChannel(3, 255, true), "SW4255HE");

        var batch = VilSzLightingProtocol.BuildSetChannelsBatch(new[]
        {
            (0, 80, true),
            (1, 120, false)
        });
        Assert("BuildSetChannelsBatch CH1=80 ON, CH2=120 OFF", batch, "SW1080H2120LE");

        Assert("BuildReadChannel CH1", VilSzLightingProtocol.BuildReadChannel(0), "SR1E");
        Assert("BuildReadChannel CH4", VilSzLightingProtocol.BuildReadChannel(3), "SR4E");
        Assert("BuildReadAll", VilSzLightingProtocol.BuildReadAll(), "SRAE");

        AssertThrows<ArgumentOutOfRangeException>("Channel -1 throws", () => VilSzLightingProtocol.BuildSetChannel(-1, 100, true));
        AssertThrows<ArgumentOutOfRangeException>("Channel 4 throws", () => VilSzLightingProtocol.BuildSetChannel(4, 100, true));
        AssertThrows<ArgumentOutOfRangeException>("Brightness -1 throws", () => VilSzLightingProtocol.BuildSetChannel(0, -1, true));
        AssertThrows<ArgumentOutOfRangeException>("Brightness 256 throws", () => VilSzLightingProtocol.BuildSetChannel(0, 256, true));
    }

    private static void Test_02_VilSzProtocol_ExtractAndParseResponses()
    {
        // Incomplete buffers must return null so Serial/TCP keeps reading
        Assert("Extract partial 'RI' returns null", VilSzLightingProtocol.TryExtractResponse("RI"), null);
        Assert("Extract partial 'SR1080H2' returns null", VilSzLightingProtocol.TryExtractResponse("SR1080H2"), null);
        Assert("Extract echoed 'SRAE' alone returns null", VilSzLightingProtocol.TryExtractResponse("SRAE"), null);

        var okRes = VilSzLightingProtocol.ParseResponse("SW1100HE\r\nRIGHT\r\n");
        Assert("Parse echoed RIGHT IsSuccess", okRes.IsSuccess, true);

        var wrongRes = VilSzLightingProtocol.ParseResponse("WRONG\r\n");
        Assert("Parse WRONG IsSuccess=false", wrongRes.IsSuccess, false);
        Assert("Parse WRONG ErrorCode", wrongRes.ErrorCode, "WRONG");

        var ch2Res = VilSzLightingProtocol.ParseResponse("SR2120LE");
        Assert("Parse SR2120LE IsSuccess", ch2Res.IsSuccess, true);
        Assert("Parse SR2120LE CH2 Brightness", ch2Res.Data?.Channels[1].Brightness, 120);
        Assert("Parse SR2120LE CH2 IsEnabled", ch2Res.Data?.Channels[1].IsEnabled, false);
        Assert("Parse SR2120LE UpdatedChannels count", ch2Res.UpdatedChannels?.Count, 1);
        Assert("Parse SR2120LE UpdatedChannels contains 1", ch2Res.UpdatedChannels?.Contains(1), true);

        var allRes = VilSzLightingProtocol.ParseResponse("SRAE\r\nSR1080H2120L3005H4255LE");
        Assert("Parse 4-channel SRAE echo IsSuccess", allRes.IsSuccess, true);
        Assert("CH1=80 ON", allRes.Data?.Channels[0].Brightness, 80);
        Assert("CH1 IsEnabled=true", allRes.Data?.Channels[0].IsEnabled, true);
        Assert("CH2=120 OFF", allRes.Data?.Channels[1].Brightness, 120);
        Assert("CH2 IsEnabled=false", allRes.Data?.Channels[1].IsEnabled, false);
        Assert("CH3=5 ON", allRes.Data?.Channels[2].Brightness, 5);
        Assert("CH3 IsEnabled=true", allRes.Data?.Channels[2].IsEnabled, true);
        Assert("CH4=255 OFF", allRes.Data?.Channels[3].Brightness, 255);
        Assert("CH4 IsEnabled=false", allRes.Data?.Channels[3].IsEnabled, false);
    }

    private static async Task Test_03_Service_VilSz_SingleChannelAndPartialReadMergeAsync()
    {
        var transport = new MockProtocolTransport(cmd => cmd switch
        {
            "SRAE" => "SR1050H2100L3150H4200LE",
            "SR2E" => "SR2222HE",
            _ => "RIGHT"
        });

        using var service = new LightingControllerService
        {
            ControllerType = LightingControllerType.VilSz4Ch
        };
        service.AttachTransportForTesting(transport);

        Assert("Transport ControllerType synced on attach", transport.ControllerType, LightingControllerType.VilSz4Ch);

        // Read initial all channels
        var initRead = await service.ReadAllParametersAsync();
        Assert("Initial ReadAll success", initRead.IsSuccess, true);
        Assert("Initial CH1=50 ON", service.LastKnownState?.Channels[0].Brightness, 50);

        // Read single channel CH2 -> must merge without erasing CH1/CH3/CH4
        var ch2Read = await service.ReadChannelAsync(1);
        Assert("Single ReadChannel CH2 success", ch2Read.IsSuccess, true);
        Assert("Merged CH2=222", service.LastKnownState?.Channels[1].Brightness, 222);
        Assert("Merged CH2 ON", service.LastKnownState?.Channels[1].IsEnabled, true);
        Assert("Preserved CH1=50", service.LastKnownState?.Channels[0].Brightness, 50);
        Assert("Preserved CH4=200", service.LastKnownState?.Channels[3].Brightness, 200);

        // SetBrightness CH1 preserves ON state; SetChannelPower CH1 preserves brightness 180
        transport.SentCommands.Clear();
        var brRes = await service.SetBrightnessAsync(0, 180);
        Assert("SetBrightness CH1=180 success", brRes.IsSuccess, true);
        Assert("SetBrightness sent SW1180HE", transport.SentCommands.LastOrDefault(), "SW1180HE");

        var pwrRes = await service.SetChannelPowerAsync(0, false);
        Assert("SetChannelPower CH1=OFF success", pwrRes.IsSuccess, true);
        Assert("SetChannelPower sent SW1180LE", transport.SentCommands.LastOrDefault(), "SW1180LE");
    }

    private static async Task Test_04_Service_VilSz_ReadAllAndFallbackAsync()
    {
        var transport = new MockProtocolTransport(cmd => cmd switch
        {
            "SRAE" => "WRONG",
            "SR1E" => "SR1010HE",
            "SR2E" => "SR2020LE",
            "SR3E" => "SR3030HE",
            "SR4E" => "SR4040LE",
            _ => "WRONG"
        });

        using var service = new LightingControllerService
        {
            ControllerType = LightingControllerType.VilSz4Ch
        };
        service.AttachTransportForTesting(transport);

        var res = await service.ReadAllParametersAsync(4);
        Assert("ReadAll fallback SR1E..SR4E success", res.IsSuccess, true);
        Assert("Fallback sent SRAE then SR1E..SR4E", string.Join(",", transport.SentCommands), "SRAE,SR1E,SR2E,SR3E,SR4E");
        Assert("Fallback CH1=10 ON", res.Data?.Channels[0].Brightness, 10);
        Assert("Fallback CH2=20 OFF", res.Data?.Channels[1].IsEnabled, false);
        Assert("Fallback CH3=30 ON", res.Data?.Channels[2].Brightness, 30);
        Assert("Fallback CH4=40 OFF", res.Data?.Channels[3].Brightness, 40);
    }

    private static async Task Test_05_Service_VilSz_Legacy8ChJobBatchAndFallbackAsync()
    {
        // Legacy 8-channel Job applied while VIL-SZ 4-channel is active
        var legacy8ChJob = new JobLightingParameters
        {
            Enabled = true,
            ChannelCount = 8,
            Channels = Enumerable.Range(0, 8).Select(i => new JobLightingChannelParams
            {
                ChannelIndex = i,
                IsEnabled = i % 2 == 0,
                Brightness = 100 + i * 10,
                LightingTimeMs = 150
            }).ToList()
        };

        var transportOk = new MockProtocolTransport(_ => "RIGHT");
        using var serviceOk = new LightingControllerService { ControllerType = LightingControllerType.VilSz4Ch };
        serviceOk.AttachTransportForTesting(transportOk);

        var applyRes = await serviceOk.ApplyJobLightingAsync(legacy8ChJob, includeLightingTime: true);
        Assert("Apply legacy 8-ch Job on VIL-SZ succeeds", applyRes.IsSuccess, true);
        Assert("Batch command sends only CH1-CH4", transportOk.SentCommands.Count, 1);
        Assert("Batch frame exact", transportOk.SentCommands[0], "SW1100H2110L3120H4130LE");

        // Fallback test: if batch command returns WRONG, falls back to 4 individual SW commands
        var transportFallback = new MockProtocolTransport(cmd => cmd.Length > 10 ? "WRONG" : "RIGHT");
        using var serviceFallback = new LightingControllerService { ControllerType = LightingControllerType.VilSz4Ch };
        serviceFallback.AttachTransportForTesting(transportFallback);

        var fbRes = await serviceFallback.ApplyJobLightingAsync(legacy8ChJob);
        Assert("Batch WRONG triggers per-channel fallback success", fbRes.IsSuccess, true);
        Assert("Fallback sent batch + 4 singles", transportFallback.SentCommands.Count, 5);
        Assert("Fallback single CH4 frame", transportFallback.SentCommands[4], "SW4130LE");
    }

    private static async Task Test_06_Service_VilSz_UnsupportedAndTurnOffAllAsync()
    {
        var transport = new MockProtocolTransport(_ => "RIGHT");
        using var service = new LightingControllerService { ControllerType = LightingControllerType.VilSz4Ch };
        service.AttachTransportForTesting(transport);

        // Seed channel brightness via SetBrightnessAsync
        await service.SetBrightnessAsync(0, 175);
        transport.SentCommands.Clear();

        // SetLightingTimeAsync is safely skipped on VIL-SZ
        var timeRes = await service.SetLightingTimeAsync(0, 250);
        Assert("SetLightingTimeAsync skipped cleanly", timeRes.IsSuccess, true);
        Assert("SetLightingTimeAsync sends no command", transport.SentCommands.Count, 0);

        // Unsupported commands return UNSUPPORTED error without sending anything
        var trRes = await service.SetTriggerModeAsync(LightingTriggerMode.RisingEdge);
        var saRes = await service.SaveConfigAsync();
        var lcRes = await service.SetLockAsync(true);
        var rsRes = await service.RestoreFactoryDefaultsAsync();
        Assert("SetTriggerMode UNSUPPORTED", trRes.ErrorCode, "UNSUPPORTED");
        Assert("SaveConfig UNSUPPORTED", saRes.ErrorCode, "UNSUPPORTED");
        Assert("SetLock UNSUPPORTED", lcRes.ErrorCode, "UNSUPPORTED");
        Assert("RestoreFactoryDefaults UNSUPPORTED", rsRes.ErrorCode, "UNSUPPORTED");
        Assert("No hardware command sent for unsupported ops", transport.SentCommands.Count, 0);

        // TurnOffAllChannelsAsync(8) clamps to 4 channels and preserves CH1 brightness
        var offRes = await service.TurnOffAllChannelsAsync(8);
        Assert("TurnOffAllChannelsAsync(8) success", offRes.IsSuccess, true);
        Assert("TurnOffAll sends 1 batch for 4ch", transport.SentCommands.Count, 1);
        Assert("TurnOffAll preserves CH1 brightness", transport.SentCommands[0].StartsWith("SW1175L2", StringComparison.Ordinal), true);
    }

    private static async Task Test_07_ServerClient_BridgeToVilSzHardwareAsync()
    {
        var transport = new MockProtocolTransport(cmd => cmd switch
        {
            "SRAE" => "SR1100H2050L3000L4200HE",
            _ => "RIGHT"
        });

        using var hwService = new LightingControllerService { ControllerType = LightingControllerType.VilSz4Ch };
        hwService.AttachTransportForTesting(transport);

        using var server = new LightingControlServer(hwService);
        int testPort = 15068;
        await server.StartServerAsync(testPort);

        using var client = new LightingControlClientService();
        await client.ConnectAsync("127.0.0.1", testPort);

        var readInit = await client.ReadAllAsync(4);
        Assert("Client ReadAll from VIL-SZ server success", readInit.IsSuccess, true);
        Assert("Client synced CH4=200 ON", client.State.Channels[3].Brightness, 200);

        transport.SentCommands.Clear();

        // Client sends standard ASCII commands over LAN; server bridges to VIL-SZ SW frames
        var pwrRes = await client.SetChannelPowerAsync(1, true);
        Assert("Client SetChannelPower CH2=ON success", pwrRes.IsSuccess, true);
        Assert("Server bridged CH2=ON to VIL-SZ", transport.SentCommands.LastOrDefault(), "SW2050HE");

        var brRes = await client.SetBrightnessAsync(1, 180);
        Assert("Client SetBrightness CH2=180 success", brRes.IsSuccess, true);
        Assert("Server bridged CH2=180 to VIL-SZ", transport.SentCommands.LastOrDefault(), "SW2180HE");

        // Unsupported lighting time command from LAN client does not error out
        var tmRes = await client.SetLightingTimeAsync(1, 90);
        Assert("Client SetLightingTime succeeds safely on VIL-SZ server", tmRes.IsSuccess, true);

        await client.DisconnectAsync();
        await server.StopServerAsync();
    }

    private static async Task Test_08_PatternService_VilSzExecutionAsync()
    {
        var transport = new MockProtocolTransport(_ => "RIGHT");
        using var service = new LightingControllerService { ControllerType = LightingControllerType.VilSz4Ch };
        service.AttachTransportForTesting(transport);

        using var patternService = new LightingPatternService(service);
        var pattern = new LightingPatternModel
        {
            Id = "vilsz_test",
            Name = "VIL-SZ Test",
            RepeatCycles = 1,
            Script = "L1 ON 255 10\nL6 ON 200 10\nL1 OFF 10"
        };

        await patternService.PlayPatternAsync(pattern, channelCount: 8);

        Assert("Pattern sent L1 ON", transport.SentCommands.Contains("SW1255HE"), true);
        Assert("Pattern sent L1 OFF", transport.SentCommands.Any(c => c.StartsWith("SW1", StringComparison.Ordinal) && c.EndsWith("LE", StringComparison.Ordinal)), true);
        Assert("Pattern skipped L6 (>4 channels)", transport.SentCommands.Any(c => c.StartsWith("SW6", StringComparison.Ordinal)), false);
    }

    private static void Test_09_BackwardCompatibility_JsonAndViewModelPersistence()
    {
        // 1. Legacy GlobalAppSettings JSON without ControllerType defaults to StandardAscii8Ch (0)
        const string legacyAppJson = """
            {
              "Lighting": {
                "InterfaceType": 1,
                "ComPort": "COM5",
                "ChannelCount": 8
              },
              "LightingServer": {
                "Port": 5050,
                "ComPort": "COM5"
              }
            }
            """;
        var loadedSettings = JsonSerializer.Deserialize<GlobalAppSettings>(legacyAppJson);
        Assert("Legacy GlobalAppSettings ControllerType defaults to StandardAscii8Ch",
            LightingControllerProfile.ParseOrDefault(loadedSettings?.Lighting.ControllerType ?? -1),
            LightingControllerType.StandardAscii8Ch);
        Assert("Legacy LightingServer ControllerType defaults to StandardAscii8Ch",
            LightingControllerProfile.ParseOrDefault(loadedSettings?.LightingServer.ControllerType ?? -1),
            LightingControllerType.StandardAscii8Ch);
        Assert("Invalid ControllerType int falls back to StandardAscii8Ch",
            LightingControllerProfile.ParseOrDefault(999),
            LightingControllerType.StandardAscii8Ch);

        // 2. ViewModel controller switching & persistence
        var tempDir = Path.Combine(Path.GetTempPath(), "Vision2026_VilSzVmTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "app_settings.json");
            var settingsSvc = new GlobalAppSettingsService(settingsPath);
            using var lightSvc = new LightingControllerService();
            using var patternSvc = new LightingPatternService(lightSvc);

            var vm = new LightingControllerViewModel(lightSvc, settingsSvc, patternSvc);
            Assert("VM default ControllerType is StandardAscii8Ch", vm.SelectedControllerType, LightingControllerType.StandardAscii8Ch);
            Assert("VM default AvailableChannelCounts has 4 and 8", vm.AvailableChannelCounts.SequenceEqual(new[] { 4, 8 }), true);
            Assert("VM default SupportsLightingTime is true", vm.SupportsLightingTime, true);

            vm.SelectedChannelCount = 8;
            vm.SelectedControllerType = LightingControllerType.VilSz4Ch;

            Assert("VM switched ControllerType to VilSz4Ch", lightSvc.ControllerType, LightingControllerType.VilSz4Ch);
            Assert("VM VIL-SZ clamps channel count to 4", vm.SelectedChannelCount, 4);
            Assert("VM VIL-SZ AvailableChannelCounts is [4]", vm.AvailableChannelCounts.SequenceEqual(new[] { 4 }), true);
            Assert("VM VIL-SZ SupportsLightingTime is false", vm.SupportsLightingTime, false);
            Assert("VM VIL-SZ ManualCommandText updated", vm.ManualCommandText, "SW1100HE");
            Assert("Settings persisted Lighting.ControllerType=1", settingsSvc.Settings.Lighting.ControllerType, (int)LightingControllerType.VilSz4Ch);
            Assert("Settings persisted LightingServer.ControllerType=1", settingsSvc.Settings.LightingServer.ControllerType, (int)LightingControllerType.VilSz4Ch);

            vm.Cleanup();

            // Reload from disk into new ViewModel instance
            var reloadedSvc = new GlobalAppSettingsService(settingsPath);
            using var lightSvc2 = new LightingControllerService();
            using var patternSvc2 = new LightingPatternService(lightSvc2);
            var vm2 = new LightingControllerViewModel(lightSvc2, reloadedSvc, patternSvc2);
            Assert("Reloaded VM restores VilSz4Ch", vm2.SelectedControllerType, LightingControllerType.VilSz4Ch);
            Assert("Reloaded service gets VilSz4Ch", lightSvc2.ControllerType, LightingControllerType.VilSz4Ch);
            vm2.Cleanup();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Test_10_XamlSelectorControlsAndBindings()
    {
        var repoRoot = FindRepoRoot();

        AssertXamlHasComboBox(
            Path.Combine(repoRoot, "VisionInspectionApp.UI", "Views", "LightingControllerWindow.xaml"),
            "CmbControllerType",
            "SelectedControllerType");

        AssertXamlHasComboBox(
            Path.Combine(repoRoot, "VisionInspectionApp.UI", "Views", "LightingServerWindow.xaml"),
            "CmbServerControllerType",
            "SelectedControllerType");

        AssertXamlHasComboBox(
            Path.Combine(repoRoot, "VisionInspectionApp.UI", "Views", "JobCameraSettingsWindow.xaml"),
            "CmbJobLightingControllerType",
            "SelectedLightingControllerType");

        AssertXamlHasComboBox(
            Path.Combine(repoRoot, "VisionInspectionApp.LightingServer", "MainWindow.xaml"),
            "CmbStandaloneControllerType",
            "SelectedControllerType");
    }

    private static void AssertXamlHasComboBox(string xamlPath, string elementName, string expectedBindingPath)
    {
        Assert($"XAML exists: {Path.GetFileName(xamlPath)}", File.Exists(xamlPath), true);
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var matches = doc.Descendants()
            .Where(el => el.Name.LocalName == "ComboBox" && (string?)el.Attribute(x + "Name") == elementName)
            .ToList();

        Assert($"{Path.GetFileName(xamlPath)} has single '{elementName}'", matches.Count, 1);
        var selectedValue = (string?)matches[0].Attribute("SelectedValue") ?? string.Empty;
        Assert($"{elementName} binds '{expectedBindingPath}'", selectedValue.Contains(expectedBindingPath, StringComparison.Ordinal), true);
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
        throw new DirectoryNotFoundException("Could not find VisionInspectionApp.slnx from AppContext.BaseDirectory.");
    }

    private sealed class MockProtocolTransport : IProtocolAwareLightingTransport
    {
        private readonly Func<string, string> _responder;

        public MockProtocolTransport(Func<string, string> responder)
        {
            _responder = responder;
        }

        public LightingControllerType ControllerType { get; set; } = LightingControllerType.StandardAscii8Ch;
        public bool IsConnected { get; private set; } = true;
        public List<string> SentCommands { get; } = new();

        public Task DisconnectAsync()
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task<string> SendAndReceiveAsync(string command, CancellationToken cancellationToken = default)
        {
            SentCommands.Add(command);
            return Task.FromResult(_responder(command));
        }

        public void Dispose() => IsConnected = false;
    }

    private static void Assert<T>(string testName, T actual, T expected)
    {
        bool pass = expected == null ? actual == null : expected.Equals(actual);
        if (pass)
        {
            _passed++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"  ✅ PASS: {testName}");
        }
        else
        {
            _failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  ❌ FAIL: {testName} — Expected: [{expected}], Got: [{actual}]");
        }
        Console.ResetColor();
    }

    private static void AssertThrows<TException>(string testName, Action action) where TException : Exception
    {
        try
        {
            action();
            _failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  ❌ FAIL: {testName} — Expected {typeof(TException).Name} but no exception thrown");
            Console.ResetColor();
        }
        catch (TException)
        {
            _passed++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"  ✅ PASS: {testName} (threw {typeof(TException).Name})");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            _failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  ❌ FAIL: {testName} — Expected {typeof(TException).Name} but got {ex.GetType().Name}: {ex.Message}");
            Console.ResetColor();
        }
    }
}
