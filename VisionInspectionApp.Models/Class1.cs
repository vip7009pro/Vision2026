namespace VisionInspectionApp.Models;

public enum LineLineDistanceMode
{
    ClosestPointsOnSegments = 0,
    MidpointToMidpoint = 1,
    NearestEndpoints = 2,
    FarthestEndpoints = 3,
    ExtendToOtherEndpoints = 4
}

public enum CalibAxisTarget
{
    AxisX = 0,
    AxisY = 1,
    BothAxes = 2
}

public sealed class EdgePairDetectDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public CaliperOrientation Orientation { get; set; } = CaliperOrientation.Vertical;

    public EdgePolarity Polarity { get; set; } = EdgePolarity.Any;

    public int StripCount { get; set; } = 10;

    public int StripWidth { get; set; } = 7;

    public int StripLength { get; set; } = 60;

    public double MinEdgeStrength { get; set; } = 10.0;

    public int MinEdgeSeparationPx { get; set; } = 10;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }
}

public enum CircleFindAlgorithm
{
    RadialCaliper = 0,
    ContourFit = 1,
    HoughCircles = 2,
    Ransac = 3
}

public sealed class CircleFinderDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public CircleFindAlgorithm Algorithm { get; set; } = CircleFindAlgorithm.RadialCaliper;

    // RadialCaliper params
    public int StripCount { get; set; } = 32;

    public int StripWidth { get; set; } = 10;

    public int StripLength { get; set; } = 40;

    public EdgePolarity Polarity { get; set; } = EdgePolarity.Any;

    public EdgeSelection EdgeSelection { get; set; } = EdgeSelection.MaxStrength;

    public int MinEdgeStrength { get; set; } = 15;

    public double MinAngleDeg { get; set; } = 0.0;

    public double MaxAngleDeg { get; set; } = 360.0;

    // Common constraints
    public int MinRadiusPx { get; set; } = 0;

    public int MaxRadiusPx { get; set; } = 0;

    // HoughCircles params
    public double HoughDp { get; set; } = 1.2;

    public double HoughMinDistPx { get; set; } = 20;

    public double HoughParam1 { get; set; } = 120;

    public double HoughParam2 { get; set; } = 30;

    // ContourFit params
    public int Canny1 { get; set; } = 80;

    public int Canny2 { get; set; } = 200;

    public double MinCircularity { get; set; } = 0.6;

    /// <summary>
    /// Đường kính danh định (Nominal Diameter tính bằng mm) dùng cho hiệu chuẩn hoặc kiểm tra kích thước.
    /// </summary>
    public double NominalDiameter { get; set; } = 0.0;
}

public sealed class DiameterDefinition
{
    public string Name { get; set; } = string.Empty;

    public string CircleRef { get; set; } = string.Empty;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }
}

public enum PointLineDistanceMode
{
    PointToSegment = 0,
    PointToInfiniteLine = 1
}

public enum BlobPolarity
{
    DarkOnLight = 0,
    LightOnDark = 1
}

public enum BlobRoiMode
{
    Include = 0,
    Exclude = 1
}

public enum BlobCountingMode
{
    Separate = 0,
    ExcludeContained = 1
}

public enum BlobSpecMode
{
    Pixel = 0,
    Millimeter = 1
}

public enum CodeSymbology
{
    Qr = 0,
    Barcode1D = 1,
    DataMatrix = 2,
    Pdf417 = 3,
    Aztec = 4
}

public enum ImageSourceType
{
    File = 0,
    Folder = 1,
    Camera = 2,
    Url = 3,
    Pdf = 4,
    AndroidCamera = 5
}

public enum AndroidConnectionMode
{
    Usb = 0,      // Kết nối cáp Type-C qua ADB Forward (127.0.0.1:8080) hoặc USB Tethering NDIS
    WiFi = 1,     // Mạng Wi-Fi nội bộ không dây (LAN IP:Port)
    Ethernet = 2  // Cáp mạng có dây RJ45 qua Adapter Type-C vào Switch công nghiệp
}

public enum AndroidCameraLens
{
    PrimaryWide1x = 0,     // Cảm biến chính Wide 200MP (1x)
    Tele3x = 1,            // Cảm biến Tele 10MP (Zoom quang 3x)
    Tele5xPeriscope = 2,   // Cảm biến Tele 50MP Periscope (Zoom quang 5x)
    UltraWide06x = 3,      // Cảm biến Góc siêu rộng 12MP (0.6x, hỗ trợ Macro cận cảnh)
    FrontSelfie = 4        // Cảm biến Camera trước 12MP
}

public enum AndroidFocusMode
{
    Auto = 0,              // Tự động lấy nét liên tục (Continuous AF)
    Macro = 1,             // Lấy nét vi cự khoảng cách cực gần (Macro)
    Manual = 2             // Lấy nét thủ công theo cự ly thanh trượt (0.0 - 1.0)
}

public enum PdfRenderMode
{
    MatchCamera1to1 = 0,
    FixedDpi = 1
}

public enum ImageSourceTriggerMode
{
    SoftTrigger = 0,
    LineTrigger = 1,
    PlcTrigger = 2
}

public sealed class ChessboardCalibrationData
{
    public int BoardCols { get; set; } = 8;
    public int BoardRows { get; set; } = 6;
    public double SquareSizeMm { get; set; } = 29.0;
    public double Fx { get; set; }
    public double Fy { get; set; }
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double[] DistCoeffs { get; set; } = Array.Empty<double>();
    public double ReprojectionError { get; set; }
    public double PixelsPerMm { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public bool IsCalibrated { get; set; }

    public ChessboardCalibrationData Clone() => new()
    {
        BoardCols = BoardCols,
        BoardRows = BoardRows,
        SquareSizeMm = SquareSizeMm,
        Fx = Fx,
        Fy = Fy,
        Cx = Cx,
        Cy = Cy,
        DistCoeffs = DistCoeffs is not null ? (double[])DistCoeffs.Clone() : Array.Empty<double>(),
        ReprojectionError = ReprojectionError,
        PixelsPerMm = PixelsPerMm,
        ImageWidth = ImageWidth,
        ImageHeight = ImageHeight,
        IsCalibrated = IsCalibrated
    };
}

public sealed class ImageSourceDefinition
{
    public string Name { get; set; } = string.Empty;

    public ImageSourceType SourceType { get; set; } = ImageSourceType.File;

    public ImageSourceTriggerMode TriggerMode { get; set; } = ImageSourceTriggerMode.SoftTrigger;

    public string FilePath { get; set; } = string.Empty;

    public string FolderPath { get; set; } = string.Empty;

    public int CameraIndex { get; set; } = 0;

    public string RtspUrl { get; set; } = string.Empty;

    /// <summary>
    /// Đường dẫn URL tải ảnh từ máy chủ Web (Remote Server URL) dùng cho huấn luyện (teaching) từ xa.
    /// </summary>
    public string ImageUrl { get; set; } = string.Empty;

    /// <summary>
    /// Đường dẫn tệp bản vẽ kỹ thuật PDF dùng làm nguồn ảnh dạy học (teach) và chạy flow.
    /// </summary>
    public string PdfPath { get; set; } = string.Empty;

