using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.ViewModels.HMI;
using VisionInspectionApp.UI.Views.HMI;

namespace TestExtractApp;

public static class HmiButtonPlcReliabilityTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("==================================================================");
        Console.WriteLine(">>> BẮT ĐẦU KIỂM THỬ: ĐỘ TIN CẬY NÚT HMI & TẦNG DRIVER PLC <<<");
        Console.WriteLine("==================================================================");

        Test1_Momentary_DelayedOnWrite_AlwaysHoldsAfterOnCompletesAndNeverReorders().GetAwaiter().GetResult();
        Test2_Momentary_CaptureLostReleasesEvenIfRunModeStops_AndRetryRecoversTransientFail().GetAwaiter().GetResult();
        Test3_MxComponentDriver_NoFalsePositiveWhenOffline_AndValidAddressFilter().GetAwaiter().GetResult();
        Test4_MitsubishiDriver_WritePriorityPreemptsLongPollingBatch_AndTimeoutCleansSocket().GetAwaiter().GetResult();
        Test5_StaWpf_HmiControlView_AndWriteErrorPropagationToToolEditor();

        Console.WriteLine("==================================================================");
        Console.WriteLine(">>> TẤT CẢ 5/5 BÀI TEST ĐỘ TIN CẬY HMI <-> PLC ĐÃ PASSED 100%! <<<");
        Console.WriteLine("==================================================================");
    }

    private sealed class MockHmiPlcService : IPlcManagerService
    {
        public sealed record WriteLogEntry(string PlcId, string TagName, object Value, long StartMs, long EndMs, bool Success);

        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly object _logLock = new();
        private readonly Func<string, string, object, int, Task<bool>> _writeHandler;

        public List<WriteLogEntry> WriteLogs { get; } = new();
        public int WriteAttemptCount { get; private set; }

        public MockHmiPlcService(Func<string, string, object, int, Task<bool>> writeHandler)
        {
            _writeHandler = writeHandler;
        }

        public ObservableCollection<PlcModel> Plcs { get; } = new()
        {
            new PlcModel { Id = "PLC1", Name = "PLC_2", DriverType = PlcDriverType.MitsubishiMxComponent, Enabled = true, State = PlcConnectionState.Connected }
        };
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

        public async Task<bool> WriteTagValueAsync(string plcId, string tagName, object value, CancellationToken cancellationToken = default)
        {
            int attempt;
            lock (_logLock)
            {
                WriteAttemptCount++;
                attempt = WriteAttemptCount;
            }

            long start = _sw.ElapsedMilliseconds;
            bool ok = await _writeHandler(plcId, tagName, value, attempt);
            long end = _sw.ElapsedMilliseconds;

            lock (_logLock)
            {
                WriteLogs.Add(new WriteLogEntry(plcId, tagName, value, start, end, ok));
            }

            if (ok)
            {
                Cache.Set(plcId, tagName, value, TagQuality.Good);
            }
            return ok;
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

    private static async Task Test1_Momentary_DelayedOnWrite_AlwaysHoldsAfterOnCompletesAndNeverReorders()
    {
        Console.WriteLine("\n[1] Testing Momentary button: ON chậm 150ms + nhả chuột sớm lúc 40ms vẫn phải giữ xung >= 100ms sau khi ON xong...");

        var mockPlc = new MockHmiPlcService(async (_, _, value, _) =>
        {
            bool isTrue = Convert.ToBoolean(value);
            await Task.Delay(isTrue ? 150 : 5);
            return true;
        });

        var ctrl = new HmiControlViewModel(new HmiControlModel
        {
            Name = "Btn_Reset",
            Type = HmiControlType.Button,
            ButtonBehavior = HmiButtonBehavior.Momentary,
            ReadPlcId = "PLC1",
            ReadTagName = "M9"
        }, mockPlc)
        {
            IsRunMode = true
        };

        Task pressTask = ctrl.HandleUserInteractionAsync();
        await Task.Delay(40);
        Task releaseTask = ctrl.HandleMouseUpAsync();

        await Task.WhenAll(pressTask, releaseTask);

        AssertEqual(2, mockPlc.WriteLogs.Count, "Phải ghi đúng 2 lệnh [True, False]");
        AssertEqual(true, Convert.ToBoolean(mockPlc.WriteLogs[0].Value), "Lệnh đầu tiên phải là ON (True)");
        AssertEqual(false, Convert.ToBoolean(mockPlc.WriteLogs[1].Value), "Lệnh thứ hai phải là OFF (False)");

        long holdAfterOnMs = mockPlc.WriteLogs[1].StartMs - mockPlc.WriteLogs[0].EndMs;
        if (holdAfterOnMs < 85)
        {
            throw new Exception($"Khoảng giữ ON sau khi ghi xong xuống PLC quá ngắn ({holdAfterOnMs} ms < 85 ms) — PLC sẽ miss cạnh!");
        }
        AssertEqual(false, ctrl.IsOn, "Nút Momentary phải về OFF sau khi nhả chuột");

        Console.WriteLine($" -> PASSED: Thứ tự [True -> False] chuẩn xác, thời gian giữ sau khi ON ghi xong = {holdAfterOnMs} ms.");
    }

    private static async Task Test2_Momentary_CaptureLostReleasesEvenIfRunModeStops_AndRetryRecoversTransientFail()
    {
        Console.WriteLine("\n[2] Testing LostMouseCapture (khi RunMode vừa tắt), Retry khi lỗi thoáng qua, và Rollback + WriteFailed khi lỗi thật...");

        // A. LostMouseCapture khi IsRunMode vừa chuyển false giữa chừng
        var plcA = new MockHmiPlcService(async (_, _, _, _) => { await Task.Delay(10); return true; });
        var btnA = new HmiControlViewModel(new HmiControlModel
        {
            Name = "Btn_Cap",
            Type = HmiControlType.Button,
            ButtonBehavior = HmiButtonBehavior.Momentary,
            ReadPlcId = "PLC1",
            ReadTagName = "M4"
        }, plcA) { IsRunMode = true };

        await btnA.HandleUserInteractionAsync();
        btnA.IsRunMode = false;
        await btnA.HandlePointerCaptureLostAsync();

        AssertEqual(2, plcA.WriteLogs.Count, "Mất mouse capture phải nhả OFF ngay cả khi IsRunMode vừa tắt");
        AssertEqual(false, Convert.ToBoolean(plcA.WriteLogs[1].Value), "Lệnh nhả sau LostMouseCapture phải là False");

        // B. Lỗi thoáng qua ở lượt 1 -> tự retry lượt 2 thành công, không bắn WriteFailed
        var plcB = new MockHmiPlcService((_, _, _, attempt) => Task.FromResult(attempt >= 2));
        var btnB = new HmiControlViewModel(new HmiControlModel
        {
            Name = "Btn_Retry",
            Type = HmiControlType.Button,
            ButtonBehavior = HmiButtonBehavior.Toggle,
            ReadPlcId = "PLC1",
            ReadTagName = "M5"
        }, plcB) { IsRunMode = true };

        int writeFailedB = 0;
        btnB.WriteFailed += (_, _) => writeFailedB++;
        await btnB.HandleUserInteractionAsync();

        AssertEqual(2, plcB.WriteAttemptCount, "Phải tự động retry lượt 2 khi lượt 1 trả false");
        AssertEqual(0, writeFailedB, "Retry thành công thì không được báo WriteFailed");
        AssertEqual(true, btnB.IsOn, "Toggle phải giữ trạng thái ON sau khi retry thành công");

        // C. Lỗi cả 2 lượt -> rollback Toggle & báo WriteFailed; Momentary không gửi OFF thừa
        var plcC = new MockHmiPlcService((_, _, _, _) => Task.FromResult(false));
        var btnToggleFail = new HmiControlViewModel(new HmiControlModel
        {
            Name = "Btn_ToggleFail",
            Type = HmiControlType.Button,
            ButtonBehavior = HmiButtonBehavior.Toggle,
            ReadPlcId = "PLC1",
            ReadTagName = "M6"
        }, plcC) { IsRunMode = true };

        string? errMsg = null;
        btnToggleFail.WriteFailed += (_, msg) => errMsg = msg;
        await btnToggleFail.HandleUserInteractionAsync();

        AssertEqual(2, plcC.WriteAttemptCount, "Toggle fail phải thử tối đa 2 lần");
        AssertEqual(false, btnToggleFail.IsOn, "Toggle fail phải rollback về trạng thái cũ");
        if (string.IsNullOrWhiteSpace(errMsg)) throw new Exception("Toggle fail phải bắn sự kiện WriteFailed!");

        var plcD = new MockHmiPlcService((_, _, _, _) => Task.FromResult(false));
        var btnMomFail = new HmiControlViewModel(new HmiControlModel
        {
            Name = "Btn_MomFail",
            Type = HmiControlType.Button,
            ButtonBehavior = HmiButtonBehavior.Momentary,
            ReadPlcId = "PLC1",
            ReadTagName = "M7"
        }, plcD) { IsRunMode = true };

        await btnMomFail.HandleUserInteractionAsync();
        await btnMomFail.HandleMouseUpAsync();
        AssertEqual(2, plcD.WriteAttemptCount, "Momentary fail ở ON (2 lần thử) không được gửi thêm lệnh OFF thừa");
        AssertEqual(false, btnMomFail.IsOn, "Momentary fail phải đặt IsOn = false");

        Console.WriteLine(" -> PASSED: LostMouseCapture, Auto-Retry và Rollback + WriteFailed hoạt động chính xác 100%.");
    }

    private static async Task Test3_MxComponentDriver_NoFalsePositiveWhenOffline_AndValidAddressFilter()
    {
        Console.WriteLine("\n[3] Testing MitsubishiMxComponentDriver - Không trả true giả khi Offline & lọc địa chỉ hợp lệ...");

        var plc = new PlcModel
        {
            Id = "PLC_MX",
            Name = "PLC_2",
            DriverType = PlcDriverType.MitsubishiMxComponent,
            LogicalStationNumber = 0,
            Enabled = true,
            State = PlcConnectionState.Error
        };

        using var driver = new MitsubishiMxComponentDriver(plc) { ForceSimulationMode = false };
        var tag = new PlcTag { PlcId = plc.Id, Name = "M9", Address = "M9", DataType = PlcDataType.Bool };
        bool okOffline = await driver.WriteAsync(tag, true);
        AssertEqual(false, okOffline, "WriteAsync khi ForceSimulationMode = false và chưa kết nối KHÔNG được trả true giả");

        foreach (var valid in new[] { "M4", "M103", "D240", "X0", "Y12", "W1F", "SM410", "ZR100", "D200.5" })
        {
            AssertEqual(true, MitsubishiMxComponentDriver.IsValidMitsubishiDeviceAddress(valid), $"Địa chỉ '{valid}' phải hợp lệ");
        }

        foreach (var invalid in new[] { "X0_Trigger", "Y0_VisionHeartbeat", "", "   ", "Bad Tag", "Vision_Ready" })
        {
            AssertEqual(false, MitsubishiMxComponentDriver.IsValidMitsubishiDeviceAddress(invalid), $"Địa chỉ '{invalid}' phải bị loại khỏi batch");
        }

        Console.WriteLine(" -> PASSED: MitsubishiMxComponentDriver chặn báo thành công giả và lọc sạch địa chỉ rác.");
    }

    private static async Task Test4_MitsubishiDriver_WritePriorityPreemptsLongPollingBatch_AndTimeoutCleansSocket()
    {
        Console.WriteLine("\n[4] Testing MitsubishiDriver - Write-Priority xen ngang batch Read 20 tag & đóng socket khi Timeout...");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource();
        int hangNextRead = 0;
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        client.NoDelay = true;
                        var hdr = new byte[9];
                        while (!serverCts.IsCancellationRequested)
                        {
                            if (!await ReadExactOrStopAsync(stream, hdr, 9, serverCts.Token)) break;
                            int totalLen = hdr[7] | (hdr[8] << 8);
                            var body = new byte[totalLen];
                            if (!await ReadExactOrStopAsync(stream, body, totalLen, serverCts.Token)) break;

                            ushort cmd = (ushort)(body[2] | (body[3] << 8));
                            ushort subcmd = (ushort)(body[4] | (body[5] << 8));

                            if (cmd == 0x0101)
                            {
                                byte[] cpuPayload = Encoding.ASCII.GetBytes("FX5U-32MT/ES    ");
                                await stream.WriteAsync(Build3EResponse(cpuPayload), serverCts.Token);
                            }
                            else if (cmd == 0x0401)
                            {
                                if (Volatile.Read(ref hangNextRead) == 1)
                                {
                                    // Treo cố ý để kích hoạt CancellationToken timeout ở phía client
                                    await Task.Delay(5000, serverCts.Token);
                                    break;
                                }

                                await Task.Delay(25, serverCts.Token);
                                byte[] respPayload = subcmd == 0x0001 ? new byte[] { 0x00 } : new byte[] { 0x00, 0x00 };
                                await stream.WriteAsync(Build3EResponse(respPayload), serverCts.Token);
                            }
                            else if (cmd == 0x1401)
                            {
                                await stream.WriteAsync(Build3EResponse(Array.Empty<byte>()), serverCts.Token);
                            }
                        }
                    }
                }, serverCts.Token);
            }
        });

        try
        {
            var plc = new PlcModel
            {
                Id = "PLC_TCP",
                Name = "PLC_TCP",
                DriverType = PlcDriverType.Mitsubishi,
                IPAddress = "127.0.0.1",
                Port = port,
                Enabled = true
            };

            using var driver = new MitsubishiDriver(plc);
            AssertEqual(true, await driver.ConnectAsync(), "Phải kết nối tới MC Protocol 3E giả lập");

            var pollTags = new List<PlcTag>();
            for (int i = 0; i < 20; i++)
            {
                pollTags.Add(new PlcTag { PlcId = plc.Id, Name = $"D{100 + i}", Address = $"D{100 + i}", DataType = PlcDataType.Int16 });
            }
            var writeTag = new PlcTag { PlcId = plc.Id, Name = "M9", Address = "M9", DataType = PlcDataType.Bool };

            // Chạy song song ReadBatch 20 tag (~500ms) và WriteAsync ở t = 30ms
            var readTask = driver.ReadBatchAsync(pollTags);
            await Task.Delay(30);

            var writeSw = Stopwatch.StartNew();
            bool writeOk = await driver.WriteAsync(writeTag, true);
            writeSw.Stop();

            AssertEqual(true, writeOk, "WriteAsync phải ghi thành công khi đang ReadBatch");
            if (writeSw.ElapsedMilliseconds >= 200)
            {
                throw new Exception($"WriteAsync bị nghẽn sau ReadBatch quá lâu: {writeSw.ElapsedMilliseconds} ms (kỳ vọng < 200 ms)");
            }
            await readTask;

            // Cho Read bị timeout -> socket phải đóng sạch (IsConnected = false) chống lệch byte TCP
            Volatile.Write(ref hangNextRead, 1);
            using (var timeoutCts = new CancellationTokenSource(120))
            {
                await driver.ReadBatchAsync(new[] { pollTags[0] }, timeoutCts.Token);
            }
            AssertEqual(false, driver.IsConnected, "Sau khi Read timeout, socket phải tự đóng (IsConnected = false) để chống stream desync");

            // Kết nối lại và ghi bình thường
            Volatile.Write(ref hangNextRead, 0);
            AssertEqual(true, await driver.ConnectAsync(), "Phải kết nối lại sạch sẽ sau timeout");
            AssertEqual(true, await driver.WriteAsync(writeTag, false), "Sau khi kết nối lại phải ghi chính xác");

            await driver.DisconnectAsync();
            Console.WriteLine($" -> PASSED: Write-Priority xen ngang trong {writeSw.ElapsedMilliseconds} ms & socket tự đóng sạch khi timeout.");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static void Test5_StaWpf_HmiControlView_AndWriteErrorPropagationToToolEditor()
    {
        Console.WriteLine("\n[5] Testing STA WPF HmiControlView + LostMouseCapture & Lan truyền lỗi ghi lên ToolEditor StatusBarText...");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var ctrlView = new HmiControlView();
                var plcFail = new MockHmiPlcService((_, _, _, _) => Task.FromResult(false));
                var btnCtrl = new HmiControlViewModel(new HmiControlModel
                {
                    Name = "Btn_Start",
                    Type = HmiControlType.Button,
                    ButtonBehavior = HmiButtonBehavior.SetTrue,
                    ReadPlcId = "PLC1",
                    ReadTagName = "M10"
                }, plcFail);
                ctrlView.DataContext = btnCtrl;
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (staEx != null)
        {
            throw new Exception($"STA HmiControlView lỗi: {staEx.Message}", staEx);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"Vision2026_HmiRel_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string hmiPath = Path.Combine(tempDir, "screen.hmi");
        string settingsPath = Path.Combine(tempDir, "global_settings.json");

        try
        {
            var cfg = new HmiScreenConfig
            {
                ScreenName = "Main",
                TargetPlcId = "PLC1",
                Controls = new List<HmiControlModel>
                {
                    new()
                    {
                        Name = "Btn_Start",
                        Type = HmiControlType.Button,
                        ButtonBehavior = HmiButtonBehavior.SetTrue,
                        ReadPlcId = "PLC1",
                        ReadTagName = "M10"
                    }
                }
            };
            VisionInspectionApp.Application.HMI.HmiService.SaveHmiConfigAsync(hmiPath, cfg).GetAwaiter().GetResult();

            var plcFail = new MockHmiPlcService((_, _, _, _) => Task.FromResult(false));
            var settingsService = new GlobalAppSettingsService(settingsPath, disableBackupSync: true);
            settingsService.UpdateSettings(new GlobalAppSettings
            {
                ToolEditorIsHmiVisible = true,
                ToolEditorSelectedHmiPath = hmiPath
            });

            var toolEditorVm = new ToolEditorViewModel();
            toolEditorVm.ConfigureHmiPanelForTesting(plcFail, settingsService);

            var btn = toolEditorVm.HmiMonitorViewModel!.Controls[0];
            btn.HandleUserInteractionAsync().GetAwaiter().GetResult();

            if (string.IsNullOrWhiteSpace(toolEditorVm.StatusBarText) || !toolEditorVm.StatusBarText.Contains("thất bại", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception($"StatusBarText không nhận được cảnh báo lỗi ghi HMI: '{toolEditorVm.StatusBarText}'");
            }

            Console.WriteLine($" -> PASSED: StatusBarText đã hiển thị cảnh báo: {toolEditorVm.StatusBarText}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static byte[] Build3EResponse(byte[] payload)
    {
        ushort dataLen = (ushort)(2 + payload.Length);
        byte[] packet = new byte[11 + payload.Length];
        packet[0] = 0xD0;
        packet[1] = 0x00;
        packet[2] = 0x00;
        packet[3] = 0xFF;
        packet[4] = 0xFF;
        packet[5] = 0x03;
        packet[6] = 0x00;
        packet[7] = (byte)(dataLen & 0xFF);
        packet[8] = (byte)((dataLen >> 8) & 0xFF);
        packet[9] = 0x00;
        packet[10] = 0x00;
        if (payload.Length > 0)
        {
            Buffer.BlockCopy(payload, 0, packet, 11, payload.Length);
        }
        return packet;
    }

    private static async Task<bool> ReadExactOrStopAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buffer, read, count - read, ct);
            }
            catch
            {
                return false;
            }
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"FAIL: {message} | Kỳ vọng: '{expected}', Thực tế: '{actual}'");
        }
    }
}
