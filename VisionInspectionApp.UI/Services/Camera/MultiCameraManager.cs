using OpenCvSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.Services.Camera;

/// <summary>
/// Quản lý đồng thời nhiều phiên camera vật lý / giả lập (Multi-Camera Manager).
/// Hỗ trợ khóa camera ổn định theo SerialNumber -> IP -> MAC -> UserDefinedName -> CameraIndex.
/// </summary>
public sealed class MultiCameraManager : IDisposable
{
    private readonly ConcurrentDictionary<string, CameraChannelSession> _channels = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event EventHandler<(string CameraKey, Mat Frame)>? FrameCaptured;
    public event EventHandler<(string CameraKey, string Error)>? ErrorOccurred;

    public IReadOnlyCollection<CameraChannelSession> Channels => _channels.Values.ToList();

    public CameraChannelSession GetOrCreateChannel(string cameraKey, string? cameraSlotId = null)
    {
        string key = string.IsNullOrWhiteSpace(cameraKey) ? (cameraSlotId ?? "CAM1") : cameraKey;
        return _channels.GetOrAdd(key, k =>
        {
            var session = new CameraChannelSession(k, cameraSlotId ?? k);
            session.FrameCaptured += (s, e) => FrameCaptured?.Invoke(this, e);
            session.ErrorOccurred += (s, e) => ErrorOccurred?.Invoke(this, e);
            return session;
        });
    }

    public bool TryGetChannel(string cameraKey, out CameraChannelSession session)
        => _channels.TryGetValue(cameraKey, out session!);

    public static CameraDeviceInfo? MatchDevice(ImageSourceDefinition source, IReadOnlyList<CameraDeviceInfo> availableDevices)
    {
        if (source == null || availableDevices == null || availableDevices.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(source.CameraSerialNumber))
        {
            var bySerial = availableDevices.FirstOrDefault(d =>
                string.Equals(d.SerialNumber, source.CameraSerialNumber, StringComparison.OrdinalIgnoreCase));
            if (bySerial != null) return bySerial;
        }

        if (!string.IsNullOrWhiteSpace(source.CameraIpAddress))
        {
            var byIp = availableDevices.FirstOrDefault(d =>
                string.Equals(d.IpAddress, source.CameraIpAddress, StringComparison.OrdinalIgnoreCase));
            if (byIp != null) return byIp;
        }

        if (!string.IsNullOrWhiteSpace(source.CameraMacAddress))
        {
            var byMac = availableDevices.FirstOrDefault(d =>
                string.Equals(d.MacAddress, source.CameraMacAddress, StringComparison.OrdinalIgnoreCase));
            if (byMac != null) return byMac;
        }

        if (!string.IsNullOrWhiteSpace(source.CameraUserDefinedName))
        {
            var byUser = availableDevices.FirstOrDefault(d =>
                string.Equals(d.UserDefinedName, source.CameraUserDefinedName, StringComparison.OrdinalIgnoreCase));
            if (byUser != null) return byUser;
        }

        return availableDevices.FirstOrDefault(d => d.Index == source.CameraIndex)
               ?? availableDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Simulator);
    }

    public async Task<bool> EnsureChannelConnectedAsync(
        ImageSourceDefinition source,
        IReadOnlyList<CameraDeviceInfo>? availableDevices = null,
        CameraParameters? parameters = null,
        CancellationToken ct = default)
    {
        if (_disposed || source == null) return false;
        var session = GetOrCreateChannel(source.Name, source.CameraSlotId);
        if (session.IsConnected) return true;

        var devices = availableDevices ?? CameraDriverFactory.ScanAllDevices();
        var matched = MatchDevice(source, devices);
        if (matched == null) return false;

        return await session.ConnectAsync(matched, parameters, ct).ConfigureAwait(false);
    }

    public async Task<bool> PrepareContinuousCaptureAllAsync(
        IEnumerable<ImageSourceDefinition> sources,
        MultiCameraSyncConfig syncConfig,
        CancellationToken ct = default)
    {
        if (_disposed) return false;
        var activeSources = sources.Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name)).ToList();
        if (activeSources.Count == 0) return false;

        var tasks = activeSources.Select(async src =>
        {
            var ch = GetOrCreateChannel(src.Name, src.CameraSlotId);
            if (!ch.IsConnected) return false;
            return await ch.PrepareAndStartGrabbingAsync(
                syncConfig?.SyncMode ?? MultiCameraSyncMode.HardwareLineParallel,
                syncConfig?.HardwareTriggerLine ?? "Line0",
                ct).ConfigureAwait(false);
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.All(ok => ok);
    }

    public async Task<bool> TriggerAllSoftwareAsync(IEnumerable<string>? cameraKeys = null, CancellationToken ct = default)
    {
        if (_disposed) return false;
        var targets = cameraKeys == null
            ? _channels.Values.Where(c => c.IsConnected).ToList()
            : cameraKeys
                .Select(k => _channels.TryGetValue(k, out var c) ? c : null)
                .Where(c => c != null && c.IsConnected)
                .Cast<CameraChannelSession>()
                .ToList();

        if (targets.Count == 0) return false;
        var results = await Task.WhenAll(targets.Select(c => c.ExecuteSoftwareTriggerAsync(ct))).ConfigureAwait(false);
        return results.All(ok => ok);
    }

    public async Task<Dictionary<string, Mat>> CaptureSingleAllAsync(
        IEnumerable<string> cameraKeys,
        int timeoutMs = 1000,
        CancellationToken ct = default)
    {
        var output = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
        if (_disposed) return output;

        var list = cameraKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tasks = list.Select(async key =>
        {
            if (_channels.TryGetValue(key, out var ch) && ch.IsConnected)
            {
                var frame = await ch.GrabFrameAsync(timeoutMs, ct).ConfigureAwait(false);
                return (key, frame);
            }
            return (key, (Mat?)null);
        });

        foreach (var (key, frame) in await Task.WhenAll(tasks).ConfigureAwait(false))
        {
            if (frame != null && !frame.Empty())
            {
                output[key] = frame;
            }
            else
            {
                frame?.Dispose();
            }
        }
        return output;
    }

    public async Task StopContinuousCaptureAllAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await Task.WhenAll(_channels.Values.Select(c => c.StopGrabbingAsync(ct))).ConfigureAwait(false);
    }

    public async Task DisconnectAllAsync()
    {
        if (_disposed) return;
        await Task.WhenAll(_channels.Values.Select(c => c.DisconnectAsync())).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var ch in _channels.Values)
        {
            try { ch.Dispose(); } catch { }
        }
        _channels.Clear();
    }
}