    /// <summary>
    /// Số thứ tự trang PDF cần chuyển đổi ra ảnh (1-based, mặc định = 1).
    /// </summary>
    public int PdfPageNumber { get; set; } = 1;

    /// <summary>
    /// Tỉ lệ xuất ảnh so với kích thước gốc của bản vẽ PDF (mặc định = 300/72 ~ 4.167x cho độ phân giải chuẩn in ấn và thị giác máy tính 300 DPI sắc nét).
    /// </summary>
    public double PdfScale { get; set; } = 300.0 / 72.0;

    /// <summary>
    /// Độ phân giải DPI kết xuất từ PDF (mặc định = 300 DPI cho độ nét công nghiệp cao, đọc rõ mọi chữ và nét vẽ nhỏ).
    /// </summary>
    public int PdfDpi { get; set; } = 300;

    /// <summary>
    /// Đường dẫn tệp ảnh PNG đã chuyển đổi từ trang PDF để cấp cho các tool dạy học và kiểm tra.
    /// </summary>
    public string PdfRenderedImagePath { get; set; } = string.Empty;

    /// <summary>
    /// Chế độ kết xuất PDF: Khớp tỉ lệ 1:1 camera thật (MatchCamera1to1) hoặc Chọn DPI cố định (FixedDpi).
    /// </summary>
    public PdfRenderMode PdfRenderMode { get; set; } = PdfRenderMode.MatchCamera1to1;

    /// <summary>
    /// Khi ở chế độ khớp Camera: Có đặt bản vẽ vào đúng khung hình kích thước camera hay không (mặc định = true).
    /// </summary>
    public bool PdfFitToCameraCanvas { get; set; } = true;

    /// <summary>
    /// Chiều rộng cảm biến camera thực tế (mặc định 5472 px cho camera 20MP, hoặc tùy chỉnh).
    /// </summary>
    public int PdfCameraWidth { get; set; } = 5472;

    /// <summary>
    /// Chiều cao cảm biến camera thực tế (mặc định 3648 px cho camera 20MP, hoặc tùy chỉnh).
    /// </summary>
    public int PdfCameraHeight { get; set; } = 3648;

    /// <summary>
    /// Căn lề bản vẽ trên khung hình camera: "Center", "TopLeft", "Custom".
    /// </summary>
    public string PdfCanvasAlignment { get; set; } = "Center";

    /// <summary>
    /// Tọa độ dịch chuyển X khi đặt bản vẽ trên khung hình camera.
    /// </summary>
    public int PdfCanvasOffsetX { get; set; } = 0;

    /// <summary>
    /// Tọa độ dịch chuyển Y khi đặt bản vẽ trên khung hình camera.
    /// </summary>
    public int PdfCanvasOffsetY { get; set; } = 0;

    /// <summary>
    /// Tỉ lệ quang học riêng cho bản vẽ PDF (pixel/mm). Nếu = 0 thì kế thừa từ PixelsPerMm của Job/Global.
    /// </summary>
    public double PdfPixelsPerMm { get; set; } = 0.0;

    /// <summary>
    /// Góc xoay bản vẽ PDF (0, 90, 180, 270 độ). Rất hữu ích khi bản vẽ đứng (portrait) đặt vào camera ngang (landscape).
    /// </summary>
    public int PdfRotation { get; set; } = 0;

    public bool LoopFolder { get; set; } = true;

    public int FolderIntervalMs { get; set; } = 1000;

    // Line Trigger (Hardware Sensor Signal)
    public string LineTriggerName { get; set; } = "Line1";

    // PLC Trigger (PLC Tag Signal)
    public string PlcTriggerPlcId { get; set; } = "PLC1";

    public string PlcTriggerTagName { get; set; } = "X0_Trigger";

    public PlcTriggerEdge PlcTriggerEdge { get; set; } = PlcTriggerEdge.RisingEdge;

    public bool EnableUndistort { get; set; } = true;
    
    /// <summary>
    /// Tên hiển thị của thiết bị Camera công nghiệp gốc tại phòng OQC (ví dụ: Hikrobot MV-CS200-10GM - DA123456).
    /// Giúp bảo lưu tên camera gốc khi mở Job và huấn luyện (teaching) từ xa trên máy văn phòng.
    /// </summary>
    public string CameraDeviceDisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Cấu hình thông số Camera riêng biệt cho Job hiện tại (Exposure, Gain, White Balance, Gamma, Trigger, GigE).
    /// </summary>
    public CameraParameters CameraParams { get; set; } = new();

    /// <summary>
    /// Cấu hình thông số Đèn chiếu sáng (Lighting) riêng biệt cho từng kênh được lưu kèm theo Job hiện tại.
    /// </summary>
    public JobLightingParameters LightingParams { get; set; } = new();

    #region Android Camera (Samsung Galaxy S24 Ultra) Parameters
    /// <summary>
    /// Phương thức kết nối điện thoại Android (USB qua ADB/Tethering, Wi-Fi LAN, hoặc Cáp Ethernet).
    /// </summary>
    public AndroidConnectionMode AndroidConnectionMode { get; set; } = AndroidConnectionMode.Usb;

    /// <summary>
    /// Địa chỉ IP hoặc Host của điện thoại Android (mặc định 127.0.0.1 khi dùng USB ADB Forward).
    /// </summary>
    public string AndroidHost { get; set; } = "127.0.0.1";

    /// <summary>
    /// Cổng dịch vụ Camera trên điện thoại Android (mặc định 8080).
    /// </summary>
    public int AndroidPort { get; set; } = 8080;

    /// <summary>
    /// Ống kính / Cảm biến Camera trên Galaxy S24 Ultra (Chính 1x 200MP, Tele 3x, Tele 5x Periscope, UltraWide 0.6x).
    /// </summary>
    public AndroidCameraLens AndroidLens { get; set; } = AndroidCameraLens.PrimaryWide1x;

    /// <summary>
    /// Tự động phơi sáng hay tinh chỉnh thời gian phơi sáng thủ công (Pro Mode).
    /// </summary>
    public bool AndroidAutoExposure { get; set; } = true;

    /// <summary>
    /// Thời gian phơi sáng (micro-giây µs). Ví dụ 10000µs = 10ms = 1/100s.
    /// </summary>
    public float AndroidExposureTimeUs { get; set; } = 10000.0f;

    /// <summary>
    /// Bù trừ giá trị phơi sáng EV (-2.0 đến +2.0).
    /// </summary>
    public float AndroidEv { get; set; } = 0.0f;

    /// <summary>
    /// Độ nhạy sáng ISO: "Auto", "50", "100", "200", "400", "800", "1600", "3200".
    /// </summary>
    public string AndroidIso { get; set; } = "Auto";

    /// <summary>
    /// Chế độ lấy nét: Auto Focus (AF), Macro Focus, hoặc Manual Focus.
    /// </summary>
    public AndroidFocusMode AndroidFocusMode { get; set; } = AndroidFocusMode.Auto;

    /// <summary>
    /// Khoảng cách lấy nét thủ công Manual Focus (0.0 = Vô cực, 1.0 = Cực cận Macro).
    /// </summary>
    public float AndroidFocusDistance { get; set; } = 0.0f;

    /// <summary>
    /// Cân bằng trắng: "Auto", "Daylight", "Cloudy", "Incandescent", "Fluorescent".
    /// </summary>
    public string AndroidWhiteBalance { get; set; } = "Auto";

