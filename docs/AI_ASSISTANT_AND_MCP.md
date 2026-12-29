# Hướng Dẫn Sử Dụng AI Assistant & MCP Server (Vision2026)

Vision2026 hỗ trợ biên tập Job kiểm tra thị giác tự động bằng AI theo **2 hình thức** dùng chung cùng một bộ **20 công cụ thao tác trực tiếp** trên `ToolEditor`:

1. **In-App AI Assistant Chat** ngay trong tab **Tool Editor** (có thể tách ra cửa sổ nổi).
2. **External MCP Server** (`VisionInspectionApp.McpServer.exe` qua `stdio` + **Streamable HTTP MCP** tại `http://127.0.0.1:47891/mcp`) để điều khiển từ **Claude Desktop**, **Antigravity**, **Cursor**, **Claude Code**.

---

## 1. Sử dụng AI Assistant bên trong ứng dụng

1. Mở tab **Tool Editor**, tạo **New Job** và chọn nguồn ảnh (`File`, `Folder`, `Camera`, `Pdf`, `Url`, `AndroidCamera`).
2. Bấm nút **🤖 AI Assistant** trên thanh công cụ phía trên.
3. Bấm biểu tượng **⚙** (Cài đặt):
   - Chọn **AI Provider**: Google Gemini, OpenAI / ChatGPT, DeepSeek, OpenRouter, Anthropic Claude, Ollama (Local), hoặc Custom OpenAI-Compatible / OpenAPI.
   - Nhập **API Key** (được mã hóa bằng **Windows DPAPI** tại `%AppData%\Vision2026\ai_assistant_secrets.json`, **không** lưu plaintext trong `global_settings.json`).
   - Bấm **↻ Tải** để lấy danh sách model trực tiếp từ API (hoặc chọn/nhập tay).
   - Bấm **💾 Lưu cài đặt** → **🔌 Test kết nối**.
4. Quay lại khung **Chat**, bật **📷 Tự gửi kèm ảnh nguồn** và mô tả yêu cầu (hoặc chọn 1 trong 5 gợi ý nhanh). AI sẽ tự động phân tích ảnh, thêm tool, nối dây, dạy mẫu `teach_template`, sắp xếp Canvas và chạy `run_job` để kiểm chứng.

---

## 2. Kết nối AI Tool bên ngoài qua MCP Server

Khi mở Vision2026, MCP Bridge Server mặc định tự động chạy tại `http://127.0.0.1:47891` (chỉ loopback nội bộ).

### Cách A: Stdio MCP (khuyên dùng cho Claude Desktop / Antigravity / Cursor)
Trong cửa sổ **AI Assistant → ⚙ → MCP Server**, bấm **📋 Copy Config Stdio** để lấy cấu hình có sẵn đường dẫn thật tới `mcp\VisionInspectionApp.McpServer.exe`:

```json
{
  "mcpServers": {
    "vision2026": {
      "command": "<Đường-dẫn-App>\\mcp\\VisionInspectionApp.McpServer.exe",
      "args": ["--bridge-url", "http://127.0.0.1:47891"]
    }
  }
}
```

### Cách B: Streamable HTTP MCP
```json
{
  "mcpServers": {
    "vision2026": {
      "url": "http://127.0.0.1:47891/mcp"
    }
  }
}
```

*(Nếu bật **Yêu cầu Bearer Auth Token**, cấu hình copy sẵn sẽ tự thêm `--token` hoặc header `Authorization: Bearer <token>`.)*

---

## 3. Danh sách 20 công cụ AI / MCP

| Nhóm | Công cụ | Chức năng |
|---|---|---|
| Đọc & Phân tích | `get_job_state`, `list_available_tools`, `get_tool_schema`, `get_node_config`, `get_source_image`, `analyze_image_features` | Đọc cấu trúc job, schema tool, ảnh nguồn (kèm lưới tọa độ pixel gốc), đặc trưng blob/circle/line/QR |
| Tạo & Biên tập | `new_job`, `configure_image_source`, `add_node`, `update_node_config`, `remove_node`, `connect_nodes`, `disconnect_nodes`, `teach_template`, `auto_layout_graph`, `set_job_settings` | Dựng flow, gán ROI/thông số deep-merge, dạy mẫu template, sắp xếp Canvas |
| Chạy & Lưu | `run_job`, `save_job`, `open_job`, `select_node` | Chạy kiểm tra 1 lần trả về PASS/NG chi tiết, lưu/mở file `.job`, chọn node trên UI |
