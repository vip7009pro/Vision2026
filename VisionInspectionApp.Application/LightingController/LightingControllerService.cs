using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.LightingController;

/// <summary>
/// Log entry for Lighting Controller communication.
/// </summary>
public sealed class LightingLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Level { get; set; } = "INFO";
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// High-level service for communicating with the 8-channel Lighting Controller.
/// Coordinates protocol generation, transport, response parsing, and logging.
/// Thread-safe: all commands are serialized through the transport's SemaphoreSlim.
/// </summary>
public sealed class LightingControllerService : IDisposable
{
    private ILightingTransport? _transport;
    private volatile LightingConnectionState _connectionState = LightingConnectionState.Disconnected;
    private readonly ConcurrentQueue<LightingLogEntry> _logs = new();
    private const int MaxLogCount = 500;
    private bool _disposed;

    // Last known controller state
    private LightingControllerState? _lastKnownState;
    private LightingControllerType _controllerType = LightingControllerType.StandardAscii8Ch;

    /// <summary>Active lighting controller protocol type.</summary>
    public LightingControllerType ControllerType
    {
        get => _controllerType;
        set
        {
            if (_controllerType != value)
            {
                _controllerType = value;
                if (_transport is IProtocolAwareLightingTransport aware)
                {
                    aware.ControllerType = value;
                }
                OnControllerTypeChanged?.Invoke(this, value);
            }
        }
    }

    /// <summary>Capabilities of the active controller type.</summary>
    public LightingControllerCapabilities Capabilities => LightingControllerProfile.GetCapabilities(_controllerType);

    /// <summary>Maximum hardware channels supported by the active controller.</summary>
    public int MaxChannels => Capabilities.MaxChannels;

    /// <summary>Current connection state.</summary>
    public LightingConnectionState ConnectionState
    {
        get => _connectionState;
        private set
        {
            if (_connectionState != value)
            {
                _connectionState = value;
                OnConnectionStateChanged?.Invoke(this, value);
            }
        }
    }

    /// <summary>Whether the transport is connected.</summary>
    public bool IsConnected => _transport?.IsConnected == true && ConnectionState == LightingConnectionState.Connected;

    /// <summary>Last known state from the controller (from ReadAll).</summary>
    public LightingControllerState? LastKnownState => _lastKnownState;

    /// <summary>Active serial port name if connected via serial COM.</summary>
    public string? ActivePortName { get; private set; }

    /// <summary>Active baud rate if connected via serial COM.</summary>
    public int ActiveBaudRate { get; private set; }

    /// <summary>Last error message, if any.</summary>
    public string? LastError { get; private set; }

    /// <summary>Recent log entries.</summary>
    public IReadOnlyCollection<LightingLogEntry> Logs => _logs.ToArray();

    // Events
    public event EventHandler<LightingConnectionState>? OnConnectionStateChanged;
    public event EventHandler<LightingControllerType>? OnControllerTypeChanged;
    public event EventHandler<LightingLogEntry>? OnLogAdded;
    public event EventHandler<LightingControllerState>? OnStateUpdated;
    public event EventHandler<string>? OnError;

    // =====================================================================
    // Connection Management
    // =====================================================================

    /// <summary>Connect to the Lighting Controller.</summary>
    public async Task ConnectAsync(string ip, int port, LightingNetworkMode mode,
        int connectTimeoutMs = 3000, int receiveTimeoutMs = 3000,
        string? lineEnding = null, CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        try
        {
            LastError = null;
            ConnectionState = LightingConnectionState.Connecting;
            Log("INFO", $"Connecting to {ip}:{port} (Mode: {mode})...");

            await DisconnectInternalAsync().ConfigureAwait(false);

            if (mode == LightingNetworkMode.UdpBroadcast)
            {
                var udp = new UdpLightingTransport(receiveTimeoutMs, lineEnding, _controllerType);
                await udp.ConnectAsync(ip, port, cancellationToken).ConfigureAwait(false);
                _transport = udp;
            }
            else
            {
                var tcp = new TcpLightingTransport(connectTimeoutMs, receiveTimeoutMs, lineEnding, _controllerType);
                await tcp.ConnectAsync(ip, port, cancellationToken).ConfigureAwait(false);
                _transport = tcp;
            }

            ConnectionState = LightingConnectionState.Connected;

            // Probe / Read current state from controller
            var readResult = await ReadAllParametersAsync(cancellationToken).ConfigureAwait(false);
            if (!readResult.IsSuccess && readResult.ErrorCode == "TIMEOUT")
            {
                var errMsg = $"Không nhận được phản hồi từ bộ điều khiển đèn tại {ip}:{port} sau {receiveTimeoutMs}ms.";
                Log("WARN", errMsg);
                LastError = errMsg;
                ConnectionState = LightingConnectionState.Error;
                await DisconnectInternalAsync().ConfigureAwait(false);
                OnError?.Invoke(this, errMsg);
                return;
            }

            Log("INFO", $"Connected to {ip}:{port} successfully.");
        }
        catch (Exception ex)
        {
            ConnectionState = LightingConnectionState.Error;
            LastError = $"Không thể kết nối đến {ip}:{port}: {ex.Message}";
            Log("ERROR", LastError);
            await DisconnectInternalAsync().ConfigureAwait(false);
            OnError?.Invoke(this, LastError);
        }
    }