    /// <summary>
    /// Bật/Tắt đèn Flash LED trợ sáng trên điện thoại (Torch Mode).
    /// </summary>
    public bool AndroidEnableTorch { get; set; } = false;

    /// <summary>
    /// Khi chạy Run / Trigger: Chụp ảnh cảm biến gốc siêu nét (Full-Res Sensor Snapshot 12MP/50MP/200MP) thay vì trích xuất từ video stream.
    /// </summary>
    public bool AndroidHighResSnapshot { get; set; } = true;
    #endregion

    #region Multi-Camera Branch & Calibration Metadata
    /// <summary>Mã định danh slot logic của camera trên Graph/PLC (VD: "CAM1", "CAM2").</summary>
    public string CameraSlotId { get; set; } = "CAM1";

    /// <summary>Số Serial vật lý để khóa đúng camera khi cắm lại USB/GigE.</summary>
    public string CameraSerialNumber { get; set; } = string.Empty;

    /// <summary>Địa chỉ IP cố định cho camera GigE.</summary>
    public string CameraIpAddress { get; set; } = string.Empty;

    /// <summary>Địa chỉ MAC của camera GigE.</summary>
    public string CameraMacAddress { get; set; } = string.Empty;

    /// <summary>Tên UserDefinedName lưu trong camera SDK.</summary>
    public string CameraUserDefinedName { get; set; } = string.Empty;

    /// <summary>Màu nhấn của nhánh camera trên Swimlane &amp; Preview (hex).</summary>
    public string BranchAccentColor { get; set; } = "#3B82F6";

    /// <summary>Bật/tắt nhánh camera này trong Job.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Tỉ lệ pixel/mm riêng của camera (0 = kế thừa VisionConfig.PixelsPerMm).</summary>
    public double PixelsPerMm { get; set; } = 0.0;

    /// <summary>Tỉ lệ pixel/mm trục X riêng của camera (0 = kế thừa).</summary>
    public double PixelsPerMmX { get; set; } = 0.0;

    /// <summary>Tỉ lệ pixel/mm trục Y riêng của camera (0 = kế thừa).</summary>
    public double PixelsPerMmY { get; set; } = 0.0;

    /// <summary>Dữ liệu hiệu chuẩn bàn cờ riêng của camera (null = kế thừa global).</summary>
    public ChessboardCalibrationData? ChessboardCalibration { get; set; }

    /// <summary>Độ lệch bước trạm băng tải so với camera gốc (0 = cùng vị trí trigger).</summary>
    public int StationOffsetSteps { get; set; } = 0;
    #endregion
}

public sealed class VisionConfig
{
    public const int DefaultStopPoint = 8;
    public const int DefaultStepSize = 1;
    public const int DefaultStopEa = 0;

    public string ProductCode { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;

    /// <summary>
    /// Điểm dừng (lưu theo từng Job, mặc định: 8). Truyền 1 lần xuống PLC khi bắt đầu Chạy liên tục.
    /// </summary>
    public int StopPoint { get; set; } = DefaultStopPoint;

    /// <summary>
    /// Bước nhảy (lưu theo từng Job, mặc định: 1). Truyền 1 lần xuống PLC khi bắt đầu Chạy liên tục.
    /// </summary>
    public int StepSize { get; set; } = DefaultStepSize;

    /// <summary>
    /// Số lượng OK dừng cuộn đủ hàng (lưu theo từng Job). 0 = chưa cài / không giới hạn
    /// (tương thích ngược tuyệt đối với các file .job cũ không có trường stopEa -> không dừng máy).
    /// </summary>
    public int StopEa { get; set; } = DefaultStopEa;

    public double PixelsPerMm { get; set; } = 1.0;

    /// <summary>
    /// Tỉ lệ pixel/mm theo trục X (chiều ngang). Nếu bằng 0 hoặc chưa cài đặt, sẽ lấy theo PixelsPerMm.
    /// </summary>
    public double PixelsPerMmX { get; set; } = 0.0;

    /// <summary>
    /// Tỉ lệ pixel/mm theo trục Y (chiều dọc). Nếu bằng 0 hoặc chưa cài đặt, sẽ lấy theo PixelsPerMm.
    /// </summary>
    public double PixelsPerMmY { get; set; } = 0.0;

    /// <summary>
    /// Lấy hệ số hiệu chuẩn hiệu dụng cho trục X.
    /// </summary>
    public double GetEffectivePpmX() => PixelsPerMmX > 0.0001 ? PixelsPerMmX : (PixelsPerMm > 0.0001 ? PixelsPerMm : 1.0);

    /// <summary>
    /// Lấy hệ số hiệu chuẩn hiệu dụng cho trục Y.
    /// </summary>
    public double GetEffectivePpmY() => PixelsPerMmY > 0.0001 ? PixelsPerMmY : (PixelsPerMm > 0.0001 ? PixelsPerMm : 1.0);

    /// <summary>
    /// Maximum number of CPU/native-memory intensive vision tools that may execute at once.
    /// A conservative default keeps large industrial images from multiplying temporary Mat buffers.
    /// </summary>
    public int MaxConcurrentHeavyTools { get; set; } = 2;

    public ToolGraph ToolGraph { get; set; } = new();

    public PreprocessSettings Preprocess { get; set; } = new();

    public List<PreprocessNodeDefinition> PreprocessNodes { get; set; } = new();

    public PointDefinition Origin { get; set; } = new();

    public List<PointDefinition> Points { get; set; } = new();

    public List<LineToolDefinition> Lines { get; set; } = new();

    public List<CaliperDefinition> Calipers { get; set; } = new();

    public List<LineDistance> Distances { get; set; } = new();

    public List<LineToLineDistance> LineToLineDistances { get; set; } = new();

    public List<PointToLineDistance> PointToLineDistances { get; set; } = new();

    public List<SegmentLineDistance> SegmentLineDistances { get; set; } = new();

    public List<AngleDefinition> Angles { get; set; } = new();

    public List<ConditionDefinition> Conditions { get; set; } = new();

    public List<BlobDetectionDefinition> BlobDetections { get; set; } = new();

    public List<LinePairDetectionDefinition> LinePairDetections { get; set; } = new();

    public List<EdgePairDefinition> EdgePairs { get; set; } = new();

    public List<EdgePairDetectDefinition> EdgePairDetections { get; set; } = new();

    public List<CircleFinderDefinition> CircleFinders { get; set; } = new();

    public List<DiameterDefinition> Diameters { get; set; } = new();

    public List<CodeDetectionDefinition> CodeDetections { get; set; } = new();

    public List<OcrDefinition> Ocrs { get; set; } = new();

    public List<SurfaceCompareDefinition> SurfaceCompares { get; set; } = new();

    public List<ContourCompareDefinition> ContourCompares { get; set; } = new();

    public List<TextNodeDefinition> TextNodes { get; set; } = new();

    public List<ImageSourceDefinition> ImageSources { get; set; } = new();

    public List<ImageOutputDefinition> ImageOutputs { get; set; } = new();

    public List<CropDefinition> Crops { get; set; } = new();

    public List<ColorDiffDefinition> ColorDiffs { get; set; } = new();

    public List<ImgArithmeticDefinition> ImgArithmetics { get; set; } = new();

    public List<CreatePointDefinition> CreatePoints { get; set; } = new();

    public List<CreateLineDefinition> CreateLines { get; set; } = new();

    public List<CreateRectDefinition> CreateRects { get; set; } = new();

    public List<CreateCircleDefinition> CreateCircles { get; set; } = new();

    public List<ObjectCountingDefinition> ObjectCountings { get; set; } = new();


    public List<PlcModel> Plcs { get; set; } = new();

    public List<PlcTag> PlcTags { get; set; } = new();

    public List<PlcReadDefinition> PlcReads { get; set; } = new();

    public List<PlcWriteDefinition> PlcWrites { get; set; } = new();

    public List<PlcWaitDefinition> PlcWaits { get; set; } = new();

    public List<PlcTriggerDefinition> PlcTriggers { get; set; } = new();

    public List<PlcBatchReadDefinition> PlcBatchReads { get; set; } = new();

    public List<PlcBatchWriteDefinition> PlcBatchWrites { get; set; } = new();

    public List<ResultTransferDefinition> ResultTransfers { get; set; } = new();

    public List<DbModel> Databases { get; set; } = new();

    public List<DbNodeDefinition> DbNodes { get; set; } = new();

    public DefectInspectionConfig DefectConfig { get; set; } = new();

    public ChessboardCalibrationData? ChessboardCalibration { get; set; }

    /// <summary>Danh sách Origin riêng theo từng nhánh camera (giữ Origin cũ cho tương thích ngược 1-cam).</summary>
    public List<PointDefinition> Origins { get; set; } = new();

    /// <summary>Danh sách node MasterJudge tổng hợp kết quả từ nhiều nhánh camera.</summary>
    public List<MasterJudgeDefinition> MasterJudges { get; set; } = new();

    /// <summary>Cấu hình đồng bộ trigger và RAM guard cho Job nhiều camera.</summary>
    public MultiCameraSyncConfig MultiCameraSync { get; set; } = new();

    /// <summary>True khi Job có ít nhất 2 ImageSource đang bật.</summary>
    public bool IsMultiCameraJob => ImageSources != null && ImageSources.Count(s => s != null && s.IsEnabled) > 1;
}

public enum ImageOutputFormat
{
    PNG,
    JPG,
    BMP
}

public enum ImageOutputCondition
{
    Always,
    OnPass,
    OnFail
}

public sealed class ImageOutputDefinition
{
    public string Name { get; set; } = string.Empty;

