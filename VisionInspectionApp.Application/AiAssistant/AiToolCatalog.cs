using System.Collections.Generic;
using System.Linq;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Danh mục duy nhất (Single Source of Truth) gồm 20 công cụ tự động hóa biên tập Job
/// dùng chung cho cả In-App AI Assistant Chat và External MCP Server.
/// </summary>
public static class AiToolCatalog
{
    public static IReadOnlyList<AiToolDefinition> All { get; } = new List<AiToolDefinition>
    {
        new()
        {
            Name = "get_job_state",
            Category = "Read",
            Description = "Lấy trạng thái tổng quan của Job hiện tại: filePath, productCode, pixelsPerMm, stopPoint, stepSize, stopEa, isMultiCamera, danh sách nodes (id, type, refName, x, y, ports, trạng thái OK/NG, timing), edges, imageSources, và tóm tắt lần chạy gần nhất.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {},
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "list_available_tools",
            Category = "Read",
            Description = "Liệt kê tất cả các Vision Tool hỗ trợ trong Vision2026 (canonical toolType, displayName, category, aliases) để chọn đúng toolType khi gọi add_node hoặc get_tool_schema.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "category": { "type": "string", "description": "Tùy chọn lọc theo nhóm (Source, Preprocess, Alignment, Geometry, Measurement, Inspection, Identification, Logic, Output, PLC, Database)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "get_tool_schema",
            Category = "Read",
            Description = "Trả về cấu trúc thuộc tính chi tiết (tên trường, kiểu dữ liệu, giá trị enum hợp lệ, mặc định) của một loại Vision Tool để truyền patch chính xác vào update_node_config hoặc add_node.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "toolType": { "type": "string", "description": "Loại tool (ví dụ: Origin, Preprocess, BlobDetection, ObjectCounting, OCR, CodeDetection, SurfaceCompare, ContourCompare, Line, Caliper, CircleFinder, Distance, ImageSource, ImageOutput, Condition)." }
                  },
                  "required": ["toolType"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "get_node_config",
            Category = "Read",
            Description = "Đọc toàn bộ JSON cấu hình hiện tại của một node (ROI, ngưỡng, thuật toán, spec min/max, template path) cùng vị trí và các cạnh nối vào/ra.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "Tên RefName của node (ví dụ: Origin, CAM1, Blob1)." },
                    "nodeId": { "type": "string", "description": "ID của node (tùy chọn nếu đã có refName)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "get_source_image",
            Category = "Read",
            Description = "Lấy ảnh nguồn hiện tại (hoặc ảnh sau Preprocess) dưới dạng ảnh JPEG kèm lưới tọa độ pixel theo kích thước ảnh gốc để AI quan sát trực tiếp vị trí vật thể, ROI và định vị tọa độ.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "nodeName": { "type": "string", "description": "Tên node nguồn ảnh hoặc tool cần xem ảnh (bỏ trống sẽ lấy ImageSource đầu tiên)." },
                    "afterPreprocess": { "type": "boolean", "description": "Nếu true sẽ trả ảnh sau khi qua bước Preprocess." },
                    "overlayGrid": { "type": "boolean", "description": "Vẽ lưới tọa độ pixel gốc lên ảnh (mặc định true)." },
                    "includeCurrentOverlays": { "type": "boolean", "description": "Vẽ kèm các khung ROI hiện có trong job lên ảnh (mặc định false)." },
                    "maxDimension": { "type": "integer", "description": "Cạnh dài tối đa của ảnh trả về tính bằng pixel (mặc định 1024, dải 320..2048)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "analyze_image_features",
            Category = "Read",
            Description = "Phân tích đặc trưng ảnh bằng OpenCV: kích thước, độ sáng trung bình/std, ngưỡng Otsu, top blob tối/sáng kèm bounding box/diện tích/độ tròn, đường tròn HoughCircles, đoạn thẳng HoughLinesP và mã QR/Barcode nếu phát hiện.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "nodeName": { "type": "string", "description": "Tên node nguồn ảnh hoặc tool (tùy chọn)." },
                    "roi": {
                      "type": "object",
                      "description": "Vùng ROI cần phân tích sâu (bỏ trống phân tích toàn ảnh).",
                      "properties": {
                        "x": { "type": "integer" },
                        "y": { "type": "integer" },
                        "width": { "type": "integer" },
                        "height": { "type": "integer" }
                      },
                      "required": ["x", "y", "width", "height"]
                    },
                    "afterPreprocess": { "type": "boolean", "description": "Phân tích trên ảnh sau Preprocess nếu true." },
                    "maxBlobs": { "type": "integer", "description": "Số blob tối đa trả về cho mỗi cực tối/sáng (mặc định 20)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "new_job",
            Category = "Write",
            Description = "Tạo Job mới (tùy chọn dựng starter graph gồm CAM1 -> PRE1 -> Origin -> IMG_OUT1) và đặt thông số mã SP, Điểm dừng, Bước nhảy, Stop EA.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "starterGraph": { "type": "boolean", "description": "True để tạo sẵn chuỗi node cơ bản CAM1 -> PRE1 -> Origin -> IMG_OUT1 (mặc định true)." },
                    "productCode": { "type": "string", "description": "Mã sản phẩm (ProductCode)." },
                    "stopPoint": { "type": "integer", "description": "Điểm dừng theo Job (mặc định 8)." },
                    "stepSize": { "type": "integer", "description": "Bước nhảy theo Job (mặc định 1)." },
                    "stopEa": { "type": "integer", "description": "Stop EA dừng cuộn đủ hàng (0 = tắt)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "configure_image_source",
            Category = "Write",
            Description = "Cấu hình node nguồn ảnh (ImageSource): File, Folder, Camera, Url, Pdf hoặc AndroidCamera và tự động nạp ảnh preview vào cache.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "Tên node ImageSource (bỏ trống sẽ lấy node ImageSource đầu tiên)." },
                    "sourceType": { "type": "string", "enum": ["File", "Folder", "Camera", "Url", "Pdf", "AndroidCamera"], "description": "Loại nguồn ảnh." },
                    "filePath": { "type": "string", "description": "Đường dẫn tệp ảnh hoặc PDF khi sourceType là File/Pdf." },
                    "folderPath": { "type": "string", "description": "Đường dẫn thư mục ảnh khi sourceType là Folder." },
                    "cameraIndex": { "type": "integer", "description": "Chỉ số camera khi sourceType là Camera." },
                    "rtspUrl": { "type": "string", "description": "Địa chỉ RTSP/URL khi sourceType là Url hoặc Camera RTSP." }
                  },
                  "required": ["sourceType"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "add_node",
            Category = "Write",
            Description = "Thêm một Vision Tool node mới vào Tool Graph, tùy chọn đặt tên RefName, tọa độ, patch cấu hình ngay và nối dây từ node đầu vào.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "toolType": { "type": "string", "description": "Loại Vision Tool (ví dụ: BlobDetection, ObjectCounting, OCR, CodeDetection, SurfaceCompare, ContourCompare, Line, Caliper, CircleFinder, Distance, Condition, ImageOutput, Preprocess, Point, Origin, BranchOrigin, MasterJudge)." },
                    "refName": { "type": "string", "description": "Tên RefName tùy chọn (để trống hệ thống tự đặt)." },
                    "x": { "type": "number", "description": "Tọa độ X trên Canvas (tùy chọn)." },
                    "y": { "type": "number", "description": "Tọa độ Y trên Canvas (tùy chọn)." },
                    "configPatch": { "type": "object", "description": "Object JSON các thông số muốn gán ngay cho node sau khi tạo (deep-merge)." },
                    "connectFrom": {
                      "type": "array",
                      "description": "Danh sách cạnh nối vào node mới.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "fromNode": { "type": "string" },
                          "fromPort": { "type": "string" },
                          "toPort": { "type": "string" }
                        },
                        "required": ["fromNode"]
                      }
                    }
                  },
                  "required": ["toolType"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "update_node_config",
            Category = "Write",
            Description = "Cập nhật (deep-merge) thông số cấu hình của một node hiện có. Dùng get_tool_schema trước để biết chính xác tên trường và giá trị enum.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "Tên RefName của node cần cập nhật." },
                    "patch": { "type": "object", "description": "Object JSON chứa các trường cần cập nhật (hỗ trợ nested object như searchRoi, templateRoi, settings)." }
                  },
                  "required": ["refName", "patch"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "remove_node",
            Category = "Write",
            Description = "Xóa một node và toàn bộ cạnh nối liên quan khỏi Tool Graph.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "Tên RefName của node cần xóa." }
                  },
                  "required": ["refName"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "connect_nodes",
            Category = "Write",
            Description = "Nối dây từ output port của một node sang input port của node khác (tự chọn port mặc định hợp lệ nếu bỏ trống).",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "fromNode": { "type": "string", "description": "RefName của node nguồn." },
                    "toNode": { "type": "string", "description": "RefName của node đích." },
                    "fromPort": { "type": "string", "description": "Tên port ra (tùy chọn)." },
                    "toPort": { "type": "string", "description": "Tên port vào (tùy chọn)." }
                  },
                  "required": ["fromNode", "toNode"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "disconnect_nodes",
            Category = "Write",
            Description = "Gỡ cạnh nối giữa hai node trên Tool Graph.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "fromNode": { "type": "string" },
                    "toNode": { "type": "string" },
                    "fromPort": { "type": "string" },
                    "toPort": { "type": "string" }
                  },
                  "required": ["fromNode", "toNode"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "teach_template",
            Category = "Write",
            Description = "Cắt và lưu ảnh mẫu (Template) từ ảnh nguồn hiện tại cho các tool yêu cầu dạy mẫu: Origin, BranchOrigin, Point, ObjectCounting, SurfaceCompare, ContourCompare.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "Tên node cần dạy mẫu." },
                    "templateRoi": {
                      "type": "object",
                      "description": "Khung Template ROI tùy chọn (nếu bỏ trống sẽ dùng TemplateRoi hiện tại của node).",
                      "properties": {
                        "x": { "type": "integer" },
                        "y": { "type": "integer" },
                        "width": { "type": "integer" },
                        "height": { "type": "integer" },
                        "angle": { "type": "number" }
                      },
                      "required": ["x", "y", "width", "height"]
                    }
                  },
                  "required": ["refName"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "auto_layout_graph",
            Category = "Write",
            Description = "Tự động sắp xếp gọn gàng toàn bộ node trên Canvas theo luồng trái -> phải (hoặc Swimlane theo nhánh camera nếu là Multi-Camera).",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "fitView": { "type": "boolean", "description": "Tự động căn giữa khung nhìn Canvas (mặc định true)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "run_job",
            Category = "Run",
            Description = "Chạy thử toàn bộ Flow kiểm tra 1 lần trên ảnh nguồn hiện tại và trả về kết quả PASS/NG chi tiết cho từng tool, số liệu đo, lỗi (nếu có) và thời gian thực thi.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "includeDetails": { "type": "boolean", "description": "Bao gồm chi tiết từng tool result (mặc định true)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "set_job_settings",
            Category = "Write",
            Description = "Cập nhật thông số cấp Job: productCode, pixelsPerMm, stopPoint, stepSize, stopEa, globalPreprocess.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "productCode": { "type": "string" },
                    "pixelsPerMm": { "type": "number" },
                    "stopPoint": { "type": "integer" },
                    "stepSize": { "type": "integer" },
                    "stopEa": { "type": "integer" },
                    "globalPreprocess": { "type": "object", "description": "Patch áp dụng cho VisionConfig.Preprocess toàn cục." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "save_job",
            Category = "Write",
            Description = "Lưu Job hiện tại thành file .job (bao gồm config.json và toàn bộ ảnh template).",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "filePath": { "type": "string", "description": "Đường dẫn tệp .job đích (tùy chọn nếu Job đã có đường dẫn)." }
                  },
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "open_job",
            Category = "Write",
            Description = "Mở một tệp .job sẵn có từ đường dẫn trên ổ đĩa.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "filePath": { "type": "string", "description": "Đường dẫn đầy đủ tới tệp .job." }
                  },
                  "required": ["filePath"],
                  "additionalProperties": false
                }
                """
        },
        new()
        {
            Name = "select_node",
            Category = "UI",
            Description = "Chọn một node trên giao diện Tool Editor để người dùng xem nhanh thuộc tính và preview của node đó.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "refName": { "type": "string", "description": "RefName của node cần chọn." }
                  },
                  "required": ["refName"],
                  "additionalProperties": false
                }
                """
        }
    };

    public static AiToolDefinition? Find(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : All.FirstOrDefault(t => string.Equals(t.Name, name, System.StringComparison.OrdinalIgnoreCase));
}