    /// <summary>Connect to the Lighting Controller via Serial RS-232 / COM Port.</summary>
    public async Task ConnectSerialAsync(
        string portName,
        int baudRate = 19200,
        System.IO.Ports.Parity parity = System.IO.Ports.Parity.None,
        int dataBits = 8,
        System.IO.Ports.StopBits stopBits = System.IO.Ports.StopBits.One,
        int readTimeoutMs = 3000,
        int writeTimeoutMs = 3000,
        string? lineEnding = null,
        bool dtrEnable = false,
        bool rtsEnable = false,
        bool autoReadState = true,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        try
        {
            LastError = null;
            ConnectionState = LightingConnectionState.Connecting;
            var leDisplay = lineEnding == null ? "None" : lineEnding.Replace("\r", "\\r").Replace("\n", "\\n");
            Log("INFO", $"Connecting to Serial {portName} ({baudRate}bps, {dataBits} bits, Parity: {parity}, StopBits: {stopBits}, LineEnding: '{leDisplay}')...");

            await DisconnectInternalAsync().ConfigureAwait(false);

            var serialTransport = new SerialLightingTransport(readTimeoutMs, writeTimeoutMs, lineEnding, dtrEnable, rtsEnable, _controllerType);
            await serialTransport.ConnectAsync(portName, baudRate, parity, dataBits, stopBits, cancellationToken).ConfigureAwait(false);
            _transport = serialTransport;
            ActivePortName = portName;
            ActiveBaudRate = baudRate;

            ConnectionState = LightingConnectionState.Connected;

            // Probe / Read current state from controller if enabled
            if (autoReadState)
            {
                var probeResult = await ReadAllParametersAsync(cancellationToken).ConfigureAwait(false);
                if (!probeResult.IsSuccess && probeResult.ErrorCode == "TIMEOUT")
                {
                    // Cổng COM mở được nhưng thiết bị không phản hồi (chưa cắm cáp / tắt nguồn)
                    var errMsg = $"Không nhận được phản hồi từ cổng {portName} sau {readTimeoutMs}ms. Hãy kiểm tra kết nối cáp RS-232, nguồn bộ điều khiển và cài đặt cổng COM.";
                    Log("WARN", errMsg);
                    LastError = errMsg;
                    ConnectionState = LightingConnectionState.Error;
                    await DisconnectInternalAsync().ConfigureAwait(false);
                    OnError?.Invoke(this, errMsg);
                    return;
                }
            }

            Log("INFO", $"Connected to Serial {portName} successfully.");
        }
        catch (Exception ex)
        {
            ConnectionState = LightingConnectionState.Error;
            LastError = $"Không thể mở cổng {portName}: {ex.Message}";
            Log("ERROR", LastError);
            await DisconnectInternalAsync().ConfigureAwait(false);
            OnError?.Invoke(this, LastError);
        }
    }

    /// <summary>Disconnect from the Lighting Controller.</summary>
    public async Task DisconnectAsync()
    {
        Log("INFO", "Disconnecting...");
        await DisconnectInternalAsync().ConfigureAwait(false);
        ConnectionState = LightingConnectionState.Disconnected;
        Log("INFO", "Disconnected.");
    }

    /// <summary>
    /// Gắn trực tiếp transport (mock hoặc custom) phục vụ cho kiểm thử và chẩn đoán.
    /// </summary>
    public void AttachTransportForTesting(ILightingTransport transport)
    {
        if (transport is IProtocolAwareLightingTransport aware)
        {
            aware.ControllerType = _controllerType;
        }
        _transport = transport;
        ConnectionState = LightingConnectionState.Connected;
    }

