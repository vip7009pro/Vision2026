using System;

namespace VisionInspectionApp.Models;

public class OqcScannerConfig
{
    // ─── Job File Tra cứu (Lookup Query) ───
    public string LookupDbId { get; set; } = "";
    public string LookupDbName { get; set; } = "";
    public string LookupQuery { get; set; } = "SELECT JobFilePath FROM ProductJobs WHERE ProductCode = '{ScannedCode}'";
    public string JobFilePathColumn { get; set; } = "JobFilePath";
    public string JobRootDirectory { get; set; } = @"C:\VisionJobs";

    // ─── Tên sản phẩm Tra cứu (Product Name Lookup Query) ───
    public bool EnableProductNameLookup { get; set; } = true;
    public string ProductNameDbId { get; set; } = "";
    public string ProductNameDbName { get; set; } = "";
    public string ProductNameQuery { get; set; } = "SELECT G_NAME_KD FROM M100 WHERE G_CODE = '{ScannedCode}'";
    public string ProductNameColumn { get; set; } = "G_NAME_KD";

    // ─── Danh sách sản phẩm (Product List Browser Query) ───
    public string ProductListDbId { get; set; } = "";
    public string ProductListDbName { get; set; } = "";
    public string ProductListQuery { get; set; } = "SELECT G_CODE, G_NAME_KD FROM M100 WHERE G_CODE LIKE '%{SearchText}%' OR G_NAME_KD LIKE '%{SearchText}%' ORDER BY G_CODE OFFSET {Offset} ROWS FETCH NEXT {PageSize} ROWS ONLY";
    public string ProductListCodeColumn { get; set; } = "G_CODE";
    public string ProductListNameColumn { get; set; } = "G_NAME_KD";
    public int ProductListPageSize { get; set; } = 50;

    // ─── Gán sản phẩm ↔ Job File (Assign/Upsert Query) ───
    public string AssignDbId { get; set; } = "";
    public string AssignDbName { get; set; } = "";
    public string AssignQuery { get; set; } = "IF EXISTS (SELECT 1 FROM ProductJobs WHERE ProductCode = '{ProductCode}') UPDATE ProductJobs SET JobFilePath = '{JobFilePath}', TeachImagePath = '{TeachImagePath}' WHERE ProductCode = '{ProductCode}' ELSE INSERT INTO ProductJobs (ProductCode, JobFilePath, TeachImagePath) VALUES ('{ProductCode}', '{JobFilePath}', '{TeachImagePath}')";

    // ─── Cập nhật riêng Ảnh Mẫu Teach Image (Update Teach Image Query) ───
    public string UpdateTeachImageDbId { get; set; } = "";
    public string UpdateTeachImageDbName { get; set; } = "";
    public string UpdateTeachImageQuery { get; set; } = "IF EXISTS (SELECT 1 FROM ProductJobs WHERE ProductCode = '{ProductCode}') UPDATE ProductJobs SET TeachImagePath = '{TeachImagePath}', UpdatedAt = GETDATE() WHERE ProductCode = '{ProductCode}' ELSE INSERT INTO ProductJobs (ProductCode, TeachImagePath, UpdatedAt) VALUES ('{ProductCode}', '{TeachImagePath}', GETDATE())";

    // ─── Cấu hình Máy Chủ Web (Server API / Upload Endpoint) ───
    public string ServerApiUrl { get; set; } = "https://192.168.1.192/vision_upload.php";
    public string TeachImageColumn { get; set; } = "TeachImagePath";

    // ─── Quản lý Job trên CSDL & Server (Job Manager Query) ───
    public string JobManagerDbId { get; set; } = "";
    public string JobManagerDbName { get; set; } = "";
    public string JobManagerQuery { get; set; } = "SELECT ProductCode, ProductName, JobFilePath, TeachImagePath, UpdatedAt FROM ProductJobs WHERE ProductCode LIKE '%{SearchText}%' OR ProductName LIKE '%{SearchText}%' ORDER BY ProductCode OFFSET {Offset} ROWS FETCH NEXT {PageSize} ROWS ONLY";
    public string JobManagerProductCodeColumn { get; set; } = "ProductCode";
    public string JobManagerProductNameColumn { get; set; } = "ProductName";
    public string JobManagerJobFileColumn { get; set; } = "JobFilePath";
    public string JobManagerTeachImageColumn { get; set; } = "TeachImagePath";
    public string JobManagerUpdatedColumn { get; set; } = "UpdatedAt";
    public int JobManagerPageSize { get; set; } = 50;

