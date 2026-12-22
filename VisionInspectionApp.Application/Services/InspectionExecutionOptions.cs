using System;
using VisionInspectionApp.Application.Services;

namespace VisionInspectionApp.Application;

/// <summary>
/// Tùy chọn điều khiển thực thi cho một lượt <see cref="IInspectionService.Inspect"/>.
/// Cho phép tối ưu hóa khi chạy liên tục tốc độ cao (tắt nén ảnh debug, tắt tracking nối tiếp,
/// hoãn các side-effect không an toàn song song ra bước Commit theo thứ tự FIFO).
/// </summary>
public sealed class InspectionExecutionOptions
{
    public static InspectionExecutionOptions Default { get; } = new();

    /// <summary>
    /// Có nén các ảnh debug PNG (Template/Current/RawDiff/MorphedDiff) trong SurfaceCompare hay không.
    /// </summary>
    public bool CaptureDebugImages { get; init; } = true;

    /// <summary>
    /// Ghi đè số lượng tool nặng chạy đồng thời trong một lượt Inspect (null = tự động theo cấu hình).
    /// </summary>
    public int? MaxConcurrentHeavyToolsOverride { get; init; }

    /// <summary>
    /// Cho phép dùng Static RAM Cache cho ảnh template Origin/Point.
    /// </summary>
    public bool EnableStaticTemplateCache { get; init; } = true;

    /// <summary>
    /// Cho phép đọc/ghi Guided ROI tracking giữa các frame liên tiếp (chỉ an toàn khi chạy 1 worker).
    /// </summary>
    public bool EnableTracking { get; init; } = true;

    /// <summary>
    /// Hoãn thực thi PLC/DB AfterFlow ra bước Commit theo thứ tự FIFO (dùng cho chế độ Multi-Worker).
    /// </summary>
    public bool DeferPostFlowSideEffects { get; init; } = false;

    /// <summary>
    /// Ngữ cảnh phiên kiểm tra hiện tại dùng để tổ chức thư mục lưu ảnh theo ProductName/Ngày/Phiên.
    /// </summary>
    public ImageOutputSessionContext? SessionContext { get; init; }

    /// <summary>
    /// Delegate động trả về ngữ cảnh phiên hiện tại (ưu tiên dùng khi chạy liên tục để tự cập nhật nếu tách phiên giữa chừng).
    /// </summary>
    public Func<ImageOutputSessionContext?>? SessionContextProvider { get; init; }

    /// <summary>
    /// Tên thư mục con theo nhánh camera (chỉ truyền khi chạy Multi-Camera để tách riêng ảnh lưu từng camera).
    /// </summary>
    public string? CameraBranchFolderName { get; init; }

    public ImageOutputSessionContext? ResolveSessionContext()
        => SessionContextProvider?.Invoke() ?? SessionContext;
}