    private async Task DisconnectInternalAsync()
    {
        if (_transport != null)
        {
            try
            {
                await _transport.DisconnectAsync().ConfigureAwait(false);
            }
            catch { /* ignore */ }
            try
            {
                _transport.Dispose();
            }
            catch { /* ignore */ }
            _transport = null;
            ActivePortName = null;
            ActiveBaudRate = 0;
        }
    }

    // =====================================================================
    // Command Execution
    // =====================================================================

    /// <summary>Send a raw command and return parsed result.</summary>
    public async Task<LightingCommandResult> SendCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        if ((!IsConnected && ConnectionState != LightingConnectionState.Connecting) || _transport == null || !_transport.IsConnected)
        {
            return LightingCommandResult.Error("ER", "Not connected");
        }

        try
        {
            Log("TX", command);
            var rawResponse = await _transport.SendAndReceiveAsync(command, cancellationToken).ConfigureAwait(false);
            Log("RX", rawResponse);

            if (string.IsNullOrWhiteSpace(rawResponse))
            {
                var errMsg = "Không nhận được phản hồi từ thiết bị.";
                Log("ERROR", errMsg);
                OnError?.Invoke(this, errMsg);
                return LightingCommandResult.Error("TIMEOUT", errMsg);
            }

            if (rawResponse.StartsWith("[TIMEOUT]", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = rawResponse.Length > 9 ? rawResponse.Substring(9).Trim() : "Quá thời gian chờ phản hồi từ thiết bị.";
                Log("ERROR", errMsg);
                LastError = errMsg;
                OnError?.Invoke(this, errMsg);
                return LightingCommandResult.Error("TIMEOUT", errMsg);
            }

            if (rawResponse.StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = rawResponse.Length > 7 ? rawResponse.Substring(7).Trim() : "Lỗi giao tiếp thiết bị.";
                Log("ERROR", errMsg);
                LastError = errMsg;
                ConnectionState = LightingConnectionState.Error;
                OnError?.Invoke(this, errMsg);
                return LightingCommandResult.Error("COMM_ERROR", errMsg);
            }

            if (rawResponse.StartsWith("[CANCELLED]", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = "Thao tác gửi nhận lệnh đã bị hủy.";
                Log("WARN", errMsg);
                return LightingCommandResult.Error("CANCELLED", errMsg);
            }

            var result = LightingProtocolRouter.ParseResponse(_controllerType, rawResponse);

            if (!result.IsSuccess)
            {
                var errMsg = $"Controller error {result.ErrorCode}: {result.ErrorMessage}";
                Log("ERROR", errMsg);
                OnError?.Invoke(this, errMsg);
            }

            if (result.Data != null)
            {
                if (result.UpdatedChannels != null && result.UpdatedChannels.Count > 0 && _lastKnownState != null)
                {
                    foreach (int chIdx in result.UpdatedChannels)
                    {
                        if (chIdx >= 0 && chIdx < _lastKnownState.Channels.Length && chIdx < result.Data.Channels.Length)
                        {
                            _lastKnownState.Channels[chIdx].IsEnabled = result.Data.Channels[chIdx].IsEnabled;
                            _lastKnownState.Channels[chIdx].Brightness = result.Data.Channels[chIdx].Brightness;
                        }
                    }
                    result.Data = _lastKnownState;
                }
                else
                {
                    _lastKnownState = result.Data;
                }

                OnStateUpdated?.Invoke(this, _lastKnownState);
            }

            return result;
        }
        catch (TimeoutException ex)
        {
            Log("ERROR", $"Timeout: {ex.Message}");
            OnError?.Invoke(this, $"Connection timed out: {ex.Message}");
            return LightingCommandResult.Error("TIMEOUT", ex.Message);
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is System.Net.Sockets.SocketException)
        {
            Log("ERROR", $"Communication error: {ex.Message}");
            ConnectionState = LightingConnectionState.Error;
            OnError?.Invoke(this, $"Communication error: {ex.Message}");
            return LightingCommandResult.Error("COMM_ERROR", ex.Message);
        }
    }

    // =====================================================================
    // Channel Control
    // =====================================================================

    public async Task<LightingCommandResult> SetChannelPowerAsync(int channel, bool on, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            if (channel < 0 || channel >= VilSzLightingProtocol.MaxChannels)
                return LightingCommandResult.Ok("[SKIPPED] VIL-SZ 4CH");

            int br = Math.Clamp(_lastKnownState?.Channels[channel].Brightness ?? 100, 0, 255);
            var vilRes = await SendCommandAsync(VilSzLightingProtocol.BuildSetChannel(channel, br, on), ct).ConfigureAwait(false);
            if (vilRes.IsSuccess)
            {
                _lastKnownState ??= new LightingControllerState();
                _lastKnownState.Channels[channel].IsEnabled = on;
                _lastKnownState.Channels[channel].Brightness = br;
            }
            return vilRes;
        }

        var res = await SendCommandAsync(LightingProtocol.BuildSetChannelPower(channel, on), ct).ConfigureAwait(false);
        if (res.IsSuccess && channel >= 0 && channel < 8)
        {
            _lastKnownState ??= new LightingControllerState();
            _lastKnownState.Channels[channel].IsEnabled = on;
        }
        return res;
    }