    // ─── Ghi log kết quả OQC vào DB (Upload Log Query) ───
    public bool LogResultToDb { get; set; } = false;
    public string LogResultDbId { get; set; } = "";
    public string LogResultDbName { get; set; } = "";
    public string LogResultQuery { get; set; } = "INSERT INTO OqcLogs (CTR_CD, ScannedCode, UUID, JobFilePath, Pass, NgReasons, InspectDateTime) VALUES ('002', '{ScannedCode}', '{UUID}', '{JobFilePath}', {PassBit}, N'{NgReasons}', GETDATE())";

    // ─── Ghi log chi tiết từng phép đo OQC vào DB (Upload Detail Measurements Query) ───
    public bool LogDetailResultToDb { get; set; } = false;
    public string LogDetailResultDbId { get; set; } = "";
    public string LogDetailResultDbName { get; set; } = "";
    public string LogDetailResultQuery { get; set; } = "INSERT INTO OqcInspectResult (CTR_CD, ScannedCode, UUID, ToolName, Spec, [Tol +], [Tol -], [Min], [Max], Result, Judge, InspectDateTime) VALUES ('002', '{ScannedCode}', '{UUID}', '{ToolName}', {Spec}, {TolPlus}, {TolMinus}, {Min}, {Max}, {Result}, '{Judge}', GETDATE())";

    // ─── Cấu hình quét mã Barcode / QR Code từ Camera ───
    public bool EnableCameraBarcodeScan { get; set; } = true;
    public string TargetCodeType { get; set; } = "ALL";
    public bool EnableLengthFilter { get; set; } = false;
    public int RequiredCodeLength { get; set; } = 0;
    public bool EnableCodeCrop { get; set; } = false;
    public int CropStartIndex { get; set; } = 0;
    public int CropLength { get; set; } = 0;
    public int ScanTimeoutMs { get; set; } = 3000;
    public bool UseExternalScanner { get; set; } = false;
    public bool AutoRunJob { get; set; } = true;
    public bool OnlyOriginMode { get; set; } = true;
    public bool SteelPunchMode { get; set; } = true;

    // ─── Mật khẩu xóa dữ liệu lịch sử OQC ───
    public string DeleteHistoryPassword { get; set; } = "1234";

