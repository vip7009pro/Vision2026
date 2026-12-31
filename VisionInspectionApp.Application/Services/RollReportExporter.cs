using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Dịch vụ xuất báo cáo chất lượng cuộn sản phẩm theo số thứ tự con hàng (Roll Quality Certificate, Defect List CSV, JSON Data)
/// </summary>
public static class RollReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static long ResolvePartIndex(RollDefectItem defect) =>
        defect.PartIndex > 0 ? defect.PartIndex : Math.Max(1, defect.FrameIndex);

    /// <summary>
    /// Xuất dữ liệu cuộn đầy đủ sang định dạng JSON
    /// </summary>
    public static void ExportToJson(RollSession session, string filePath)
    {
        if (session == null) throw new ArgumentNullException(nameof(session));
        string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(session, JsonOptions);
        File.WriteAllText(filePath, json, Encoding.UTF8);
    }

    /// <summary>
    /// Xuất danh sách vết lỗi theo số thứ tự con hàng sang định dạng CSV
    /// </summary>
    public static void ExportToCsv(RollSession session, string filePath)
    {
        if (session == null) throw new ArgumentNullException(nameof(session));
        string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine("Index,PartIndex,DefectType,Severity,HorizontalPos_Pct,Width_Px,Height_Px,Detail,Timestamp");

        int idx = 1;
        foreach (var defect in session.Defects)
        {
            long partIndex = ResolvePartIndex(defect);
            double horizPct = Math.Clamp(defect.NormalizedX, 0.0, 1.0) * 100.0;
            string ts = defect.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

            sb.AppendLine(
                $"{idx}," +
                $"{partIndex}," +
                $"{EscapeCsv(defect.DefectType)}," +
                $"{EscapeCsv(defect.Severity.ToString())}," +
                $"{horizPct.ToString("F1", CultureInfo.InvariantCulture)}," +
                $"{defect.BoundingBox.Width}," +
                $"{defect.BoundingBox.Height}," +
                $"{EscapeCsv(defect.DetailMessage)}," +
                $"{EscapeCsv(ts)}");
            idx++;
        }

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    /// <summary>
    /// Xuất Giấy Chứng Nhận Chất Lượng Cuộn (Roll Quality Certificate) định dạng HTML tiêu chuẩn in ấn
    /// </summary>
    public static void ExportToHtmlCertificate(RollSession session, string filePath)
    {
        if (session == null) throw new ArgumentNullException(nameof(session));
        string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string encSessionId = WebUtility.HtmlEncode(session.SessionId);
        string encLot = WebUtility.HtmlEncode(session.LotNumber);
        string encJob = WebUtility.HtmlEncode(session.JobName);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"vi\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\">");
        sb.AppendLine($"  <title>Roll Quality Certificate - {encSessionId}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    body { font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; background: #0f172a; color: #f8fafc; margin: 0; padding: 24px; }");
        sb.AppendLine("    .container { max-width: 1080px; margin: 0 auto; background: #1e293b; border-radius: 12px; padding: 32px; box-shadow: 0 10px 25px rgba(0,0,0,0.5); border: 1px solid #334155; }");
        sb.AppendLine("    .header { display: flex; justify-content: space-between; align-items: center; border-bottom: 2px solid #3b82f6; padding-bottom: 16px; margin-bottom: 24px; }");
        sb.AppendLine("    h1 { color: #38bdf8; margin: 0; font-size: 24px; }");
        sb.AppendLine("    .badge { background: #10b981; color: white; padding: 6px 16px; border-radius: 20px; font-weight: bold; }");
        sb.AppendLine("    .badge-ng { background: #ef4444; }");
        sb.AppendLine("    .grid { display: grid; grid-template-columns: repeat(4, 1fr); gap: 16px; margin-bottom: 24px; }");
        sb.AppendLine("    .card { background: #0f172a; padding: 16px; border-radius: 8px; border: 1px solid #334155; }");
        sb.AppendLine("    .card-title { font-size: 12px; color: #94a3b8; text-transform: uppercase; margin-bottom: 4px; }");
        sb.AppendLine("    .card-value { font-size: 20px; font-weight: bold; color: #f8fafc; }");
        sb.AppendLine("    table { width: 100%; border-collapse: collapse; margin-top: 16px; background: #0f172a; border-radius: 8px; overflow: hidden; }");
        sb.AppendLine("    th, td { padding: 10px 14px; text-align: left; border-bottom: 1px solid #334155; font-size: 13px; }");
        sb.AppendLine("    th { background: #1e293b; color: #38bdf8; font-weight: 600; }");
        sb.AppendLine("    tr:hover { background: #1e293b; }");
        sb.AppendLine("    .tag-reject { color: #ef4444; font-weight: bold; }");
        sb.AppendLine("    .tag-warn { color: #f59e0b; font-weight: bold; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"container\">");
        sb.AppendLine("    <div class=\"header\">");
        sb.AppendLine("      <div>");
        sb.AppendLine("        <h1>📜 ROLL QUALITY CERTIFICATE</h1>");
        sb.AppendLine($"        <p style=\"color: #94a3b8; margin: 4px 0 0 0;\">Phiên kiểm tra cuộn: {encSessionId} | Lô: {encLot} | Job: {encJob}</p>");
        sb.AppendLine("      </div>");

        bool isPass = session.QualityYieldPercentage >= 95.0 && session.RejectCount == 0 && session.NgPartsCount == 0;
        sb.AppendLine($"      <div class=\"badge {(isPass ? "" : "badge-ng")}\">{(isPass ? "GRADE A - PASSED" : "GRADE B / REJECT")}</div>");
        sb.AppendLine("    </div>");

        sb.AppendLine("    <div class=\"grid\">");
        sb.AppendLine($"      <div class=\"card\"><div class=\"card-title\">Tổng Con Hàng</div><div class=\"card-value\">{session.TotalPartsInspected:N0} con</div></div>");
        sb.AppendLine($"      <div class=\"card\"><div class=\"card-title\">Con Hàng OK</div><div class=\"card-value\" style=\"color: #10b981;\">{session.OkPartsCount:N0} con</div></div>");
        sb.AppendLine($"      <div class=\"card\"><div class=\"card-title\">Con Hàng NG</div><div class=\"card-value\" style=\"color: {(session.NgPartsCount > 0 ? "#ef4444" : "#10b981")};\">{session.NgPartsCount:N0} con</div></div>");
        sb.AppendLine($"      <div class=\"card\"><div class=\"card-title\">Tỷ Lệ Đạt (Yield)</div><div class=\"card-value\" style=\"color: #38bdf8;\">{session.QualityYieldPercentage:F1}%</div></div>");
        sb.AppendLine("    </div>");

        sb.AppendLine($"    <h3 style=\"color: #38bdf8; margin-top: 24px; margin-bottom: 8px;\">📍 Danh Sách Khuyết Tật Theo STT Con Hàng ({session.TotalDefectsCount:N0} vết lỗi)</h3>");
        sb.AppendLine("    <table>");
        sb.AppendLine("      <thead>");
        sb.AppendLine("        <tr><th>#</th><th>STT Con Hàng</th><th>Loại Lỗi</th><th>Mức Độ</th><th>Vị Trí Ngang</th><th>Kích Thước (px)</th><th>Chi Tiết</th><th>Thời Gian</th></tr>");
        sb.AppendLine("      </thead>");
        sb.AppendLine("      <tbody>");

        int count = 1;
        foreach (var d in session.Defects)
        {
            long partIndex = ResolvePartIndex(d);
            double horizPct = Math.Clamp(d.NormalizedX, 0.0, 1.0) * 100.0;
            string sevClass = d.Severity >= DefectSeverity.Reject ? "tag-reject" : "tag-warn";
            string encType = WebUtility.HtmlEncode(d.DefectType);
            string encSev = WebUtility.HtmlEncode(d.Severity.ToString());
            string encDetail = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(d.DetailMessage) ? "-" : d.DetailMessage);
            string sizePx = d.BoundingBox.Width > 0 && d.BoundingBox.Height > 0
                ? $"{d.BoundingBox.Width}×{d.BoundingBox.Height}"
                : "-";
            string timeText = d.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

            sb.AppendLine("        <tr>");
            sb.AppendLine($"          <td>{count++}</td>");
            sb.AppendLine($"          <td><b>#{partIndex:N0}</b></td>");
            sb.AppendLine($"          <td><b>{encType}</b></td>");
            sb.AppendLine($"          <td><span class=\"{sevClass}\">{encSev}</span></td>");
            sb.AppendLine($"          <td>{horizPct.ToString("F0", CultureInfo.InvariantCulture)}%</td>");
            sb.AppendLine($"          <td>{sizePx}</td>");
            sb.AppendLine($"          <td>{encDetail}</td>");
            sb.AppendLine($"          <td>{timeText}</td>");
            sb.AppendLine("        </tr>");
        }

        if (session.Defects.Count == 0)
        {
            sb.AppendLine("        <tr><td colspan=\"8\" style=\"text-align: center; color: #10b981; padding: 24px;\">✨ Không phát hiện bất kỳ khuyết tật nào trên cuộn sản phẩm. Cuộn hoàn hảo 100%!</td></tr>");
        }

        sb.AppendLine("      </tbody>");
        sb.AppendLine("    </table>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }
}