    public string InputNodeName { get; set; } = string.Empty;

    public string SaveFolderPath { get; set; } = @"C:\VisionOutput";

    public string FileNameFormat { get; set; } = "IMG_{ProductName}_{YYYY}{MM}{DD}_{HH}{mm}{ss}_{Count}";

    public ImageOutputFormat Format { get; set; } = ImageOutputFormat.JPG;

    public bool EnableOutput { get; set; } = true;

    public bool IncludeOverlay { get; set; } = true;

    public bool ShowRoi { get; set; } = false;

    public bool ShowResultTable { get; set; } = true;

    public int TextFontSize { get; set; } = 18;

    public double OverlayScale { get; set; } = 1.0;

    public ImageOutputCondition SaveCondition { get; set; } = ImageOutputCondition.Always;

    /// <summary>
    /// Tự động tổ chức thư mục con theo cấu trúc: {SaveFolderPath}/{ProductName}/{yyyy-MM-dd}/{SessionCode}
    /// </summary>
    public bool OrganizeByProductDateSession { get; set; } = true;
}

public sealed class TextColorConditionDefinition
{
    public string Expression { get; set; } = string.Empty;

    public string Color { get; set; } = "#FF00FF00";
}

public sealed class TextNodeDefinition
{
    public string Name { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public int X { get; set; }

    public int Y { get; set; }

    public string DefaultColor { get; set; } = "#FFFFFFFF";

    public List<TextColorConditionDefinition> Conditions { get; set; } = new();
}

public sealed class EdgePairDefinition
{
    public string Name { get; set; } = string.Empty;

    public string RefA { get; set; } = string.Empty;

    public string RefB { get; set; } = string.Empty;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }
}

public sealed class AngleDefinition
{
    public string Name { get; set; } = string.Empty;

    public string LineA { get; set; } = string.Empty;

    public string LineB { get; set; } = string.Empty;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }
}

public enum CaliperOrientation
{
    Vertical = 0,
    Horizontal = 1
}

public enum EdgePolarity
{
    Any = 0,
    DarkToLight = 1,
    LightToDark = 2
}

public enum EdgeSelection
{
    MaxStrength = 0,
    First = 1,
    Last = 2
}

public sealed class CaliperDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public CaliperOrientation Orientation { get; set; } = CaliperOrientation.Vertical;

    public EdgePolarity Polarity { get; set; } = EdgePolarity.Any;

    public int StripCount { get; set; } = 10;

    public int StripWidth { get; set; } = 7;

    public int StripLength { get; set; } = 60;

    public double MinEdgeStrength { get; set; } = 10.0;
}

public sealed class LinePairDetectionDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public int Canny1 { get; set; } = 50;

    public int Canny2 { get; set; } = 150;

    public int HoughThreshold { get; set; } = 60;

    public int MinLineLength { get; set; } = 50;

    public int MaxLineGap { get; set; } = 20;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }
}

public sealed class CodeDetectionDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public List<CodeSymbology> Symbologies { get; set; } = new();

    public bool TryHarder { get; set; } = true;

    public string ExpectedText { get; set; } = string.Empty;
}

public enum OcrEngineMode
{
    NonAi_Heuristic = 0,
    Ai_DeepLearning = 1,
    HeuristicFast = 0,
    DeepLearningOnnx = 1,
    HybridAuto = 2
}

public enum OcrMatchingMode
{
    AnyText = 0,
    ExactMatch = 1,
    RegexPattern = 2,
    Contains = 3
}

public enum OcrBinarizeMethod
{
    Sauvola = 0,
    Otsu = 1,
    AdaptiveThreshold = 2,
    AdaptiveMean = 2,
    AdaptiveGaussian = 3
}

public sealed class OcrDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public OcrEngineMode Engine { get; set; } = OcrEngineMode.HeuristicFast;
    public OcrEngineMode EngineMode
    {
        get => Engine;
        set => Engine = value;
    }

    public OcrMatchingMode MatchingMode { get; set; } = OcrMatchingMode.AnyText;

    public string ExpectedText { get; set; } = string.Empty;

    public string RegexPattern { get; set; } = string.Empty;

    public string CharWhitelist { get; set; } = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-/. :";
    public string WhitelistChars
    {
        get => CharWhitelist;
        set => CharWhitelist = value;
    }

    public double MinConfidence { get; set; } = 0.5;

    public bool InvertImage { get; set; } = false;
    public bool InvertPolarity
    {
        get => InvertImage;
        set => InvertImage = value;
    }

    public bool EnableDotMatrixConnector { get; set; } = false;

    public int DotMatrixKernelSize { get; set; } = 3;

    public int MinCharArea { get; set; } = 20;

    public int MaxCharArea { get; set; } = 50000;

    public int CharSpacingThreshold { get; set; } = 0;

    public string OnnxModelPath { get; set; } = string.Empty;

    public OcrBinarizeMethod BinarizeMethod { get; set; } = OcrBinarizeMethod.Sauvola;

    public List<OcrUserCharacterTemplate> TrainedCharacters { get; set; } = new();
}