    public async Task<LightingCommandResult> SetBrightnessAsync(int channel, int brightness, CancellationToken ct = default)
    {
        int clamped = Math.Clamp(brightness, 0, 255);
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            if (channel < 0 || channel >= VilSzLightingProtocol.MaxChannels)
                return LightingCommandResult.Ok("[SKIPPED] VIL-SZ 4CH");

            bool isEnabled = _lastKnownState?.Channels[channel].IsEnabled ?? false;
            var vilRes = await SendCommandAsync(VilSzLightingProtocol.BuildSetChannel(channel, clamped, isEnabled), ct).ConfigureAwait(false);
            if (vilRes.IsSuccess)
            {
                _lastKnownState ??= new LightingControllerState();
                _lastKnownState.Channels[channel].Brightness = clamped;
                _lastKnownState.Channels[channel].IsEnabled = isEnabled;
            }
            return vilRes;
        }

        var res = await SendCommandAsync(LightingProtocol.BuildSetBrightness(channel, clamped), ct).ConfigureAwait(false);
        if (res.IsSuccess && channel >= 0 && channel < 8)
        {
            _lastKnownState ??= new LightingControllerState();
            _lastKnownState.Channels[channel].Brightness = clamped;
        }
        return res;
    }

    public async Task<LightingCommandResult> SetLightingTimeAsync(int channel, int timeMs, CancellationToken ct = default)
    {
        int clamped = Math.Clamp(timeMs, 1, 999);
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            if (channel >= 0 && channel < VilSzLightingProtocol.MaxChannels)
            {
                _lastKnownState ??= new LightingControllerState();
                _lastKnownState.Channels[channel].LightingTimeMs = clamped;
            }
            Log("INFO", $"VIL-SZ không hỗ trợ chỉnh thời gian sáng qua giao tiếp nối tiếp (bỏ qua CH{channel + 1}={clamped}ms).");
            return LightingCommandResult.Ok("[SKIPPED] VIL-SZ");
        }

        var res = await SendCommandAsync(LightingProtocol.BuildSetLightingTime(channel, clamped), ct).ConfigureAwait(false);
        if (res.IsSuccess && channel >= 0 && channel < 8)
        {
            _lastKnownState ??= new LightingControllerState();
            _lastKnownState.Channels[channel].LightingTimeMs = clamped;
        }
        return res;
    }

    /// <summary>Tắt toàn bộ các kênh đèn.</summary>
    public async Task<LightingCommandResult> TurnOffAllChannelsAsync(int channelCount = 8, CancellationToken ct = default)
    {
        int limit = Math.Min(Math.Max(channelCount, 1), MaxChannels);
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            var list = new List<LightingChannelState>(limit);
            for (int ch = 0; ch < limit; ch++)
            {
                int br = Math.Clamp(_lastKnownState?.Channels[ch].Brightness ?? 100, 0, 255);
                list.Add(new LightingChannelState
                {
                    ChannelIndex = ch,
                    IsEnabled = false,
                    Brightness = br,
                    LightingTimeMs = _lastKnownState?.Channels[ch].LightingTimeMs ?? 100
                });
            }
            return await ApplyChannelsBatchAsync(list, includeLightingTime: false, ct).ConfigureAwait(false);
        }

        for (int ch = 0; ch < limit; ch++)
        {
            try
            {
                await SetChannelPowerAsync(ch, false, ct).ConfigureAwait(false);
            }
            catch
            {
                // ignore per-channel error on exit
            }
        }
        return LightingCommandResult.Ok("+OK");
    }

    public Task<LightingCommandResult> SetTriggerModeAsync(LightingTriggerMode mode, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return Task.FromResult(LightingCommandResult.Error("UNSUPPORTED", "Bộ điều khiển VIL-SZ chỉnh chế độ H/L bằng công tắc gạt vật lý."));

        return SendCommandAsync(LightingProtocol.BuildSetTriggerMode(mode), ct);
    }

    /// <summary>Apply multiple settings for a single channel in one command.</summary>
    public async Task<LightingCommandResult> ApplyChannelSettingsAsync(int channel, bool? on = null, int? brightness = null, int? timeMs = null, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            if (channel < 0 || channel >= VilSzLightingProtocol.MaxChannels)
                return LightingCommandResult.Ok("[SKIPPED] VIL-SZ 4CH");

            bool effectiveOn = on ?? (_lastKnownState?.Channels[channel].IsEnabled ?? false);
            int effectiveBr = Math.Clamp(brightness ?? (_lastKnownState?.Channels[channel].Brightness ?? 100), 0, 255);
            var res = await SendCommandAsync(VilSzLightingProtocol.BuildSetChannel(channel, effectiveBr, effectiveOn), ct).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                _lastKnownState ??= new LightingControllerState();
                _lastKnownState.Channels[channel].IsEnabled = effectiveOn;
                _lastKnownState.Channels[channel].Brightness = effectiveBr;
            }
            return res;
        }

        return await SendCommandAsync(LightingProtocol.BuildChannelConfig(channel, on, brightness, timeMs), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Áp dụng đồng bộ danh sách kênh đèn theo đúng giao thức của bộ điều khiển đang chọn.
    /// Tự động bỏ qua kênh vượt quá MaxChannels (tương thích Job cũ 8 kênh trên VIL-SZ 4 kênh).
    /// </summary>
    public async Task<LightingCommandResult> ApplyChannelsBatchAsync(
        IReadOnlyList<LightingChannelState> channels,
        bool includeLightingTime = false,
        CancellationToken ct = default)
    {
        if (channels == null || channels.Count == 0)
            return LightingCommandResult.Ok("+OK");

        int maxCh = MaxChannels;
        var filtered = new List<LightingChannelState>();
        foreach (var ch in channels)
        {
            if (ch != null && ch.ChannelIndex >= 0 && ch.ChannelIndex < maxCh)
            {
                filtered.Add(ch);
            }
        }

        if (filtered.Count == 0)
            return LightingCommandResult.Ok("+OK");

        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            var batchItems = new List<(int ChannelIndex, int Brightness, bool On)>(filtered.Count);
            foreach (var ch in filtered)
            {
                batchItems.Add((ch.ChannelIndex, Math.Clamp(ch.Brightness, 0, 255), ch.IsEnabled));
            }

            var batchCmd = VilSzLightingProtocol.BuildSetChannelsBatch(batchItems);
            var batchRes = await SendCommandAsync(batchCmd, ct).ConfigureAwait(false);
            if (batchRes.IsSuccess)
            {
                _lastKnownState ??= new LightingControllerState();
                foreach (var (chIdx, br, on) in batchItems)
                {
                    _lastKnownState.Channels[chIdx].IsEnabled = on;
                    _lastKnownState.Channels[chIdx].Brightness = br;
                }
                return batchRes;
            }

            // Fallback gửi từng kênh nếu thiết bị không nhận lệnh gộp dài hoặc gặp nhiễu khung
            if (batchRes.ErrorCode == "WRONG" && batchItems.Count > 1)
            {
                foreach (var (chIdx, br, on) in batchItems)
                {
                    var singleRes = await SendCommandAsync(VilSzLightingProtocol.BuildSetChannel(chIdx, br, on), ct).ConfigureAwait(false);
                    if (!singleRes.IsSuccess)
                    {
                        return singleRes;
                    }
                    _lastKnownState ??= new LightingControllerState();
                    _lastKnownState.Channels[chIdx].IsEnabled = on;
                    _lastKnownState.Channels[chIdx].Brightness = br;
                }
                return LightingCommandResult.Ok("RIGHT");
            }

            return batchRes;
        }

        foreach (var ch in filtered)
        {
            var pwrRes = await SetChannelPowerAsync(ch.ChannelIndex, ch.IsEnabled, ct).ConfigureAwait(false);
            if (!pwrRes.IsSuccess)
                return pwrRes;

            if (ch.IsEnabled)
            {
                var brRes = await SetBrightnessAsync(ch.ChannelIndex, Math.Clamp(ch.Brightness, 0, 255), ct).ConfigureAwait(false);
                if (!brRes.IsSuccess)
                    return brRes;

                if (includeLightingTime)
                {
                    var tmRes = await SetLightingTimeAsync(ch.ChannelIndex, Math.Clamp(ch.LightingTimeMs, 1, 999), ct).ConfigureAwait(false);
                    if (!tmRes.IsSuccess)
                        return tmRes;
                }
            }
        }

        return LightingCommandResult.Ok("+OK");
    }

    /// <summary>Áp dụng cấu hình đèn của một Job xuống bộ điều khiển (tương thích ngược Job 4/8 kênh).</summary>
    public Task<LightingCommandResult> ApplyJobLightingAsync(
        JobLightingParameters? jobParams,
        bool includeLightingTime = false,
        CancellationToken ct = default)
    {
        if (jobParams == null || !jobParams.Enabled || jobParams.Channels == null || jobParams.Channels.Count == 0)
            return Task.FromResult(LightingCommandResult.Ok("+OK"));

        int requestedCount = jobParams.ChannelCount == 8 ? 8 : 4;
        int limit = Math.Min(requestedCount, Math.Min(jobParams.Channels.Count, MaxChannels));
        var list = new List<LightingChannelState>(limit);
        for (int i = 0; i < limit; i++)
        {
            var ch = jobParams.Channels[i];
            list.Add(new LightingChannelState
            {
                ChannelIndex = ch.ChannelIndex,
                IsEnabled = ch.IsEnabled,
                Brightness = Math.Clamp(ch.Brightness, 0, 255),
                LightingTimeMs = Math.Clamp(ch.LightingTimeMs, 1, 999)
            });
        }

        return ApplyChannelsBatchAsync(list, includeLightingTime, ct);
    }

    /// <summary>Áp dụng cấu hình đèn khởi động từ GlobalAppSettings.</summary>
    public Task<LightingCommandResult> ApplyStartupChannelsAsync(
        IReadOnlyList<LightingStartupChannelSettings>? channels,
        int channelCount,
        CancellationToken ct = default)
    {
        if (channels == null || channels.Count == 0)
            return Task.FromResult(LightingCommandResult.Ok("+OK"));

        int requestedCount = channelCount == 8 ? 8 : 4;
        int limit = Math.Min(requestedCount, Math.Min(channels.Count, MaxChannels));
        var list = new List<LightingChannelState>(limit);
        for (int i = 0; i < limit; i++)
        {
            var ch = channels[i];
            list.Add(new LightingChannelState
            {
                ChannelIndex = ch.ChannelIndex,
                IsEnabled = ch.IsEnabled,
                Brightness = Math.Clamp(ch.Brightness, 0, 255),
                LightingTimeMs = Math.Clamp(ch.LightingTimeMs, 1, 999)
            });
        }

        return ApplyChannelsBatchAsync(list, includeLightingTime: false, ct);
    }

    /// <summary>Read parameters for a specific channel.</summary>
    public Task<LightingCommandResult> ReadChannelAsync(int channel, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return SendCommandAsync(VilSzLightingProtocol.BuildReadChannel(channel), ct);

        return SendCommandAsync(LightingProtocol.BuildReadChannel(channel), ct);
    }

    /// <summary>Read all parameters from the controller.</summary>
    public Task<LightingCommandResult> ReadAllParametersAsync(CancellationToken ct = default)
        => ReadAllParametersAsync(channelCount: MaxChannels, ct);

    /// <summary>Read all parameters from the controller with specified channel count for fallback.</summary>
    public async Task<LightingCommandResult> ReadAllParametersAsync(int channelCount, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
        {
            var result = await SendCommandAsync(VilSzLightingProtocol.BuildReadAll(), ct).ConfigureAwait(false);
            if (result.IsSuccess && result.Data != null)
            {
                return result;
            }

            int limit = Math.Clamp(channelCount, 1, VilSzLightingProtocol.MaxChannels);
            var compositeState = _lastKnownState ?? new LightingControllerState();
            bool anySuccess = false;
            for (int ch = 0; ch < limit; ch++)
            {
                var chResult = await SendCommandAsync(VilSzLightingProtocol.BuildReadChannel(ch), ct).ConfigureAwait(false);
                if (chResult.IsSuccess && chResult.Data != null)
                {
                    anySuccess = true;
                    compositeState.Channels[ch].IsEnabled = chResult.Data.Channels[ch].IsEnabled;
                    compositeState.Channels[ch].Brightness = chResult.Data.Channels[ch].Brightness;
                }
            }

            if (anySuccess)
            {
                _lastKnownState = compositeState;
                OnStateUpdated?.Invoke(this, compositeState);
                return LightingCommandResult.WithData(compositeState, "RIGHT");
            }

            return result;
        }

        var stdResult = await SendCommandAsync(LightingProtocol.BuildReadAll(), ct).ConfigureAwait(false);
        if (stdResult.IsSuccess && stdResult.Data != null)
        {
            return stdResult;
        }

        // Fallback: If RD=9999 didn't return channel data, read per-channel RD=0..channelCount-1
        var stdCompositeState = _lastKnownState ?? new LightingControllerState();
        bool stdAnySuccess = false;
        for (int ch = 0; ch < channelCount && ch < 8; ch++)
        {
            var chResult = await SendCommandAsync(LightingProtocol.BuildReadChannel(ch), ct).ConfigureAwait(false);
            if (chResult.IsSuccess && chResult.Data != null)
            {
                stdAnySuccess = true;
                stdCompositeState.Channels[ch] = chResult.Data.Channels[ch];
            }
        }

        if (stdAnySuccess)
        {
            _lastKnownState = stdCompositeState;
            OnStateUpdated?.Invoke(this, stdCompositeState);
            return LightingCommandResult.WithData(stdCompositeState, "+OK");
        }

        return stdResult;
    }

    // =====================================================================
    // Configuration
    // =====================================================================

    public Task<LightingCommandResult> SaveConfigAsync(CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return Task.FromResult(LightingCommandResult.Error("UNSUPPORTED", "VIL-SZ lưu cấu hình bằng cách nhấn giữ đồng thời + và - trong 2 giây."));

        return SendCommandAsync(LightingProtocol.BuildSave(), ct);
    }

    public Task<LightingCommandResult> RestoreFactoryDefaultsAsync(CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return Task.FromResult(LightingCommandResult.Error("UNSUPPORTED", "VIL-SZ khôi phục mặc định bằng cách nhấn giữ phím CH trong 5 giây."));

        return SendCommandAsync(LightingProtocol.BuildFactoryReset(), ct);
    }

    public Task<LightingCommandResult> SetLockAsync(bool locked, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return Task.FromResult(LightingCommandResult.Error("UNSUPPORTED", "VIL-SZ khóa/mở khóa màn hình bằng cách nhấn giữ đồng thời + và - trong 2 giây."));

        return SendCommandAsync(LightingProtocol.BuildSetLock(locked), ct);
    }

    public Task<LightingCommandResult> SetNetworkConfigAsync(
        LightingNetworkMode mode, string ip, string subnet, string gateway, int localPort,
        string? destIp = null, int? destPort = null, CancellationToken ct = default)
    {
        if (_controllerType == LightingControllerType.VilSz4Ch)
            return Task.FromResult(LightingCommandResult.Error("UNSUPPORTED", "Bộ điều khiển VIL-SZ không hỗ trợ cấu hình IP qua tập lệnh SW/SR."));

        return SendCommandAsync(LightingProtocol.BuildNetworkConfig(mode, ip, subnet, gateway, localPort, destIp, destPort), ct);
    }

    // =====================================================================
    // Logging
    // =====================================================================

    private void Log(string level, string message)
    {
        var entry = new LightingLogEntry
        {
            Timestamp = DateTime.Now,
            Level = level,
            Message = message
        };

        _logs.Enqueue(entry);
        while (_logs.Count > MaxLogCount)
            _logs.TryDequeue(out _);

        OnLogAdded?.Invoke(this, entry);
    }

    public void ClearLogs()
    {
        while (_logs.TryDequeue(out _)) { }
    }

    // =====================================================================
    // Dispose
    // =====================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            DisconnectInternalAsync().GetAwaiter().GetResult();
        }
        catch { /* ignore on shutdown */ }
    }
}
