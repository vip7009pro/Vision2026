using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class ToolEditorViewModel
{
    private int _jobStopEa = VisionConfig.DefaultStopEa;

    /// <summary>
    /// Số lượng OK dừng cuộn đủ hàng (lưu riêng theo từng Job).
    /// 0 = chưa cài / không giới hạn (tương thích ngược file .job cũ không có trường StopEa -> không dừng máy).
    /// </summary>
    public int JobStopEa
    {
        get => _jobStopEa;
        set
        {
            int clamped = Math.Max(0, value);
            if (SetProperty(ref _jobStopEa, clamped))
            {
                if (_config != null && _config.StopEa != clamped)
                {
                    _config.StopEa = clamped;
                    RequestAutoSave();
                }
            }
        }
    }

    [ObservableProperty]
    private bool _isStopEaPopupVisible;

    [ObservableProperty]
    private string _stopEaPopupMessage = "Cuộn đã đủ hàng";

    [ObservableProperty]
    private string _stopEaPopupDetailText = string.Empty;

    [ObservableProperty]
    private string _stopEaPopupStatusNote = string.Empty;

    private int _stopEaTriggeredForCurrentCycle;
    private int _isConfirmingStopEa;

    internal Task<bool>? LastStopEaPulseTask { get; private set; }

    public bool IsStopEaFeatureEnabled => _handshakeStateMachine?.EnableStopEa ?? false;

    private string BuildStopEaStatusNote()
    {
        if (_handshakeStateMachine == null || !_handshakeStateMachine.IsEnabled)
        {
            return "Chế độ Handshake đang tắt — bấm OK để reset hàng đợi và tiếp tục.";
        }

        string? pulseTag = _handshakeStateMachine.GetEffectiveStopEaPulseTag();
        string? resetTag = _handshakeStateMachine.GetEffectiveResetQueueTag();
        bool connected = _plcManagerService?.IsPlcConnected(_handshakeStateMachine.PlcId) ?? false;

        if (!connected)
        {
            return "PLC đang offline — bấm OK để reset hàng đợi trên phần mềm.";
        }

        string pulseInfo = string.IsNullOrEmpty(pulseTag)
            ? "chưa cài tag xung đủ hàng"
            : $"đã gửi xung đủ hàng ({pulseTag})";
        string resetInfo = string.IsNullOrEmpty(resetTag)
            ? "chưa cài tag Reset Queue"
            : $"sẽ gửi xung Reset Queue ({resetTag})";

        return $"PLC ({_handshakeStateMachine.PlcId}): {pulseInfo}. Bấm OK để tắt thông báo và {resetInfo}.";
    }

    private void DispatchStopEaUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }

    /// <summary>
    /// Kiểm tra Tổng OK hiện tại đã đạt ngưỡng Stop EA của Job hay chưa.
    /// Chỉ kích hoạt khi tính năng Stop EA đang BẬT trong Bắt tay 24/7 và JobStopEa &gt; 0.
    /// Chốt nguyên tử đảm bảo mỗi chu kỳ cuộn chỉ hiện popup và phát xung đúng 1 lần.
    /// </summary>
    internal bool TryHandleStopEaReached(int currentOkCount)
    {
        if (!IsStopEaFeatureEnabled)
        {
            return false;
        }

        int targetStopEa = JobStopEa;
        if (targetStopEa <= 0 || currentOkCount < targetStopEa)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _stopEaTriggeredForCurrentCycle, 1, 0) != 0)
        {
            return false;
        }

        LastStopEaPulseTask = DispatchStopEaPulseAsync(currentOkCount, targetStopEa);

        string detail = $"Tổng OK đã đạt: {currentOkCount:N0} / {targetStopEa:N0} EA";
        string note = BuildStopEaStatusNote();
        DispatchStopEaUi(() =>
        {
            StopEaPopupMessage = "Cuộn đã đủ hàng";
            StopEaPopupDetailText = detail;
            StopEaPopupStatusNote = note;
            IsStopEaPopupVisible = true;
        });

        return true;
    }

    private async Task<bool> DispatchStopEaPulseAsync(int currentOkCount, int targetStopEa)
    {
        try
        {
            if (_handshakeStateMachine == null)
            {
                DispatchStopEaUi(() =>
                {
                    StatusBarText = $"📦 Cuộn đã đủ hàng ({currentOkCount:N0}/{targetStopEa:N0} OK).";
                });
                return false;
            }

            if (!_handshakeStateMachine.CanSendStopEaPulse())
            {
                string reason = !_handshakeStateMachine.IsEnabled
                    ? "Handshake đang tắt"
                    : string.IsNullOrEmpty(_handshakeStateMachine.GetEffectiveStopEaPulseTag())
                        ? "chưa cài địa chỉ xung đủ hàng"
                        : "PLC chưa kết nối";
                DispatchStopEaUi(() =>
                {
                    StatusBarText = $"📦 Cuộn đã đủ hàng ({currentOkCount:N0}/{targetStopEa:N0} OK) — không gửi xung ({reason}).";
                });
                return false;
            }

            string? tag = _handshakeStateMachine.GetEffectiveStopEaPulseTag();
            bool sent = await _handshakeStateMachine.SendStopEaPulseAsync().ConfigureAwait(false);
            DispatchStopEaUi(() =>
            {
                StatusBarText = sent
                    ? $"📦 Cuộn đã đủ hàng ({currentOkCount:N0}/{targetStopEa:N0} OK) — đã gửi xung đủ hàng qua tag '{tag}' xuống PLC."
                    : $"📦 Cuộn đã đủ hàng ({currentOkCount:N0}/{targetStopEa:N0} OK) — gửi xung đủ hàng qua tag '{tag}' thất bại.";
            });
            return sent;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[StopEA] DispatchStopEaPulseAsync error: {ex.Message}");
            DispatchStopEaUi(() =>
            {
                StatusBarText = $"📦 Cuộn đã đủ hàng ({currentOkCount:N0}/{targetStopEa:N0} OK) — lỗi gửi xung: {ex.Message}";
            });
            return false;
        }
    }

    [RelayCommand]
    private Task ConfirmStopEaReachedAsync() => ConfirmStopEaReachedCoreAsync();

    /// <summary>
    /// Xử lý khi người vận hành bấm OK trên popup "Cuộn đã đủ hàng":
    /// tắt popup, mở lại chốt chu kỳ và gửi xung Reset Queue xuống PLC (giữ nguyên chạy liên tục).
    /// </summary>
    internal async Task<bool> ConfirmStopEaReachedCoreAsync()
    {
        if (Interlocked.CompareExchange(ref _isConfirmingStopEa, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            IsStopEaPopupVisible = false;
            Interlocked.Exchange(ref _stopEaTriggeredForCurrentCycle, 0);
            return await ExecuteResetSessionAndQueueCoreAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _isConfirmingStopEa, 0);
        }
    }

    internal void ResetStopEaCycleState()
    {
        Interlocked.Exchange(ref _stopEaTriggeredForCurrentCycle, 0);
        if (IsStopEaPopupVisible)
        {
            DispatchStopEaUi(() => IsStopEaPopupVisible = false);
        }
    }
}