    /// <summary>
    /// Tạo cấu hình chuẩn xưởng CMS_VINA đầy đủ câu lệnh SQL và endpoint server.
    /// </summary>
    public static OqcScannerConfig CreateFactoryStandard(string? dbId = null, string dbName = "CMS_VINA")
    {
        string actualDbId = !string.IsNullOrWhiteSpace(dbId) ? dbId : "6b50f44b-86cd-4c0e-91a8-9f385efbaf6d";
        return new OqcScannerConfig
        {
            LookupDbId = actualDbId,
            LookupDbName = dbName,
            LookupQuery = "SELECT TOP 1 ZTBLOTPRINTHISTORYTB.G_CODE,ProductJobs.JobFilePath  FROM ZTBLOTPRINTHISTORYTB\r\nJOIN ProductJobs ON ProductJobs.CTR_CD = ZTBLOTPRINTHISTORYTB.CTR_CD AND ProductJobs.ProductCode = ZTBLOTPRINTHISTORYTB.G_CODE\r\nWHERE ZTBLOTPRINTHISTORYTB.LABEL_ID2='{ScannedCode}'",
            JobFilePathColumn = "JobFilePath",
            JobRootDirectory = @"C:\VisionJobs",

            EnableProductNameLookup = true,
            ProductNameDbId = actualDbId,
            ProductNameDbName = dbName,
            ProductNameQuery = "SELECT M100.G_NAME_KD FROM ZTBLOTPRINTHISTORYTB\r\nJOIN M100 ON ZTBLOTPRINTHISTORYTB.CTR_CD = M100.CTR_CD AND ZTBLOTPRINTHISTORYTB.G_CODE = M100.G_CODE\r\nWHERE ZTBLOTPRINTHISTORYTB.LABEL_ID2 = '{ScannedCode}'",
            ProductNameColumn = "G_NAME_KD",

            ProductListDbId = actualDbId,
            ProductListDbName = dbName,
            ProductListQuery = "SELECT G_CODE, G_NAME_KD, G_NAME FROM M100 WHERE G_CODE LIKE '%{SearchText}%' OR G_NAME_KD LIKE '%{SearchText}%' ORDER BY G_CODE OFFSET {Offset} ROWS FETCH NEXT {PageSize} ROWS ONLY",
            ProductListCodeColumn = "G_CODE",
            ProductListNameColumn = "G_NAME_KD",
            ProductListPageSize = 50,

            AssignDbId = actualDbId,
            AssignDbName = dbName,
            AssignQuery = "IF EXISTS (SELECT 1 FROM ProductJobs WHERE ProductCode = '{ProductCode}') UPDATE ProductJobs SET JobFilePath = '{JobFilePath}', UpdatedAt= GETDATE() WHERE ProductCode = '{ProductCode}' ELSE INSERT INTO ProductJobs (CTR_CD,ProductCode, JobFilePath, InsertedAt, UpdatedAt) VALUES ('002','{ProductCode}', '{JobFilePath}',GETDATE(), GETDATE())",

            UpdateTeachImageDbId = actualDbId,
            UpdateTeachImageDbName = dbName,
            UpdateTeachImageQuery = "IF EXISTS (SELECT 1 FROM ProductJobs WHERE ProductCode = '{ProductCode}') UPDATE ProductJobs SET TeachImagePath = '{TeachImagePath}', UpdatedAt = GETDATE() WHERE ProductCode = '{ProductCode}' ELSE INSERT INTO ProductJobs (ProductCode, TeachImagePath, UpdatedAt) VALUES ('{ProductCode}', '{TeachImagePath}', GETDATE())",

            ServerApiUrl = "https://192.168.1.192/vision_upload.php",
            TeachImageColumn = "TeachImagePath",

            JobManagerDbId = actualDbId,
            JobManagerDbName = dbName,
            JobManagerQuery = "SELECT ProductCode, M100.G_NAME_KD as ProductName, JobFilePath, TeachImagePath, UpdatedAt FROM ProductJobs\r\nLEFT JOIN M100 ON M100.CTR_CD = ProductJobs.CTR_CD AND  M100.G_CODE = ProductJobs.ProductCode WHERE ProductCode LIKE '%{SearchText}%' OR M100.G_NAME_KD LIKE '%{SearchText}%' ORDER BY ProductCode OFFSET {Offset} ROWS FETCH NEXT {PageSize} ROWS ONLY",
            JobManagerProductCodeColumn = "ProductCode",
            JobManagerProductNameColumn = "ProductName",
            JobManagerJobFileColumn = "JobFilePath",
            JobManagerTeachImageColumn = "TeachImagePath",
            JobManagerUpdatedColumn = "UpdatedAt",
            JobManagerPageSize = 50,

            LogResultToDb = true,
            LogResultDbId = actualDbId,
            LogResultDbName = dbName,
            LogResultQuery = "INSERT INTO OqcLogs (CTR_CD, ScannedCode, UUID, JobFilePath, Pass, NgReasons, InspectDateTime) VALUES ('002', '{ScannedCode}', '{UUID}', '{JobFilePath}', {PassBit}, N'{NgReasons}', GETDATE())",

            LogDetailResultToDb = false,
            LogDetailResultDbId = actualDbId,
            LogDetailResultDbName = dbName,
            LogDetailResultQuery = "INSERT INTO OqcInspectResult (CTR_CD, ScannedCode, UUID, ToolName, Spec, [Tol +], [Tol -], [Min], [Max], Result, Judge, InspectDateTime) VALUES ('002', '{ScannedCode}', '{UUID}', '{ToolName}', {Spec}, {TolPlus}, {TolMinus}, {Min}, {Max}, {Result}, '{Judge}', GETDATE())",

            EnableCameraBarcodeScan = true,
            TargetCodeType = "ALL",
            EnableLengthFilter = false,
            RequiredCodeLength = 0,
            EnableCodeCrop = false,
            CropStartIndex = 0,
            CropLength = 0,
            ScanTimeoutMs = 3000,
            UseExternalScanner = false,
            AutoRunJob = true,
            OnlyOriginMode = true,
            SteelPunchMode = true,
            DeleteHistoryPassword = "1234"
        };
    }
}

public class OqcMeasurementDetail
{
    public int Index { get; set; } = 1;
    public string ToolName { get; set; } = "";
    public string ToolType { get; set; } = "";
    public bool HasNumericSpec { get; set; } = true;
    public string CustomSpecText { get; set; } = "";
    public string CustomResultText { get; set; } = "";
    public double Spec { get; set; } = 0;
    public double TolPlus { get; set; } = 0;
    public double TolMinus { get; set; } = 0;
    public double Min { get; set; } = 0;
    public double Max { get; set; } = 0;
    public double Result { get; set; } = 0;
    public string Unit { get; set; } = "mm";
    public bool Pass { get; set; } = true;

    public string Judge => Pass ? "PASS" : "NG";
    public string JudgeBrushHex => Pass ? "#2E7D32" : "#D32F2F";
    public string Status => Judge;
    public string StatusBrushHex => JudgeBrushHex;

    public string FormattedSpec
    {
        get
        {
            if (!string.IsNullOrEmpty(CustomSpecText)) return CustomSpecText;
            if (!HasNumericSpec) return "";
            return string.IsNullOrWhiteSpace(Unit) ? $"{Spec:F3}" : $"{Spec:F3} {Unit}".Trim();
        }
    }

