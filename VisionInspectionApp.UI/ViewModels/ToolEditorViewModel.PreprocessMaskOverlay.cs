using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel
    {
        private int _suppressPreprocessRoiEvents;
        private bool _maskOverlayRefreshPending;

        private bool TryGetPreprocessOverlayPose(out Point2d originTeach, out Point2d originFound, out double angleDeg)
        {
            originTeach = new Point2d(0, 0);
            originFound = new Point2d(0, 0);
            angleDeg = 0.0;

            if (_lastRun is null || _config?.Origin is null || _lastRun.Origin is null)
            {
                return false;
            }

            if (_lastRun.Origin.MatchRect.Width <= 0 && _lastRun.Origin.Position.X == 0 && _lastRun.Origin.Position.Y == 0)
            {
                return false;
            }

            originTeach = new Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
            if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
            {
                originTeach = new Point2d(
                    _config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0,
                    _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
            }
            else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
            {
                originTeach = new Point2d(
                    _config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0,
                    _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
            }

            var mr = _lastRun.Origin.MatchRect;
            originFound = (mr.Width > 0 && mr.Height > 0)
                ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                : new Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
            angleDeg = _lastRun.Origin.AngleDeg;
            return true;
        }

        private (int W, int H) GetPreviewImagePixelSize()
        {
            if (SelectedNodePreviewImage is BitmapSource bmp)
            {
                bmp.TryGetSourcePixelSize(out var w, out var h);
                if (w > 0 && h > 0)
                {
                    return (w, h);
                }
            }

            if (_lastPreviewImageWidth > 0 && _lastPreviewImageHeight > 0)
            {
                return (_lastPreviewImageWidth, _lastPreviewImageHeight);
            }

            return (1280, 720);
        }

        private void AddPreprocessMaskTintOverlay(ToolGraphNodeViewModel node, List<OverlayItem> dst)
        {
            var preDef = _config?.PreprocessNodes?.FirstOrDefault(
                x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            if (preDef?.Rois is null || preDef.Rois.Count == 0)
            {
                return;
            }

            var (w, h) = GetPreviewImagePixelSize();
            Func<Point2d, Point2d>? poseTransform = null;
            double poseAngleDeg = 0.0;
            if (TryGetPreprocessOverlayPose(out var originTeach, out var originFound, out var angleDeg))
            {
                poseTransform = p => TransformPose(p, originTeach, originFound, angleDeg);
                poseAngleDeg = angleDeg;
            }

            var geo = PreprocessMaskGeometryBuilder.BuildMaskedRegion(preDef.Rois, w, h, poseTransform, poseAngleDeg);
            if (geo is not null)
            {
                var maskColor = preDef.Settings?.MaskColor ?? PreprocessMaskColor.Black;
                dst.Add(new OverlayMaskRegionItem
                {
                    Geometry = geo,
                    Fill = PreprocessMaskGeometryBuilder.GetMaskFillBrush(maskColor)
                });
            }
        }

        private void BuildPreprocessNodeOverlay(ToolGraphNodeViewModel node, List<OverlayItem> dst)
        {
            // Vẽ lớp phủ tím trước để viền ROI và handle luôn nằm nổi lên trên
            AddPreprocessMaskTintOverlay(node, dst);
            AddConfigRoisForNode(node, dst);
            if (_lastRun is not null)
            {
                BuildOverlayForNodeFromRunWithConfig(node, _lastRun, dst);
            }
        }

        internal void RefreshPreprocessMaskOverlayNow()
        {
            if (!ShouldAllowCanvasRender())
            {
                return;
            }

            if (SelectedNode is null || !string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                _finalPreviewDirty = true;
                RefreshPreviews();
                return;
            }

            var items = new List<OverlayItem>();
            BuildPreprocessNodeOverlay(SelectedNode, items);
            SelectedNodeOverlayItems = items;
        }

        private void RequestPreprocessMaskOverlayRefresh()
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                RefreshPreprocessMaskOverlayNow();
                return;
            }

            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(RequestPreprocessMaskOverlayRefresh), DispatcherPriority.Render);
                return;
            }

            if (_maskOverlayRefreshPending)
            {
                return;
            }

            _maskOverlayRefreshPending = true;
            dispatcher.BeginInvoke(new Action(() =>
            {
                _maskOverlayRefreshPending = false;
                RefreshPreprocessMaskOverlayNow();
            }), DispatcherPriority.Render);
        }

        private bool IsPreprocessMaskRoiLabel(string label)
        {
            if (!TryParseRoiLabel(label, out var name, out var kind))
            {
                return false;
            }

            return kind.StartsWith("PR", StringComparison.OrdinalIgnoreCase)
                && _config?.PreprocessNodes?.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) == true;
        }

        private void HandlePreprocessMaskRoiEdited(string rawLabel, Roi? oldRoi, Roi newRoi)
        {
            void Apply(Roi r)
            {
                _suppressPreprocessRoiEvents++;
                try
                {
                    ApplyRoiForLabel(rawLabel, r);
                }
                finally
                {
                    _suppressPreprocessRoiEvents--;
                }

                var targetRoi = GetPreprocessRoiForLabel(rawLabel);
                if (targetRoi?.Shape == PreprocessRoiShape.Polygon)
                {
                    OnPropertyChanged(nameof(PreprocessRois));
                }

                RefreshPreprocessMaskOverlayNow();
                RequestAutoSave();
            }

            if (oldRoi is null)
            {
                Apply(newRoi);
                return;
            }

            bool changed = Math.Abs(oldRoi.X - newRoi.X) > 0.1
                || Math.Abs(oldRoi.Y - newRoi.Y) > 0.1
                || Math.Abs(oldRoi.Width - newRoi.Width) > 0.1
                || Math.Abs(oldRoi.Height - newRoi.Height) > 0.1
                || Math.Abs(oldRoi.Angle - newRoi.Angle) > 0.1;
            if (!changed)
            {
                return;
            }

            var newCopy = new Roi { X = newRoi.X, Y = newRoi.Y, Width = newRoi.Width, Height = newRoi.Height, Angle = newRoi.Angle };
            var oldCopy = new Roi { X = oldRoi.X, Y = oldRoi.Y, Width = oldRoi.Width, Height = oldRoi.Height, Angle = oldRoi.Angle };

            UndoManager.Execute(new UndoRedoManager.DelegateAction(
                doAction: () => Apply(newCopy),
                undoAction: () => Apply(oldCopy)));
        }

        private void ClearActiveRoiSelection()
        {
            if (ActiveRoiLabel == string.Empty)
            {
                ActiveRoiLabel = null;
            }
            ActiveRoiLabel = string.Empty;
        }

        private void UnhookPreprocessRoiEvents(PreprocessRoiDefinition roi)
        {
            roi.PropertyChanged -= OnPreprocessRoiPropertyChanged;
            if (roi.PolygonPoints is not null)
            {
                foreach (var pt in roi.PolygonPoints)
                {
                    pt.PropertyChanged -= OnPreprocessRoiPropertyChanged;
                }
            }
        }

        private bool TryDeletePreprocessMaskRoi(string name, string kind)
        {
            var preDef = _config?.PreprocessNodes?.FirstOrDefault(
                x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preDef?.Rois is null)
            {
                return false;
            }

            var vParts = kind.Split("_V", StringSplitOptions.RemoveEmptyEntries);
            var roiKind = vParts[0];
            var digitsStr = new string(roiKind.Where(char.IsDigit).ToArray());
            if (!int.TryParse(digitsStr, out var idx) || idx < 1 || idx > preDef.Rois.Count)
            {
                return false;
            }

            int roiIndex = idx - 1;
            var targetRoi = preDef.Rois[roiIndex];

            if (vParts.Length == 2 && int.TryParse(vParts[1], out var vIdx))
            {
                if (targetRoi.Shape == PreprocessRoiShape.Polygon
                    && targetRoi.PolygonPoints is not null
                    && vIdx >= 1
                    && vIdx <= targetRoi.PolygonPoints.Count)
                {
                    if (targetRoi.PolygonPoints.Count <= 3)
                    {
                        return true;
                    }

                    var pt = targetRoi.PolygonPoints[vIdx - 1];
                    pt.PropertyChanged -= OnPreprocessRoiPropertyChanged;
                    targetRoi.PolygonPoints.RemoveAt(vIdx - 1);
                    ClearActiveRoiSelection();
                    OnPropertyChanged(nameof(PreprocessRois));
                    RefreshPreprocessMaskOverlayNow();
                    RequestAutoSave();
                    return true;
                }

                return false;
            }

            UndoManager.Execute(new UndoRedoManager.DelegateAction(
                doAction: () =>
                {
                    UnhookPreprocessRoiEvents(targetRoi);
                    if (roiIndex >= 0 && roiIndex < preDef.Rois.Count && ReferenceEquals(preDef.Rois[roiIndex], targetRoi))
                    {
                        preDef.Rois.RemoveAt(roiIndex);
                    }
                    else
                    {
                        preDef.Rois.Remove(targetRoi);
                    }

                    ClearActiveRoiSelection();
                    OnPropertyChanged(nameof(PreprocessRois));
                    RefreshPreprocessMaskOverlayNow();
                    RequestAutoSave();
                },
                undoAction: () =>
                {
                    int insertAt = Math.Clamp(roiIndex, 0, preDef.Rois.Count);
                    if (!preDef.Rois.Contains(targetRoi))
                    {
                        preDef.Rois.Insert(insertAt, targetRoi);
                    }
                    HookPreprocessRoiEvents(targetRoi);
                    ClearActiveRoiSelection();
                    OnPropertyChanged(nameof(PreprocessRois));
                    RefreshPreprocessMaskOverlayNow();
                    RequestAutoSave();
                }));

            return true;
        }
    }
}