public sealed class OcrUserCharacterTemplate
{
    public char Character { get; set; } = ' ';
    public string ImageBase64 { get; set; } = string.Empty;
    public int Width { get; set; } = 24;
    public int Height { get; set; } = 32;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public enum PreprocessRoiShape
{
    Rectangle = 0,
    Circle = 1,
    Polygon = 2
}

public enum PreprocessRoiMode
{
    Include = 0,
    Exclude = 1
}

public enum PreprocessMaskColor
{
    Black = 0,
    White = 1
}

public sealed class PreprocessRoiDefinition : System.ComponentModel.INotifyPropertyChanged
{
    private PreprocessRoiShape _shape = PreprocessRoiShape.Rectangle;
    private PreprocessRoiMode _mode = PreprocessRoiMode.Include;
    private bool _followOrigin = true;
    private int _x = 50;
    private int _y = 50;
    private int _width = 200;
    private int _height = 200;
    private double _angle = 0.0;
    private int _circleCenterX = 150;
    private int _circleCenterY = 150;
    private int _circleRadius = 50;
    private List<Point2dModel> _polygonPoints = new();

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }

    public PreprocessRoiShape Shape
    {
        get => _shape;
        set => SetField(ref _shape, value);
    }

    public PreprocessRoiMode Mode
    {
        get => _mode;
        set => SetField(ref _mode, value);
    }

    /// <summary>
    /// Cho phép Masking ROI tự động xoay và tịnh tiến theo vị trí thực tế của con hàng (Origin).
    /// </summary>
    public bool FollowOrigin
    {
        get => _followOrigin;
        set => SetField(ref _followOrigin, value);
    }

    // Rectangle
    public int X
    {
        get => _x;
        set => SetField(ref _x, value);
    }

    public int Y
    {
        get => _y;
        set => SetField(ref _y, value);
    }

    public int Width
    {
        get => _width;
        set => SetField(ref _width, value);
    }

    public int Height
    {
        get => _height;
        set => SetField(ref _height, value);
    }

    public double Angle
    {
        get => _angle;
        set => SetField(ref _angle, value);
    }

    // Circle (Center X, Y, Radius)
    public int CircleCenterX
    {
        get => _circleCenterX;
        set => SetField(ref _circleCenterX, value);
    }

    public int CircleCenterY
    {
        get => _circleCenterY;
        set => SetField(ref _circleCenterY, value);
    }

    public int CircleRadius
    {
        get => _circleRadius;
        set => SetField(ref _circleRadius, value);
    }

    // Polygon
    public List<Point2dModel> PolygonPoints
    {
        get => _polygonPoints;
        set => SetField(ref _polygonPoints, value);
    }
}

public sealed class PreprocessNodeDefinition
{
    public string Name { get; set; } = string.Empty;

    public PreprocessSettings Settings { get; set; } = new();

    public List<PreprocessRoiDefinition> Rois { get; set; } = new();
}

public sealed class ConditionDefinition
{
    public string Name { get; set; } = string.Empty;

    public int InputCount { get; set; } = 2;

    public string Expression { get; set; } = string.Empty;
}

public sealed class BlobDetectionDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi InspectRoi { get; set; } = new();

    public List<BlobRoiDefinition> Rois { get; set; } = new();

    public BlobPolarity Polarity { get; set; } = BlobPolarity.DarkOnLight;

    public BlobCountingMode CountingMode { get; set; } = BlobCountingMode.Separate;

    public BlobSpecMode SpecMode { get; set; } = BlobSpecMode.Pixel;

    public bool FilterContainedBlobs
    {
        get => CountingMode == BlobCountingMode.ExcludeContained;
        set => CountingMode = value ? BlobCountingMode.ExcludeContained : BlobCountingMode.Separate;
    }

    public int Threshold { get; set; } = 128;

    public int MinBlobArea { get; set; } = 10;

    public int MaxBlobArea { get; set; } = 5000;

    public int MaxAllowedBlobs { get; set; } = 0;

    public double MinBlobDistance { get; set; } = 0.0;

    public double MaxBlobWidth { get; set; } = 0.0;

    public double MaxBlobLength { get; set; } = 0.0;
}

public sealed class BlobRoiDefinition
{
    public Roi Roi { get; set; } = new();

    public BlobRoiMode Mode { get; set; } = BlobRoiMode.Include;
}

public sealed class SurfaceCompareDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi TemplateRoi { get; set; } = new();

    public string TemplateImageFile { get; set; } = string.Empty;

    public Roi InspectRoi { get; set; } = new();

    public List<SurfaceCompareRoiDefinition> Rois { get; set; } = new();

    public int DiffThreshold { get; set; } = 25;

    public int MinBlobArea { get; set; } = 10;

    public int MaxBlobArea { get; set; } = 5000;
    
    public int MinCount { get; set; } = 0;

    public int MaxCount { get; set; } = 0;

    public int MorphKernel { get; set; } = 3;

    public int EdgeTolerancePx { get; set; } = 0;

    public SurfaceCompareAlgorithm Algorithm { get; set; } = SurfaceCompareAlgorithm.AbsDiff;

    public int SsimWindowSize { get; set; } = 7;

    public double SsimThreshold { get; set; } = 0.85;

    public double GradientWeight { get; set; } = 0.5;

    public bool AutoAlign { get; set; } = false;

    public int AutoAlignMaxShiftPx { get; set; } = 5;

    public double AutoAlignMaxAngleDeg { get; set; } = 0.0;

    public bool NormalizeLighting { get; set; } = false;

    public bool SubPixelAlign { get; set; } = false;
}

public enum SurfaceCompareAlgorithm
{
    AbsDiff = 0,
    SSIM = 1,
    GradientAdaptive = 2,
    EdgeCompare = 3
}

public enum ContourMatchMethod
{
    HuMoments = 0,
    HausdorffDistance = 1,
    AreaPerimeterDiff = 2
}

public sealed class ContourCompareDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi TemplateRoi { get; set; } = new();

    public string TemplateImageFile { get; set; } = string.Empty;

    public Roi InspectRoi { get; set; } = new();

    public string PreprocessChoice { get; set; } = string.Empty;

    public double CannyThreshold1 { get; set; } = 50;

    public double CannyThreshold2 { get; set; } = 150;

    public int MinContourArea { get; set; } = 50;

    public ContourMatchMethod MatchMethod { get; set; } = ContourMatchMethod.HuMoments;

    public double MaxShapeMatchScore { get; set; } = 0.10;

    public double MaxHausdorffDistPx { get; set; } = 5.0;

    public double MaxAreaDiffPercent { get; set; } = 5.0;

    public bool AutoAlign { get; set; } = false;

    public int AutoAlignMaxShiftPx { get; set; } = 10;

    public double AutoAlignMaxAngleDeg { get; set; } = 0.0;

    public bool SubPixelAlign { get; set; } = false;
}

public sealed class SurfaceCompareRoiDefinition
{
    public Roi Roi { get; set; } = new();

    public BlobRoiMode Mode { get; set; } = BlobRoiMode.Include;
}