    public string FormattedTol
    {
        get
        {
            if (!HasNumericSpec) return "";
            return $"+{TolPlus:F3} / -{TolMinus:F3}";
        }
    }

    public string FormattedRange
    {
        get
        {
            if (!HasNumericSpec) return "";
            return $"[{Min:F3} ~ {Max:F3}]";
        }
    }

    public string FormattedResult
    {
        get
        {
            if (!string.IsNullOrEmpty(CustomResultText)) return CustomResultText;
            if (double.IsNaN(Result)) return "N/A";
            return string.IsNullOrWhiteSpace(Unit) ? $"{Result:F3}" : $"{Result:F3} {Unit}".Trim();
        }
    }

    /// <summary>
    /// Mức chênh lệch số thực với cận trên (nếu vượt cận trên) hoặc cận dưới (nếu vượt cận dưới).
    /// </summary>
    public double? OverSpecAmount
    {
        get
        {
            if (!HasNumericSpec || double.IsNaN(Result)) return null;
            if (Result > Max) return Result - Max;
            if (Result < Min) return Min - Result;
            return 0.0;
        }
    }

    /// <summary>
    /// Hiển thị mức chênh lệch định dạng kèm dấu (+/-) và đơn vị, chỉ áp dụng với các phép đo ra số.
    /// Nếu vượt cận trên: +Δ Unit
    /// Nếu vượt cận dưới: -Δ Unit
    /// Nếu trong tiêu chuẩn: -
    /// </summary>
    public string FormattedOverSpec
    {
        get
        {
            if (!HasNumericSpec || double.IsNaN(Result)) return "-";
            if (Result > Max)
            {
                double diff = Result - Max;
                return string.IsNullOrWhiteSpace(Unit) ? $"+{diff:F3}" : $"+{diff:F3} {Unit}".Trim();
            }
            if (Result < Min)
            {
                double diff = Result - Min;
                return string.IsNullOrWhiteSpace(Unit) ? $"{diff:F3}" : $"{diff:F3} {Unit}".Trim();
            }
            return "-";
        }
    }

    /// <summary>
    /// Mô tả chi tiết trạng thái vượt spec: "Vượt cận trên", "Vượt cận dưới" hoặc "Đạt".
    /// </summary>
    public string OverSpecDescription
    {
        get
        {
            if (!HasNumericSpec || double.IsNaN(Result)) return "-";
            if (Result > Max) return "Vượt cận trên";
            if (Result < Min) return "Vượt cận dưới";
            return "Đạt";
        }
    }

    /// <summary>
    /// Màu sắc hiển thị tương ứng: Đỏ nếu vượt cận (#D32F2F), Xanh nếu đạt (#4CAF50), Xám nếu không áp dụng (#888888).
    /// </summary>
    public string OverSpecBrushHex
    {
        get
        {
            if (!HasNumericSpec || double.IsNaN(Result)) return "#888888";
            if (Result > Max || Result < Min) return "#D32F2F";
            return "#4CAF50";
        }
    }
}

public class OqcScanHistoryEntry : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>
    /// Định danh duy nhất cho mỗi bản ghi lịch sử quét OQC (phục vụ ghi nối O(1) NDJSON và cập nhật trạng thái không trùng lặp).
    /// </summary>
    public string HistoryEntryId { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime Time { get; set; } = DateTime.Now;
    public string ScannedCode { get; set; } = "";
    public string Uuid { get; set; } = "";

    private string _productName = "";
    public string ProductName
    {
        get => _productName;
        set
        {
            if (_productName != value)
            {
                _productName = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ProductName)));
            }
        }
    }

    public string JobFilePath { get; set; } = "";
    public string OutputImagePath { get; set; } = "";
    public bool Success { get; set; } = false;
    public string Message { get; set; } = "";

    private string _dbLogStatus = "";
    public string DbLogStatus
    {
        get => _dbLogStatus;
        set
        {
            if (_dbLogStatus != value)
            {
                _dbLogStatus = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DbLogStatus)));
            }
        }
    }

    private string _inspectResult = "-";
    public string InspectResult
    {
        get => _inspectResult;
        set
        {
            if (_inspectResult != value)
            {
                _inspectResult = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(InspectResult)));
            }
        }
    }

    private string _inspectDetails = "";
    public string InspectDetails
    {
        get => _inspectDetails;
        set
        {
            if (_inspectDetails != value)
            {
                _inspectDetails = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(InspectDetails)));
            }
        }
    }

    private string _resultBrushHex = "#888888";
    public string ResultBrushHex
    {
        get => _resultBrushHex;
        set
        {
            if (_resultBrushHex != value)
            {
                _resultBrushHex = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ResultBrushHex)));
            }
        }
    }

    public System.Collections.Generic.List<OqcMeasurementDetail> MeasurementDetails { get; set; } = new();

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
