using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Application.OQC;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public bool IsBlobDetectionNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase);
        public bool IsNodeSelected => SelectedNode is not null;
        public bool IsSurfaceCompareNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase);
        public bool IsContourCompareNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase);
        public bool IsLinePairDetectionNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase);
        public bool IsEdgePairDetectNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase);
        public bool IsCircleFinderNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase);
        public bool IsDiameterNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "Diameter", StringComparison.OrdinalIgnoreCase);
        public bool IsEdgePairNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "EdgePair", StringComparison.OrdinalIgnoreCase);
        public bool IsCodeDetectionNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase);
        public bool IsOcrNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "OCR", StringComparison.OrdinalIgnoreCase);
        public bool IsResultViewNode => SelectedNode is not null && string.Equals(SelectedNode.Type, "ResultView", StringComparison.OrdinalIgnoreCase);

        private void RaiseToolPropertyPanelsChanged()
        {
            SyncSelectedDbNode(SelectedNode);
            RefreshAutoTunePanelState();
            // 1. Cập nhật cờ hiển thị các Card công cụ trên ToolEditorView (để WPF ẩn/hiện đúng panel)
            OnPropertyChanged(nameof(IsPreprocessNode));
            OnPropertyChanged(nameof(IsLineNode));
            OnPropertyChanged(nameof(IsCaliperNode));
            OnPropertyChanged(nameof(IsOriginNode));
            OnPropertyChanged(nameof(IsPointNode));
            OnPropertyChanged(nameof(IsAnyDistanceNode));
            OnPropertyChanged(nameof(IsDistanceNode));
            OnPropertyChanged(nameof(IsLineLineDistanceNode));
            OnPropertyChanged(nameof(IsPointLineDistanceNode));
            OnPropertyChanged(nameof(IsSegmentLineDistanceNode));
            OnPropertyChanged(nameof(IsAngleNode));
            OnPropertyChanged(nameof(IsEdgePairNode));
            OnPropertyChanged(nameof(IsEdgePairDetectNode));
            OnPropertyChanged(nameof(IsDiameterNode));
            OnPropertyChanged(nameof(IsDistanceCalibratableNode));
            OnPropertyChanged(nameof(IsConditionNode));
            OnPropertyChanged(nameof(IsMasterJudgeNode));
            OnPropertyChanged(nameof(MasterJudge_Mode));
            OnPropertyChanged(nameof(MasterJudge_IsCustomExpression));
            OnPropertyChanged(nameof(MasterJudge_CustomExpression));
            OnPropertyChanged(nameof(MasterJudge_PassPlcCode));
            OnPropertyChanged(nameof(MasterJudge_NgPlcCode));
            OnPropertyChanged(nameof(MasterJudge_EmitPlcNumericCode));
            OnPropertyChanged(nameof(IsTextNode));
            OnPropertyChanged(nameof(IsImageSourceNode));
            OnPropertyChanged(nameof(IsImageOutputNode));
            OnPropertyChanged(nameof(IsBlobDetectionNode));
            OnPropertyChanged(nameof(IsSurfaceCompareNode));
            OnPropertyChanged(nameof(IsNodeSelected));
            OnPropertyChanged(nameof(IsContourCompareNode));
            OnPropertyChanged(nameof(IsCodeDetectionNode));
            OnPropertyChanged(nameof(IsOcrNode));
            OnPropertyChanged(nameof(IsCropNode));
            OnPropertyChanged(nameof(IsColorDiffNode));
            OnPropertyChanged(nameof(IsImgArithmeticNode));
            OnPropertyChanged(nameof(IsCreatePointNode));
            OnPropertyChanged(nameof(IsCreateLineNode));
            OnPropertyChanged(nameof(IsCreateRectNode));
            OnPropertyChanged(nameof(IsCreateCircleNode));
            OnPropertyChanged(nameof(IsPlcReadNode));
            OnPropertyChanged(nameof(IsPlcWriteNode));
            OnPropertyChanged(nameof(IsPlcWaitNode));
            OnPropertyChanged(nameof(IsPlcTriggerNode));
            OnPropertyChanged(nameof(IsPlcBatchReadNode));
            OnPropertyChanged(nameof(IsPlcBatchWriteNode));
            OnPropertyChanged(nameof(IsResultTransferNode));
            OnPropertyChanged(nameof(IsAnyPlcNode));
            OnPropertyChanged(nameof(IsObjectCountingNode));
            OnPropertyChanged(nameof(SelectedRunValue));
            OnPropertyChanged(nameof(SelectedRunPass));
            OnPropertyChanged(nameof(SelectedRunText));
            OnPropertyChanged(nameof(ShowRoisInSelectedPreview));
            OnPropertyChanged(nameof(ShowRoisInFinalPreview));
            // 2. Targeted Invalidation: Chỉ phát sự kiện thuộc tính chi tiết cho đúng công cụ đang được chọn,
            // triệt tiêu bão DataBinding và cách ly hoàn toàn Disk I/O UI Thread khỏi các công cụ khác.
            if (IsPreprocessNode)
            {
                OnPropertyChanged(nameof(PreprocessRois));
                OnPropertyChanged(nameof(PreprocessMaskColor));
                OnPropertyChanged(nameof(UseGray));
                OnPropertyChanged(nameof(IlluminationCorrection));
                OnPropertyChanged(nameof(IlluminationKernel));
                OnPropertyChanged(nameof(ClaheClipLimit));
                OnPropertyChanged(nameof(ClaheTileGrid));
                OnPropertyChanged(nameof(UseGaussianBlur));
                OnPropertyChanged(nameof(BlurKernel));
                OnPropertyChanged(nameof(UseThreshold));
                OnPropertyChanged(nameof(ThresholdType));
                OnPropertyChanged(nameof(ThresholdValue));
                OnPropertyChanged(nameof(ThresholdLow));
                OnPropertyChanged(nameof(ThresholdHigh));
                OnPropertyChanged(nameof(InvertBinary));
                OnPropertyChanged(nameof(IsThresholdBinary));
                OnPropertyChanged(nameof(IsThresholdLocal));
                OnPropertyChanged(nameof(IsThresholdOtsu));
                OnPropertyChanged(nameof(IsThresholdTriangle));
                OnPropertyChanged(nameof(IsThresholdSauvola));
                OnPropertyChanged(nameof(IsThresholdBinaryOrHysteresis));
                OnPropertyChanged(nameof(IsThresholdSingleValue));
                OnPropertyChanged(nameof(IsThresholdAdaptiveLocal));
                OnPropertyChanged(nameof(IsThresholdSauvolaOrWolf));
                OnPropertyChanged(nameof(IsThresholdNiblack));
                OnPropertyChanged(nameof(IsThresholdBradley));
                OnPropertyChanged(nameof(IsThresholdInvertVisible));
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
                OnPropertyChanged(nameof(MaskWidth));
                OnPropertyChanged(nameof(MaskHeight));
                OnPropertyChanged(nameof(LocalOffset));
                OnPropertyChanged(nameof(InvertLocal));
                OnPropertyChanged(nameof(SauvolaK));
                OnPropertyChanged(nameof(SauvolaR));
                OnPropertyChanged(nameof(UseCanny));
                OnPropertyChanged(nameof(Canny1));
                OnPropertyChanged(nameof(Canny2));
                OnPropertyChanged(nameof(UseMorphology));
                OnPropertyChanged(nameof(MorphShape));
                OnPropertyChanged(nameof(MorphType));
                OnPropertyChanged(nameof(MorphKernelSize));
                OnPropertyChanged(nameof(MorphIterations));
                OnPropertyChanged(nameof(UseMedianBlur));
                OnPropertyChanged(nameof(MedianKernel));
                OnPropertyChanged(nameof(UseBilateralFilter));
                OnPropertyChanged(nameof(BilateralDiameter));
                OnPropertyChanged(nameof(BilateralSigmaColor));
                OnPropertyChanged(nameof(BilateralSigmaSpace));
                OnPropertyChanged(nameof(GradientType));
                OnPropertyChanged(nameof(GradientKernel));
                OnPropertyChanged(nameof(GradientScale));
                OnPropertyChanged(nameof(IsGradientActive));
                OnPropertyChanged(nameof(ColorChannel));
                OnPropertyChanged(nameof(InvertColors));
                OnPropertyChanged(nameof(UseAutoContrast));
                OnPropertyChanged(nameof(UseGamma));
                OnPropertyChanged(nameof(GammaValue));
                OnPropertyChanged(nameof(UseAutoEdge));
                OnPropertyChanged(nameof(AutoEdgeMethod));
                OnPropertyChanged(nameof(AutoEdgeMinConfidence));
                OnPropertyChanged(nameof(AutoEdgeInvert));
                RaisePreprocessFilterPropertiesChanged();
            }
            if (IsOriginNode)
            {
                RefreshOriginTemplatePreview();
                OnPropertyChanged(nameof(AvailableOriginAlgorithms));
                OnPropertyChanged(nameof(Origin_Algorithm));
                OnPropertyChanged(nameof(Origin_MinScore));
                OnPropertyChanged(nameof(Origin_MinAngle));
                OnPropertyChanged(nameof(Origin_MaxAngle));
                OnPropertyChanged(nameof(Origin_AngleStep));
                OnPropertyChanged(nameof(Origin_EdgeThresholdMin));
                OnPropertyChanged(nameof(Origin_EdgeThresholdMax));
                OnPropertyChanged(nameof(IsOriginShapePyramid));
            }
            if (IsPointNode)
            {
                OnPropertyChanged(nameof(AvailablePointFindAlgorithms));
                OnPropertyChanged(nameof(Point_Algorithm));
                OnPropertyChanged(nameof(Point_MinScore));
                OnPropertyChanged(nameof(Point_OffsetX));
                OnPropertyChanged(nameof(Point_OffsetY));
                OnPropertyChanged(nameof(IsPointEdgePointAlgorithm));
                OnPropertyChanged(nameof(Point_Edge_Orientation));
                OnPropertyChanged(nameof(Point_Edge_Polarity));
                OnPropertyChanged(nameof(Point_Edge_StripCount));
                OnPropertyChanged(nameof(Point_Edge_StripWidth));
                OnPropertyChanged(nameof(Point_Edge_StripLength));
                OnPropertyChanged(nameof(Point_Edge_MinEdgeStrength));
                OnPropertyChanged(nameof(PointEdgePreviewEnabled));
                OnPropertyChanged(nameof(PointEdgePreviewImage));
                SyncAvailablePointNames();
                OnPropertyChanged(nameof(AvailablePointNames));
            }
            if (IsLineNode)
            {
                SyncAvailableLineNames();
                OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(Line_Canny1));
                OnPropertyChanged(nameof(Line_Canny2));
                OnPropertyChanged(nameof(Line_HoughThreshold));
                OnPropertyChanged(nameof(Line_MinLineLength));
                OnPropertyChanged(nameof(Line_MaxLineGap));
            }
            if (IsCaliperNode)
            {
                if (SyncAvailableLineNames())
                    OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(AvailableCaliperOrientations));
                OnPropertyChanged(nameof(AvailableEdgePolarities));
                OnPropertyChanged(nameof(Caliper_Orientation));
                OnPropertyChanged(nameof(Caliper_Polarity));
                OnPropertyChanged(nameof(Caliper_StripCount));
                OnPropertyChanged(nameof(Caliper_StripWidth));
                OnPropertyChanged(nameof(Caliper_StripLength));
                OnPropertyChanged(nameof(Caliper_MinEdgeStrength));
                OnPropertyChanged(nameof(Caliper_LastRunFound));
                OnPropertyChanged(nameof(Caliper_LastRunAvgStrength));
            }
            if (IsLinePairDetectionNode)
            {
                if (SyncAvailableLineNames())
                    OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(Lpd_Canny1));
                OnPropertyChanged(nameof(Lpd_Canny2));
                OnPropertyChanged(nameof(Lpd_HoughThreshold));
                OnPropertyChanged(nameof(Lpd_MinLineLength));
                OnPropertyChanged(nameof(Lpd_MaxLineGap));
            }
            if (IsEdgePairNode || IsEdgePairDetectNode)
            {
                SyncAvailableLineNames();
                OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(EdgePair_RefA));
                OnPropertyChanged(nameof(EdgePair_RefB));
                OnPropertyChanged(nameof(Epd_Orientation));
                OnPropertyChanged(nameof(Epd_Polarity));
                OnPropertyChanged(nameof(Epd_StripCount));
                OnPropertyChanged(nameof(Epd_StripWidth));
                OnPropertyChanged(nameof(Epd_StripLength));
                OnPropertyChanged(nameof(Epd_MinEdgeStrength));
                OnPropertyChanged(nameof(Epd_MinEdgeSeparationPx));
            }
            if (IsCircleFinderNode || IsDiameterNode)
            {
                OnPropertyChanged(nameof(AvailableCircleFindAlgorithms));
                OnPropertyChanged(nameof(Cf_Algorithm));
                OnPropertyChanged(nameof(Cf_StripCount));
                OnPropertyChanged(nameof(Cf_StripWidth));
                OnPropertyChanged(nameof(Cf_StripLength));
                OnPropertyChanged(nameof(Cf_Polarity));
                OnPropertyChanged(nameof(Cf_EdgeSelection));
                OnPropertyChanged(nameof(Cf_MinEdgeStrength));
                OnPropertyChanged(nameof(Cf_MinAngleDeg));
                OnPropertyChanged(nameof(Cf_MaxAngleDeg));
                OnPropertyChanged(nameof(Cf_MinRadiusPx));
                OnPropertyChanged(nameof(Cf_MaxRadiusPx));
                OnPropertyChanged(nameof(Cf_HoughDp));
                OnPropertyChanged(nameof(Cf_HoughMinDistPx));
                OnPropertyChanged(nameof(Cf_HoughParam1));
                OnPropertyChanged(nameof(Cf_HoughParam2));
                OnPropertyChanged(nameof(Cf_Canny1));
                OnPropertyChanged(nameof(Cf_Canny2));
                OnPropertyChanged(nameof(Cf_MinCircularity));
                OnPropertyChanged(nameof(AvailableCircleFinderNames));
                OnPropertyChanged(nameof(Cf_NominalDiameter));
            }
            if (IsAnyDistanceNode)
            {
                SyncAvailableDistanceRefNames();
                SyncAvailableLineNames();
                SyncAvailablePointNames();
                OnPropertyChanged(nameof(AvailableDistanceRefNames));
                OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(AvailablePointNames));
                OnPropertyChanged(nameof(Distance_PointA));
                OnPropertyChanged(nameof(Distance_PointB));
                OnPropertyChanged(nameof(LineLineDistance_LineA));
                OnPropertyChanged(nameof(LineLineDistance_LineB));
                OnPropertyChanged(nameof(PointLineDistance_Point));
                OnPropertyChanged(nameof(PointLineDistance_Line));
                OnPropertyChanged(nameof(SegmentLineDistance_LineA));
                OnPropertyChanged(nameof(SegmentLineDistance_LineB));
                OnPropertyChanged(nameof(Angle_LineA));
                OnPropertyChanged(nameof(Angle_LineB));
                OnPropertyChanged(nameof(AvailableLineLineDistanceModes));
                OnPropertyChanged(nameof(AvailablePointLineDistanceModes));
                OnPropertyChanged(nameof(AvailableSegmentLineDistanceModes));
                OnPropertyChanged(nameof(AvailableSegmentLineExtensionModes));
                OnPropertyChanged(nameof(LineLineDistance_Mode));
                OnPropertyChanged(nameof(PointLineDistance_Mode));
                OnPropertyChanged(nameof(SegmentLineDistance_Mode));
                OnPropertyChanged(nameof(SegmentLineDistance_ExtensionMode));
                OnPropertyChanged(nameof(Distance_Nominal));
                OnPropertyChanged(nameof(Distance_TolPlus));
                OnPropertyChanged(nameof(Distance_TolMinus));
            }
            if (IsConditionNode)
            {
                OnPropertyChanged(nameof(Condition_InputCount));
                OnPropertyChanged(nameof(Condition_Expression));
            }
            if (IsTextNode)
            {
                OnPropertyChanged(nameof(TextNode_Text));
                OnPropertyChanged(nameof(TextNode_X));
                OnPropertyChanged(nameof(TextNode_Y));
                OnPropertyChanged(nameof(TextNode_DefaultColor));
            }
            if (IsImageSourceNode)
            {
                var curDef = SelectedImageSourceDef();
                EnsureImageSourceLightingParams(curDef);
                OnPropertyChanged(nameof(ImageSource_EnableLighting));
                OnPropertyChanged(nameof(ImageSource_LightingChannelCount));
                OnPropertyChanged(nameof(ImageSource_LightingChannels));
                OnPropertyChanged(nameof(ImageSource_SourceType));
                OnPropertyChanged(nameof(ImageSource_IsFile));
                OnPropertyChanged(nameof(ImageSource_IsFolder));
                OnPropertyChanged(nameof(ImageSource_IsCamera));
                OnPropertyChanged(nameof(ImageSource_IsPdf));
                OnPropertyChanged(nameof(ImageSource_IsPdfPanActive));
                OnPropertyChanged(nameof(ImageSource_PdfIsPanDragEnabled));
                OnPropertyChanged(nameof(ImageSource_PdfPath));
                OnPropertyChanged(nameof(ImageSource_PdfPageNumber));
                OnPropertyChanged(nameof(ImageSource_PdfTotalPages));
                OnPropertyChanged(nameof(ImageSource_PdfScale));
                OnPropertyChanged(nameof(ImageSource_PdfRenderedImagePath));
                OnPropertyChanged(nameof(ImageSource_PdfImageInfo));
                OnPropertyChanged(nameof(ImageSource_HasPdfRenderedImage));
                OnPropertyChanged(nameof(ImageSource_FilePath));
                OnPropertyChanged(nameof(ImageSource_FolderPath));
                OnPropertyChanged(nameof(ImageSource_CameraIndex));
                if (ImageSource_IsCamera && AvailableCameraItems.Count == 0)
                    RefreshAvailableCameraItems();
                OnPropertyChanged(nameof(SelectedCameraItem));
                OnPropertyChanged(nameof(ImageSource_RtspUrl));
                OnPropertyChanged(nameof(ImageSource_LoopFolder));
                OnPropertyChanged(nameof(ImageSource_FolderIntervalMs));
                OnPropertyChanged(nameof(ImageSource_TriggerMode));
                OnPropertyChanged(nameof(ImageSource_IsSoftTrigger));
                OnPropertyChanged(nameof(ImageSource_IsLineTrigger));
                OnPropertyChanged(nameof(ImageSource_IsPlcTrigger));
                OnPropertyChanged(nameof(ImageSource_LineTriggerName));
                OnPropertyChanged(nameof(ImageSource_PlcTriggerPlcId));
                OnPropertyChanged(nameof(ImageSource_PlcTriggerTagName));
                OnPropertyChanged(nameof(ImageSource_PlcTriggerEdge));
                OnPropertyChanged(nameof(ImageSource_EnableUndistort));
            }
            if (IsImageOutputNode)
            {
                OnPropertyChanged(nameof(AvailableImageNodes));
                OnPropertyChanged(nameof(ImageOutput_InputNodeChoice));
                OnPropertyChanged(nameof(ImageOutput_SaveFolderPath));
                OnPropertyChanged(nameof(ImageOutput_OrganizeByProductDateSession));
                OnPropertyChanged(nameof(ImageOutput_ResolvedFolderPreview));
                OnPropertyChanged(nameof(ImageOutput_FileNameFormat));
                OnPropertyChanged(nameof(ImageOutput_Format));
                OnPropertyChanged(nameof(ImageOutput_EnableOutput));
                OnPropertyChanged(nameof(ImageOutput_IncludeOverlay));
                OnPropertyChanged(nameof(ImageOutput_ShowRoi));
                OnPropertyChanged(nameof(ImageOutput_ShowResultTable));
                OnPropertyChanged(nameof(ImageOutput_TextFontSize));
                OnPropertyChanged(nameof(ImageOutput_OverlayScale));
                OnPropertyChanged(nameof(ImageOutput_SaveCondition));
            }
            if (IsBlobDetectionNode)
            {
                OnPropertyChanged(nameof(AvailableBlobPolarities));
                OnPropertyChanged(nameof(Blob_Polarity));
                OnPropertyChanged(nameof(Blob_CountingMode));
                OnPropertyChanged(nameof(Blob_CountingModeText));
                OnPropertyChanged(nameof(Blob_Threshold));
                OnPropertyChanged(nameof(Blob_MinBlobArea));
                OnPropertyChanged(nameof(Blob_MaxBlobArea));
                OnPropertyChanged(nameof(Blob_MaxAllowedBlobs));
                OnPropertyChanged(nameof(Blob_MinBlobDistance));
                OnPropertyChanged(nameof(Blob_MaxBlobWidth));
                OnPropertyChanged(nameof(Blob_MaxBlobLength));
                OnPropertyChanged(nameof(Blob_SpecMode));
                OnPropertyChanged(nameof(Blob_SpecModeText));
                OnPropertyChanged(nameof(Blob_IsPixelSpecMode));
                OnPropertyChanged(nameof(Blob_IsMmSpecMode));
                OnPropertyChanged(nameof(Blob_SpecUnitText));
                OnPropertyChanged(nameof(Blob_DistanceUnitText));
                OnPropertyChanged(nameof(Blob_IsCalibrated));
                OnPropertyChanged(nameof(Blob_IsNotCalibrated));
                OnPropertyChanged(nameof(Blob_MaxSpecPreviewText));
                OnPropertyChanged(nameof(Blob_LastRunCount));
                OnPropertyChanged(nameof(Blob_LastRunMinDistanceText));
                OnPropertyChanged(nameof(Blob_LastRunMaxDimensionsText));
                OnPropertyChanged(nameof(Blob_PassStatus));
                OnPropertyChanged(nameof(Blob_PassColor));
            }
            if (IsSurfaceCompareNode)
            {
                OnPropertyChanged(nameof(SurfaceCompare_DiffThreshold));
                OnPropertyChanged(nameof(SurfaceCompare_MinBlobArea));
                OnPropertyChanged(nameof(SurfaceCompare_MaxBlobArea));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewText));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewText));
                OnPropertyChanged(nameof(SurfaceCompare_MinCount));
                OnPropertyChanged(nameof(SurfaceCompare_MaxCount));
                OnPropertyChanged(nameof(SurfaceCompare_MorphKernel));
                OnPropertyChanged(nameof(SurfaceCompare_EdgeTolerancePx));
                OnPropertyChanged(nameof(SurfaceCompare_Algorithm));
                OnPropertyChanged(nameof(SurfaceCompare_SsimWindowSize));
                OnPropertyChanged(nameof(SurfaceCompare_SsimThreshold));
                OnPropertyChanged(nameof(SurfaceCompare_GradientWeight));
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlign));
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlignMaxShiftPx));
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlignMaxAngleDeg));
            }
            if (IsContourCompareNode)
            {
                OnPropertyChanged(nameof(AvailableContourMatchMethods));
                OnPropertyChanged(nameof(ContourCompare_MatchMethod));
                OnPropertyChanged(nameof(ContourCompare_CannyThreshold1));
                OnPropertyChanged(nameof(ContourCompare_CannyThreshold2));
                OnPropertyChanged(nameof(ContourCompare_MinContourArea));
                OnPropertyChanged(nameof(ContourCompare_MaxShapeMatchScore));
                OnPropertyChanged(nameof(ContourCompare_MaxHausdorffDistPx));
                OnPropertyChanged(nameof(ContourCompare_MaxAreaDiffPercent));
                OnPropertyChanged(nameof(ContourCompare_AutoAlign));
                OnPropertyChanged(nameof(ContourCompare_SubPixelAlign));
                OnPropertyChanged(nameof(ContourCompare_AutoAlignMaxShiftPx));
                OnPropertyChanged(nameof(ContourCompare_AutoAlignMaxAngleDeg));
                OnPropertyChanged(nameof(ContourCompare_LastRunScore));
                OnPropertyChanged(nameof(ContourCompare_LastRunMaxDist));
                OnPropertyChanged(nameof(ContourCompare_LastRunAreaDiff));
                OnPropertyChanged(nameof(ContourCompare_LastRunStatus));
                OnPropertyChanged(nameof(ContourCompare_LastRunAlignInfo));
                OnPropertyChanged(nameof(ContourCompare_LastRunDiagnostic));
                OnPropertyChanged(nameof(ContourCompare_TemplatePreviewImage));
                OnPropertyChanged(nameof(ContourCompare_TemplateInfoText));
                RefreshContourCompareTemplatePreview();
            }
            if (IsCodeDetectionNode)
            {
                OnPropertyChanged(nameof(ShowCodeDetectionSection));
            }
            if (IsOcrNode)
            {
                RaiseOcrPropertiesChanged();
            }
            if (IsCropNode)
            {
                OnPropertyChanged(nameof(SelectedCrop));
                OnPropertyChanged(nameof(Crop_X));
                OnPropertyChanged(nameof(Crop_Y));
                OnPropertyChanged(nameof(Crop_Width));
                OnPropertyChanged(nameof(Crop_Height));
            }
            if (IsColorDiffNode)
            {
                OnPropertyChanged(nameof(SelectedColorDiff));
                OnPropertyChanged(nameof(ColorDiff_UseRefColor));
                OnPropertyChanged(nameof(ColorDiff_RefL));
                OnPropertyChanged(nameof(ColorDiff_RefA));
                OnPropertyChanged(nameof(ColorDiff_RefB));
                OnPropertyChanged(nameof(ColorDiff_MaxDeltaE));
            }
            if (IsImgArithmeticNode)
            {
                OnPropertyChanged(nameof(AvailableImageNodes));
                OnPropertyChanged(nameof(SelectedImgArithmetic));
                OnPropertyChanged(nameof(ImgArithmetic_Op));
                OnPropertyChanged(nameof(ImgArithmetic_WeightA));
                OnPropertyChanged(nameof(ImgArithmetic_WeightB));
                OnPropertyChanged(nameof(ImgArithmetic_Offset));
            }
            if (IsCreatePointNode)
            {
                SyncAvailablePointNames();
                OnPropertyChanged(nameof(AvailablePointNames));
                OnPropertyChanged(nameof(SelectedCreatePoint));
                OnPropertyChanged(nameof(CreatePoint_X));
                OnPropertyChanged(nameof(CreatePoint_Y));
                OnPropertyChanged(nameof(CreatePoint_PointRef));
            }
            if (IsCreateLineNode)
            {
                SyncAvailablePointNames();
                SyncAvailableLineNames();
                OnPropertyChanged(nameof(AvailablePointNames));
                OnPropertyChanged(nameof(AvailableLineNames));
                OnPropertyChanged(nameof(SelectedCreateLine));
                OnPropertyChanged(nameof(CreateLine_Mode));
                OnPropertyChanged(nameof(CreateLine_IsTwoPointsMode));
                OnPropertyChanged(nameof(CreateLine_IsPointAndAngleMode));
                OnPropertyChanged(nameof(CreateLine_Point1Ref));
                OnPropertyChanged(nameof(CreateLine_X1));
                OnPropertyChanged(nameof(CreateLine_Y1));
                OnPropertyChanged(nameof(CreateLine_Point2Ref));
                OnPropertyChanged(nameof(CreateLine_X2));
                OnPropertyChanged(nameof(CreateLine_Y2));
                OnPropertyChanged(nameof(CreateLine_PointRef));
                OnPropertyChanged(nameof(CreateLine_X));
                OnPropertyChanged(nameof(CreateLine_Y));
                OnPropertyChanged(nameof(CreateLine_Angle));
                OnPropertyChanged(nameof(CreateLine_Length));
            }
            if (IsCreateRectNode)
            {
                SyncAvailablePointNames();
                OnPropertyChanged(nameof(AvailablePointNames));
                OnPropertyChanged(nameof(SelectedCreateRect));
                OnPropertyChanged(nameof(CreateRect_PointRef));
                OnPropertyChanged(nameof(CreateRect_X));
                OnPropertyChanged(nameof(CreateRect_Y));
                OnPropertyChanged(nameof(CreateRect_Width));
                OnPropertyChanged(nameof(CreateRect_Height));
                OnPropertyChanged(nameof(CreateRect_Angle));
                OnPropertyChanged(nameof(CreateRect_Anchor));
            }
            if (IsCreateCircleNode)
            {
                SyncAvailablePointNames();
                OnPropertyChanged(nameof(AvailablePointNames));
                OnPropertyChanged(nameof(SelectedCreateCircle));
                OnPropertyChanged(nameof(CreateCircle_Mode));
                OnPropertyChanged(nameof(CreateCircle_IsCenterAndRadiusMode));
                OnPropertyChanged(nameof(CreateCircle_IsTwoPointsMode));
                OnPropertyChanged(nameof(CreateCircle_CenterPointRef));
                OnPropertyChanged(nameof(CreateCircle_CenterX));
                OnPropertyChanged(nameof(CreateCircle_CenterY));
                OnPropertyChanged(nameof(CreateCircle_Radius));
                OnPropertyChanged(nameof(CreateCircle_BoundaryPointRef));
                OnPropertyChanged(nameof(CreateCircle_BoundaryX));
                OnPropertyChanged(nameof(CreateCircle_BoundaryY));
            }
            if (IsAnyPlcNode)
            {
                if (IsResultTransferNode)
                    RefreshResultTransferItems();
                OnPropertyChanged(nameof(AvailablePlcNames));
                OnPropertyChanged(nameof(AvailablePlcTagNames));
                OnPropertyChanged(nameof(PlcNode_PlcId));
                OnPropertyChanged(nameof(PlcNode_TagName));
                OnPropertyChanged(nameof(PlcNode_TagDataType));
                OnPropertyChanged(nameof(PlcNode_CurrentValue));
                OnPropertyChanged(nameof(PlcNode_WriteValue));
                OnPropertyChanged(nameof(PlcNode_Operator));
                OnPropertyChanged(nameof(PlcNode_TargetValue));
                OnPropertyChanged(nameof(PlcNode_TimeoutMs));
                OnPropertyChanged(nameof(PlcNode_EdgeMode));
                OnPropertyChanged(nameof(PlcNode_BatchTagListString));
                OnPropertyChanged(nameof(PlcNode_BatchWriteValuesString));
            }
            if (IsObjectCountingNode)
            {
                OnPropertyChanged(nameof(AvailableObjectCountingAlgorithms));
                OnPropertyChanged(nameof(ObjectCounting_Algorithm));
                OnPropertyChanged(nameof(ObjectCounting_IsAiAlgorithm));
                OnPropertyChanged(nameof(ObjectCounting_EnableSubDegreeRefinement));
                OnPropertyChanged(nameof(ObjectCounting_IgnorePolarity));
                OnPropertyChanged(nameof(ObjectCounting_AiWeight));
                OnPropertyChanged(nameof(ObjectCounting_OnnxModelPath));
                OnPropertyChanged(nameof(ObjectCounting_ActiveModelStatusText));
                OnPropertyChanged(nameof(ObjectCounting_NominalCount));
                OnPropertyChanged(nameof(ObjectCounting_Tolerance));
                OnPropertyChanged(nameof(ObjectCounting_ToleranceMinus));
                OnPropertyChanged(nameof(ObjectCounting_TolerancePlus));
                OnPropertyChanged(nameof(ObjectCounting_MinScore));
                OnPropertyChanged(nameof(ObjectCounting_MinAngle));
                OnPropertyChanged(nameof(ObjectCounting_MaxAngle));
                OnPropertyChanged(nameof(ObjectCounting_AngleStep));
                OnPropertyChanged(nameof(ObjectCounting_MaxOverlap));
                OnPropertyChanged(nameof(ObjectCounting_TemplatePreviewImage));
                OnPropertyChanged(nameof(ObjectCounting_TemplateInfoText));
                OnPropertyChanged(nameof(ObjectCounting_LastRunEngineInfo));
                OnPropertyChanged(nameof(ObjectCounting_LastRunCount));
                OnPropertyChanged(nameof(ObjectCounting_PassStatus));
                OnPropertyChanged(nameof(ObjectCounting_PassColor));
                RefreshObjectCountingTemplatePreview();
            }
        }

        public bool IsLineNode => string.Equals(SelectedNode?.Type, "Line", StringComparison.OrdinalIgnoreCase);
        public bool IsCaliperNode => string.Equals(SelectedNode?.Type, "Caliper", StringComparison.OrdinalIgnoreCase);
        public bool IsOriginNode => SelectedNode != null && IsOriginNodeType(SelectedNode.Type);
        public bool IsPointNode => string.Equals(SelectedNode?.Type, "Point", StringComparison.OrdinalIgnoreCase);
        public bool IsPointEdgePointAlgorithm => Point_Algorithm == PointFindAlgorithm.EdgePoint;
        public bool IsCropNode => string.Equals(SelectedNode?.Type, "Crop", StringComparison.OrdinalIgnoreCase);
        public bool IsColorDiffNode => string.Equals(SelectedNode?.Type, "ColorDiff", StringComparison.OrdinalIgnoreCase);
        public bool IsImgArithmeticNode => string.Equals(SelectedNode?.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase);

        public bool IsDistanceNode => string.Equals(SelectedNode?.Type, "Distance", StringComparison.OrdinalIgnoreCase);
        public bool IsLineLineDistanceNode => string.Equals(SelectedNode?.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase);
        public bool IsPointLineDistanceNode => string.Equals(SelectedNode?.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase);
        public bool IsSegmentLineDistanceNode => string.Equals(SelectedNode?.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase);
        public bool IsAngleNode => string.Equals(SelectedNode?.Type, "Angle", StringComparison.OrdinalIgnoreCase);
        public bool IsConditionNode => string.Equals(SelectedNode?.Type, "Condition", StringComparison.OrdinalIgnoreCase);
        public bool IsMasterJudgeNode => string.Equals(SelectedNode?.Type, "MasterJudge", StringComparison.OrdinalIgnoreCase);
        public bool IsTextNode => string.Equals(SelectedNode?.Type, "Text", StringComparison.OrdinalIgnoreCase);
        public bool IsImageSourceNode => string.Equals(SelectedNode?.Type, "ImageSource", StringComparison.OrdinalIgnoreCase);
        public bool IsPreprocessNode => string.Equals(SelectedNode?.Type, "Preprocess", StringComparison.OrdinalIgnoreCase);
        public bool IsAnyDistanceNode => IsDistanceNode || IsLineLineDistanceNode || IsPointLineDistanceNode || IsSegmentLineDistanceNode || IsAngleNode || IsEdgePairNode || IsEdgePairDetectNode || IsDiameterNode;

        private void RenameSelectedDefinitionIfNeeded()
        {
            if (_config is null || SelectedNode is null)
            {
                _selectedNodePrevRefName = SelectedNode?.RefName;
                return;
            }
    
            var oldName = _selectedNodePrevRefName;
            var newName = SelectedNode.RefName;
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                _selectedNodePrevRefName = newName;
                return;
            }
    
            // 1. Đổi tên trong collection định nghĩa tương ứng qua VisionToolRegistry
            VisionToolRegistry.Default.RenameDefinition(_config, SelectedNode.Type, oldName, newName);
    
            // 2. Cập nhật các tham chiếu downstream từ các tool khác trỏ sang newName
            if (_config.Distances != null)
            {
                foreach (var d in _config.Distances)
                {
                    if (string.Equals(d.PointA, oldName, StringComparison.OrdinalIgnoreCase)) d.PointA = newName;
                    if (string.Equals(d.PointB, oldName, StringComparison.OrdinalIgnoreCase)) d.PointB = newName;
                }
            }
            if (_config.LineToLineDistances != null)
            {
                foreach (var d in _config.LineToLineDistances)
                {
                    if (string.Equals(d.LineA, oldName, StringComparison.OrdinalIgnoreCase)) d.LineA = newName;
                    if (string.Equals(d.LineB, oldName, StringComparison.OrdinalIgnoreCase)) d.LineB = newName;
                }
            }
            if (_config.PointToLineDistances != null)
            {
                foreach (var d in _config.PointToLineDistances)
                {
                    if (string.Equals(d.Point, oldName, StringComparison.OrdinalIgnoreCase)) d.Point = newName;
                    if (string.Equals(d.Line, oldName, StringComparison.OrdinalIgnoreCase)) d.Line = newName;
                }
            }
            if (_config.SegmentLineDistances != null)
            {
                foreach (var d in _config.SegmentLineDistances)
                {
                    if (string.Equals(d.LineA, oldName, StringComparison.OrdinalIgnoreCase)) d.LineA = newName;
                    if (string.Equals(d.LineB, oldName, StringComparison.OrdinalIgnoreCase)) d.LineB = newName;
                }
            }
            if (_config.Angles != null)
            {
                foreach (var a in _config.Angles)
                {
                    if (string.Equals(a.LineA, oldName, StringComparison.OrdinalIgnoreCase)) a.LineA = newName;
                    if (string.Equals(a.LineB, oldName, StringComparison.OrdinalIgnoreCase)) a.LineB = newName;
                }
            }
            if (_config.Diameters != null)
            {
                foreach (var d in _config.Diameters)
                {
                    if (string.Equals(d.CircleRef, oldName, StringComparison.OrdinalIgnoreCase)) d.CircleRef = newName;
                }
            }
            if (_config.EdgePairs != null)
            {
                foreach (var ep in _config.EdgePairs)
                {
                    if (string.Equals(ep.RefA, oldName, StringComparison.OrdinalIgnoreCase)) ep.RefA = newName;
                    if (string.Equals(ep.RefB, oldName, StringComparison.OrdinalIgnoreCase)) ep.RefB = newName;
                }
            }
            if (_config.ImageOutputs != null)
            {
                foreach (var io in _config.ImageOutputs)
                {
                    if (string.Equals(io.InputNodeName, oldName, StringComparison.OrdinalIgnoreCase)) io.InputNodeName = newName;
                }
            }
            if (_config.Crops != null)
            {
                foreach (var c in _config.Crops)
                {
                    if (string.Equals(c.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) c.ImageSourceRef = newName;
                }
            }
            if (_config.ColorDiffs != null)
            {
                foreach (var cd in _config.ColorDiffs)
                {
                    if (string.Equals(cd.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) cd.ImageSourceRef = newName;
                }
            }
            if (_config.ImgArithmetics != null)
            {
                foreach (var ia in _config.ImgArithmetics)
                {
                    if (string.Equals(ia.ImageSourceRefA, oldName, StringComparison.OrdinalIgnoreCase)) ia.ImageSourceRefA = newName;
                    if (string.Equals(ia.ImageSourceRefB, oldName, StringComparison.OrdinalIgnoreCase)) ia.ImageSourceRefB = newName;
                }
            }
            if (_config.CreatePoints != null)
            {
                foreach (var cp in _config.CreatePoints)
                {
                    if (string.Equals(cp.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) cp.ImageSourceRef = newName;
                    if (string.Equals(cp.PointRef, oldName, StringComparison.OrdinalIgnoreCase)) cp.PointRef = newName;
                }
            }
            if (_config.CreateLines != null)
            {
                foreach (var cl in _config.CreateLines)
                {
                    if (string.Equals(cl.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) cl.ImageSourceRef = newName;
                    if (string.Equals(cl.Point1Ref, oldName, StringComparison.OrdinalIgnoreCase)) cl.Point1Ref = newName;
                    if (string.Equals(cl.Point2Ref, oldName, StringComparison.OrdinalIgnoreCase)) cl.Point2Ref = newName;
                    if (string.Equals(cl.PointRef, oldName, StringComparison.OrdinalIgnoreCase)) cl.PointRef = newName;
                }
            }
            if (_config.CreateRects != null)
            {
                foreach (var cr in _config.CreateRects)
                {
                    if (string.Equals(cr.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) cr.ImageSourceRef = newName;
                    if (string.Equals(cr.PointRef, oldName, StringComparison.OrdinalIgnoreCase)) cr.PointRef = newName;
                }
            }
            if (_config.CreateCircles != null)
            {
                foreach (var cc in _config.CreateCircles)
                {
                    if (string.Equals(cc.ImageSourceRef, oldName, StringComparison.OrdinalIgnoreCase)) cc.ImageSourceRef = newName;
                    if (string.Equals(cc.CenterPointRef, oldName, StringComparison.OrdinalIgnoreCase)) cc.CenterPointRef = newName;
                    if (string.Equals(cc.BoundaryPointRef, oldName, StringComparison.OrdinalIgnoreCase)) cc.BoundaryPointRef = newName;
                }
            }
            if (_config.ContourCompares != null)
            {
                foreach (var cc in _config.ContourCompares)
                {
                    if (string.Equals(cc.PreprocessChoice, oldName, StringComparison.OrdinalIgnoreCase)) cc.PreprocessChoice = newName;
                }
            }
    
            // 3. Cập nhật ActiveRoiLabel nếu cần
            if (!string.IsNullOrWhiteSpace(ActiveRoiLabel) && ActiveRoiLabel.StartsWith(oldName, StringComparison.OrdinalIgnoreCase))
            {
                ActiveRoiLabel = newName + ActiveRoiLabel.Substring(oldName.Length);
            }
    
            // 4. Đồng bộ ToolGraph để ToolGraph.Nodes mang RefName mới (tránh bị RemoveAll xóa mất)
            SyncToolGraphToConfig();
            // 5. Cập nhật biến previous và danh sách tham chiếu
            _selectedNodePrevRefName = newName;
            SyncAllAvailableReferenceNamesAndNotify();
            // 6. Yêu cầu tự động lưu và cập nhật UI
            RequestAutoSave();
        }
    
        private void ClearActiveGraph()
        {
            // Clear undo/redo history when replacing current graph to prevent stale commands.
            DiscardPendingAutoSave();
            UndoManager.Clear();
            foreach (var n in Nodes)
            {
                n.PropertyChanged -= Node_PropertyChanged;
            }
    
            Nodes.Clear();
            Edges.Clear();
            SelectedNode = null;
            _config = null;
            _lastRun = null;
            LastResult = null;
            _lastRunError = null;
            _sharedImage?.SetImage(null); // Clear ảnh preview
            InvalidateFinalPreviewCache();
            FinalPreviewImage = null;
            SelectedNodePreviewImage = null;
            SelectedNodeOverlayItems.Clear();
            FinalOverlayItems.Clear();
            TextNode_ConditionRows.Clear();
            SyncAllAvailableReferenceNamesAndNotify();
            RaiseToolPropertyPanelsChanged();
        }
    
        private void UpdateNodeExecutionTimes()
        {
            if (_lastRun == null)
            {
                TotalExecutionTimeMs = 0;
                foreach (var node in Nodes)
                {
                    node.ExecutionTimeMs = null;
                    node.ExecutionStatus = NodeExecutionStatus.None;
                }
                return;
            }
            TotalExecutionTimeMs = _lastRun.Timings.TotalMs;
            foreach (var node in Nodes)
            {
                if (string.Equals(node.Type, "Origin", StringComparison.OrdinalIgnoreCase))
                {
                    node.ExecutionTimeMs = _lastRun.Timings.OriginMs;
                }
                else if (string.Equals(node.Type, "ResultView", StringComparison.OrdinalIgnoreCase))
                {
                    node.ExecutionTimeMs = _lastRun.Timings.TotalMs;
                }
                else if (!string.IsNullOrWhiteSpace(node.RefName) && _lastRun.Timings.NodeTimings.TryGetValue(node.RefName, out var ms))
                {
                    node.ExecutionTimeMs = ms;
                }
                else
                {
                    var matchedKv = _lastRun.Timings.NodeTimings.FirstOrDefault(kv =>
                        string.Equals(kv.Key, node.RefName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, node.Type, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, node.Id, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(matchedKv.Key))
                    {
                        node.ExecutionTimeMs = matchedKv.Value;
                    }
                    else
                    {
                        node.ExecutionTimeMs = 0;
                    }
                }
                node.ExecutionStatus = GraphNodeStatusEvaluator.Evaluate(node, _lastRun);
            }
        }

    }
}