public sealed class ToolGraph
{
    public List<ToolGraphNode> Nodes { get; set; } = new();

    public List<ToolGraphEdge> Edges { get; set; } = new();

    /// <summary>Danh sách khung Swimlane bao quanh từng nhánh camera (Approach 1).</summary>
    public List<ToolGraphGroupBox> GroupBoxes { get; set; } = new();
}

public sealed class ToolGraphNode
{
    public string Id { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string RefName { get; set; } = string.Empty;

    public double X { get; set; }

    public double Y { get; set; }

    public int InputCount { get; set; } = 1;
}

public sealed class ToolGraphEdge
{
    public string FromNodeId { get; set; } = string.Empty;

    public string ToNodeId { get; set; } = string.Empty;

    public string FromPort { get; set; } = string.Empty;

    public string ToPort { get; set; } = string.Empty;
}

public sealed class PreprocessSettings
{
    public IlluminationCorrectionPreset IlluminationCorrection { get; set; } = IlluminationCorrectionPreset.None;

    public int IlluminationKernel { get; set; } = 51;

    public double ClaheClipLimit { get; set; } = 2.0;

    public int ClaheTileGrid { get; set; } = 8;

    public bool UseGray { get; set; } = true;

    public bool UseGaussianBlur { get; set; }
    public int BlurKernel { get; set; } = 3;

    public bool UseThreshold { get; set; }
    public PreprocessThresholdType ThresholdType { get; set; } = PreprocessThresholdType.Binary;
    public int ThresholdValue
    {
        get => ThresholdLow;
        set => ThresholdLow = value;
    }
    public int ThresholdLow { get; set; } = 128;
    public int ThresholdHigh { get; set; } = 255;
    public bool InvertBinary { get; set; }

    public int MaskWidth { get; set; } = 11;
    public int MaskHeight { get; set; } = 11;
    public double LocalOffset { get; set; } = 10.0;
    public bool InvertLocal { get; set; }

    public bool UseCanny { get; set; }
    public int Canny1 { get; set; } = 50;
    public int Canny2 { get; set; } = 150;

    public bool UseMorphology { get; set; }
    public PreprocessMorphShape MorphShape { get; set; } = PreprocessMorphShape.Rect;
    public PreprocessMorphType MorphType { get; set; } = PreprocessMorphType.Close;
    public int MorphKernelSize { get; set; } = 3;
    public int MorphIterations { get; set; } = 1;

    // Sauvola threshold
    public double SauvolaK { get; set; } = 0.2;
    public double SauvolaR { get; set; } = 128.0;

    // Noise reduction
    public bool UseMedianBlur { get; set; }
    public int MedianKernel { get; set; } = 3;
    public bool UseBilateralFilter { get; set; }
    public int BilateralDiameter { get; set; } = 5;
    public double BilateralSigmaColor { get; set; } = 50.0;
    public double BilateralSigmaSpace { get; set; } = 50.0;

    // Gradient / Edge
    public PreprocessGradientType GradientType { get; set; } = PreprocessGradientType.None;
    public int GradientKernel { get; set; } = 3;
    public double GradientScale { get; set; } = 1.0;

    // Intensity / Contrast / Channel
    public PreprocessColorChannel ColorChannel { get; set; } = PreprocessColorChannel.All;
    public bool UseGamma { get; set; }
    public double GammaValue { get; set; } = 1.0;
    public bool UseAutoContrast { get; set; }
    public bool InvertColors { get; set; }

    // Auto Edge Mode
    public bool UseAutoEdge { get; set; }
    public AutoEdgeMethod AutoEdgeMethod { get; set; } = AutoEdgeMethod.Ensemble;
    public double AutoEdgeMinConfidence { get; set; } = 0.6;
    public bool AutoEdgeInvert { get; set; }

    // Brightness & Contrast
    public bool UseBrightnessContrast { get; set; }
    public double ContrastAlpha { get; set; } = 1.0;
    public double BrightnessBeta { get; set; } = 0.0;

    // Intensity Levels (Black/White Point)
    public bool UseIntensityLevels { get; set; }
    public int LevelsBlackPoint { get; set; } = 0;
    public int LevelsWhitePoint { get; set; } = 255;

    // Histogram Equalization / Percentile Contrast Stretch / Sigmoid
    public bool UseHistogramEqualization { get; set; }
    public bool UseContrastStretch { get; set; }
    public double ContrastLowPercentile { get; set; } = 1.0;
    public double ContrastHighPercentile { get; set; } = 99.0;
    public bool UseSigmoidContrast { get; set; }
    public double SigmoidGain { get; set; } = 5.0;
    public double SigmoidCutoff { get; set; } = 0.5;

    // HSV Color Range Filter
    public bool UseColorRangeFilter { get; set; }
    public int ColorRangeHueMin { get; set; } = 0;
    public int ColorRangeHueMax { get; set; } = 179;
    public int ColorRangeSatMin { get; set; } = 40;
    public int ColorRangeSatMax { get; set; } = 255;
    public int ColorRangeValMin { get; set; } = 40;
    public int ColorRangeValMax { get; set; } = 255;
    public bool ColorRangeInvert { get; set; }
    public bool ColorRangeOutputBinary { get; set; } = true;

    // Denoising bổ sung
    public bool UseBoxBlur { get; set; }
    public int BoxKernel { get; set; } = 3;
    public bool UseGuidedFilter { get; set; }
    public int GuidedRadius { get; set; } = 4;
    public double GuidedEps { get; set; } = 100.0;
    public bool UseNlMeansDenoise { get; set; }
    public double NlMeansH { get; set; } = 7.0;
    public int NlMeansTemplateWindow { get; set; } = 7;
    public int NlMeansSearchWindow { get; set; } = 21;

    // Sharpening / DoG / Gabor
    public bool UseSharpen { get; set; }
    public PreprocessSharpenMethod SharpenMethod { get; set; } = PreprocessSharpenMethod.UnsharpMask;
    public double SharpenAmount { get; set; } = 1.5;
    public int SharpenRadius { get; set; } = 3;
    public int SharpenThreshold { get; set; } = 0;
    public bool UseDoG { get; set; }
    public double DoGSigma1 { get; set; } = 1.0;
    public double DoGSigma2 { get; set; } = 3.0;
    public bool DoGNormalize { get; set; } = true;
    public bool UseGaborFilter { get; set; }
    public int GaborKernelSize { get; set; } = 11;
    public double GaborSigma { get; set; } = 3.0;
    public double GaborThetaDeg { get; set; } = 0.0;
    public double GaborLambda { get; set; } = 8.0;
    public double GaborGamma { get; set; } = 0.5;

    // FFT Frequency Domain Filter
    public bool UseFftFilter { get; set; }
    public PreprocessFftFilterType FftFilterType { get; set; } = PreprocessFftFilterType.LowPass;
    public PreprocessFftWindowType FftWindowType { get; set; } = PreprocessFftWindowType.Gaussian;
    public double FftCutoffLow { get; set; } = 15.0;
    public double FftCutoffHigh { get; set; } = 50.0;
    public int FftButterworthOrder { get; set; } = 2;
    public double FftNotchStrength { get; set; } = 3.0;
    public bool FftNormalizeOutput { get; set; }

