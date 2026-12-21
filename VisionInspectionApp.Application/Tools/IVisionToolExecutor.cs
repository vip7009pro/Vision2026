using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Tools;

/// <summary>
/// Hợp đồng thực thi Plugin cho một Vision Tool trong pipeline kiểm tra.
/// Hỗ trợ đăng ký theo giai đoạn (Stage) & thứ tự (Order), kiểm tra điều kiện chạy,
/// thực thi và điền kết quả mặc định khi Origin thất bại (short-circuit).
/// </summary>
public interface IVisionToolExecutor
{
    string ToolType { get; }
    VisionToolExecutionStage Stage { get; }
    int Order { get; }
    bool CanExecute(VisionConfig config);
    void PopulateOriginFailed(VisionConfig config, InspectionResult result);
}