    // Auto Canny & Threshold bổ sung & Post-Binary Cleanup
    public bool UseAutoCanny { get; set; }
    public double AutoCannySigma { get; set; } = 0.33;
    public double NiblackK { get; set; } = -0.2;
    public double BradleyT { get; set; } = 15.0;
    public bool UseFillHoles { get; set; }
    public bool UseAreaFilter { get; set; }
    public int AreaFilterMinPx { get; set; } = 20;
    public int AreaFilterMaxPx { get; set; } = 0;

    /// <summary>
    /// Màu nền cho vùng bị che khi áp dụng ROI Masking (Include/Exclude): Đen (0) hoặc Trắng (255).
    /// </summary>
    public PreprocessMaskColor MaskColor { get; set; } = PreprocessMaskColor.Black;

    /// <summary>
    /// Trả về true nếu có ít nhất một thuật toán lọc/xử lý nào đó đang được kích hoạt.
    /// </summary>
    public bool HasAnyActiveFilter()
    {
        return IlluminationCorrection != IlluminationCorrectionPreset.None
            || UseGaussianBlur
            || UseThreshold
            || UseCanny
            || UseMorphology
            || UseMedianBlur
            || UseBilateralFilter
            || GradientType != PreprocessGradientType.None
            || ColorChannel != PreprocessColorChannel.All
            || UseGamma
            || UseAutoContrast
            || InvertColors
            || UseAutoEdge
            || UseBrightnessContrast
            || UseIntensityLevels
            || UseHistogramEqualization
            || UseContrastStretch
            || UseSigmoidContrast
            || UseColorRangeFilter
            || UseBoxBlur
            || UseGuidedFilter
            || UseNlMeansDenoise
            || UseSharpen
            || UseDoG
            || UseGaborFilter
            || UseFftFilter
            || UseFillHoles
            || UseAreaFilter;
    }
}

public enum PreprocessThresholdType
{
    Binary = 0,
    Local = 1,
    Otsu = 2,
    Triangle = 3,
    Sauvola = 4,
    AdaptiveMean = 5,
    Niblack = 6,
    Wolf = 7,
    Bradley = 8,
    Truncate = 9,
    ToZero = 10,
    ToZeroInv = 11,
    Hysteresis = 12
}

public enum PreprocessMorphShape
{
    Rect = 0,
    Cross = 1,
    Ellipse = 2
}

public enum PreprocessMorphType
{
    Close = 0,
    Open = 1,
    Erode = 2,
    Dilate = 3,
    Gradient = 4,
    TopHat = 5,
    BlackHat = 6,
    Skeleton = 7,
    OpenClose = 8,
    CloseOpen = 9
}

public enum PreprocessGradientType
{
    None = 0,
    Sobel = 1,
    Scharr = 2,
    Laplacian = 3,
    MorphGradient = 4,
    SobelX = 5,
    SobelY = 6,
    ScharrX = 7,
    ScharrY = 8,
    Prewitt = 9,
    RobertsCross = 10,
    LoG = 11
}

public enum PreprocessColorChannel
{
    All = 0,
    Red = 1,
    Green = 2,
    Blue = 3,
    Hue = 4,
    Saturation = 5,
    Value = 6,
    Lab_L = 7,
    Lab_a = 8,
    Lab_b = 9,
    YCrCb_Y = 10,
    YCrCb_Cr = 11,
    YCrCb_Cb = 12,
    GrayMax = 13,
    GrayMin = 14,
    RedMinusGreen = 15,
    BlueMinusRed = 16
}

public enum AutoEdgeMethod
{
    ScharrOtsu = 0,
    BackgroundDiffTriangle = 1,
    MorphGradientSauvola = 2,
    LabLumaOtsu = 3,
    Ensemble = 4
}

public enum IlluminationCorrectionPreset
{
    None = 0,
    BackgroundSubtract = 1,
    FlatFieldNormalize = 2,
    Clahe = 3,
    TopHatIllumination = 4,
    BlackHatIllumination = 5,
    RetinexSSR = 6,
    DivisiveNormalize = 7
}

public enum PreprocessSharpenMethod
{
    UnsharpMask = 0,
    LaplacianSharpen = 1,
    HighBoost = 2,
    Emphasize = 3
}

public enum PreprocessFftFilterType
{
    LowPass = 0,
    HighPass = 1,
    BandPass = 2,
    BandStop = 3,
    AutoNotch = 4
}

public enum PreprocessFftWindowType
{
    Gaussian = 0,
    Butterworth = 1,
    Ideal = 2
}

public enum OriginAlgorithm
{
    ShapeBased = 0,
    TemplateMatch = 1,
    FeatureBased = 2,
    TemplateMatchPyramid = 3,
    ShapePyramid = 4,
    MvpShapeMatch = 5,
    MvpShapeMatch2 = 8,
    MvpShapeMatch3 = 9,
    MvpShapeMatchInt8 = 10
}

public enum DetectionRoiMode
{
    PartGraph = 0,
    FullGraph = 1
}

public enum PointFindAlgorithm
{
    TemplateMatch = 0,
    EdgePoint = 1,
    FeatureBased = 2,
    ShapeBased = 3,
    ShapePyramid = 4,
    MvpShapeMatch = 5,
    MvpShapePyramid = 6,
    MvpShapeMatch2 = 8,
    MvpShapeMatch3 = 9,
    MvpShapeMatchInt8 = 10
}

public sealed class EdgePointSettings
{
    public CaliperOrientation Orientation { get; set; } = CaliperOrientation.Vertical;

    public EdgePolarity Polarity { get; set; } = EdgePolarity.Any;

    public int StripCount { get; set; } = 10;

    public int StripWidth { get; set; } = 7;

    public int StripLength { get; set; } = 60;

    public double MinEdgeStrength { get; set; } = 10.0;
}

public sealed class PointDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public Roi TemplateRoi { get; set; } = new();

    public string TemplateImageFile { get; set; } = string.Empty;

    public ShapeModelDefinition? ShapeModel { get; set; }

    public double MatchScoreThreshold { get; set; } = 0.8;

    public double MinScore
    {
        get => MatchScoreThreshold;
        set => MatchScoreThreshold = value;
    }

    public PointFindAlgorithm Algorithm { get; set; } = PointFindAlgorithm.TemplateMatch;

    public OriginAlgorithm OriginAlgorithm { get; set; } = OriginAlgorithm.MvpShapeMatch2;

    public double MinAngle { get; set; } = -20.0;
    public double MaxAngle { get; set; } = 20.0;
    public double AngleStep { get; set; } = 1.0;

    public EdgePointSettings EdgePoint { get; set; } = new();

    public Point2dModel WorldPosition { get; set; } = new();

    public Point2dModel OffsetPx { get; set; } = new();

    public int EdgeThresholdMin { get; set; } = 50;
    
    public int EdgeThresholdMax { get; set; } = 150;

    // Chinese MVP Software Shape Matching properties
    public bool MvpAutoThresh { get; set; } = true;

    public int MvpEdgeThreshold { get; set; } = 19;

    public int MvpLengthThreshold { get; set; } = 13;

    public int MvpMaxPyramidLayers { get; set; } = 6;

    public bool MvpLockOriginCenter { get; set; } = true;

    public double MvpOriginX { get; set; }

    public double MvpOriginY { get; set; }

    public DetectionRoiMode MvpDetectionRoiMode { get; set; } = DetectionRoiMode.PartGraph;

    public byte[]? MvpEraserMask { get; set; }
}

public sealed class ShapeModelDefinition
{
    public int TemplateWidth { get; set; }
    public int TemplateHeight { get; set; }

    public int BinCount { get; set; } = 16;

    public int FeatureCount { get; set; }

    public List<ShapeFeatureDefinition> Features { get; set; } = new();
}

public sealed class ShapeFeatureDefinition
{
    public int Dx { get; set; }
    public int Dy { get; set; }

    public int Bin { get; set; }

    public int Weight { get; set; }
}

public sealed class LineToolDefinition
{
    public string Name { get; set; } = string.Empty;

    public Roi SearchRoi { get; set; } = new();

    public int Canny1 { get; set; } = 50;

    public int Canny2 { get; set; } = 150;

    public int HoughThreshold { get; set; } = 50;

    public int MinLineLength { get; set; } = 30;

    public int MaxLineGap { get; set; } = 10;
}

public sealed class Roi
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Angle { get; set; } = 0.0;
}

public sealed class LineDistance
{
    public string Name { get; set; } = string.Empty;

    public string PointA { get; set; } = string.Empty;
    public string PointB { get; set; } = string.Empty;

    public double Nominal { get; set; }
    public double TolerancePlus { get; set; }
    public double ToleranceMinus { get; set; }
}

public enum SegmentLineDistanceMode
{
    ClosestPointOnSegmentToInfiniteLine = 0,
    FarthestPointOnSegmentToInfiniteLine = 1,
    MidpointToInfiniteLine = 2
}

public enum SegmentLineExtensionMode
{
    ActualDetectedSegment = 0,
    ExtendToSearchRoiBounds = 1
}

public sealed class SegmentLineDistance
{
    public string Name { get; set; } = string.Empty;

    public string LineA { get; set; } = string.Empty; // Segment Line

    public string LineB { get; set; } = string.Empty; // Infinite Line

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }

    public SegmentLineDistanceMode Mode { get; set; } = SegmentLineDistanceMode.ClosestPointOnSegmentToInfiniteLine;

    public SegmentLineExtensionMode ExtensionMode { get; set; } = SegmentLineExtensionMode.ActualDetectedSegment;
}

public sealed class LineToLineDistance
{
    public string Name { get; set; } = string.Empty;

    public string LineA { get; set; } = string.Empty;

    public string LineB { get; set; } = string.Empty;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }

    public LineLineDistanceMode Mode { get; set; } = LineLineDistanceMode.ClosestPointsOnSegments;
}

public sealed class PointToLineDistance
{
    public string Name { get; set; } = string.Empty;

    public string Point { get; set; } = string.Empty;

    public string Line { get; set; } = string.Empty;

    public double Nominal { get; set; }

    public double TolerancePlus { get; set; }

    public double ToleranceMinus { get; set; }

    public PointLineDistanceMode Mode { get; set; } = PointLineDistanceMode.PointToSegment;
}

public sealed class DefectInspectionConfig
{
    public Roi InspectRoi { get; set; } = new();

    public int ThresholdWhite { get; set; } = 220;
    public int ThresholdBlack { get; set; } = 30;

    public int MinBlobSize { get; set; } = 10;
    public int MaxBlobSize { get; set; } = 5000;
}

public sealed class Point2dModel : System.ComponentModel.INotifyPropertyChanged
{
    private double _x;
    private double _y;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }

    public double X
    {
        get => _x;
        set => SetField(ref _x, value);
    }

    public double Y
    {
        get => _y;
        set => SetField(ref _y, value);
    }
}

public sealed class CropDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public Roi CropRoi { get; set; } = new();
}

public sealed class ColorDiffDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public Roi InspectRoi { get; set; } = new();

    public bool UseRefColor { get; set; } = true;
    public double RefL { get; set; } = 100.0;
    public double RefA { get; set; } = 0.0;
    public double RefB { get; set; } = 0.0;

    public Roi RefRoi { get; set; } = new();

    public double MaxDeltaE { get; set; } = 5.0;
}

public enum ImgArithmeticOp
{
    ADD = 0,
    SUB = 1,
    MIN = 2,
    MAX = 3,
    BIT_AND = 4,
    BIT_OR = 5,
    BIT_XOR = 6,
    BIT_NOT = 7
}

public sealed class ImgArithmeticDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRefA { get; set; } = string.Empty;
    public string ImageSourceRefB { get; set; } = string.Empty;
    public ImgArithmeticOp Op { get; set; } = ImgArithmeticOp.SUB;
    public double WeightA { get; set; } = 1.0;
    public double WeightB { get; set; } = 1.0;
    public double Offset { get; set; } = 0.0;
}

public enum RectAnchorPosition
{
    TopLeft = 0,
    TopCenter = 1,
    TopRight = 2,
    MiddleLeft = 3,
    MiddleCenter = 4,
    MiddleRight = 5,
    BottomLeft = 6,
    BottomCenter = 7,
    BottomRight = 8
}

public enum CreateLineMode
{
    TwoPoints = 0,
    PointAndAngle = 1
}

public enum CreateCircleMode
{
    CenterAndRadius = 0,
    TwoPoints = 1
}

public sealed class CreatePointDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public string PointRef { get; set; } = string.Empty;
    public double X { get; set; } = 0.0;
    public double Y { get; set; } = 0.0;
}

public sealed class CreateLineDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public CreateLineMode Mode { get; set; } = CreateLineMode.TwoPoints;
    
    // TwoPoints mode
    public string Point1Ref { get; set; } = string.Empty;
    public double X1 { get; set; } = 0.0;
    public double Y1 { get; set; } = 0.0;
    public string Point2Ref { get; set; } = string.Empty;
    public double X2 { get; set; } = 100.0;
    public double Y2 { get; set; } = 100.0;

    // PointAndAngle mode
    public string PointRef { get; set; } = string.Empty;
    public double X { get; set; } = 0.0;
    public double Y { get; set; } = 0.0;
    public double Angle { get; set; } = 0.0;
    public double Length { get; set; } = 200.0;
}

public sealed class CreateRectDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public string PointRef { get; set; } = string.Empty;
    public double X { get; set; } = 0.0;
    public double Y { get; set; } = 0.0;
    public double Width { get; set; } = 100.0;
    public double Height { get; set; } = 80.0;
    public double Angle { get; set; } = 0.0;
    public RectAnchorPosition Anchor { get; set; } = RectAnchorPosition.TopLeft;
}

public sealed class CreateCircleDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ImageSourceRef { get; set; } = string.Empty;
    public CreateCircleMode Mode { get; set; } = CreateCircleMode.CenterAndRadius;

    // Center point
    public string CenterPointRef { get; set; } = string.Empty;
    public double CenterX { get; set; } = 0.0;
    public double CenterY { get; set; } = 0.0;

    // CenterAndRadius mode
    public double Radius { get; set; } = 50.0;

    // TwoPoints mode (Boundary point on circle)
    public string BoundaryPointRef { get; set; } = string.Empty;
    public double BoundaryX { get; set; } = 50.0;
    public double BoundaryY { get; set; } = 0.0;
}
