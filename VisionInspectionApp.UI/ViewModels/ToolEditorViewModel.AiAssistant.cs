using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.ViewModels.AiAssistant;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class ToolEditorViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isAiAssistantOpen;

    [ObservableProperty]
    private double _aiAssistantDrawerWidth = 480;

    [ObservableProperty]
    private AiAssistantViewModel? _aiAssistant;

    public void ToggleAiAssistantDrawerWidth()
    {
        AiAssistantDrawerWidth = AiAssistantDrawerWidth < 600 ? 700 : 480;
    }

    public ICommand? ToggleAiAssistantCommand { get; private set; }
    public ICommand? OpenAiAssistantPopOutCommand { get; private set; }

    public static event Action<AiAssistantViewModel>? RequestOpenAiAssistantWindow;

    public Brush AiAssistantButtonBackgroundBrush =>
        IsAiAssistantOpen
            ? new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED))
            : new SolidColorBrush(Color.FromRgb(0x4F, 0x46, 0xE5));

    partial void OnIsAiAssistantOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(AiAssistantButtonBackgroundBrush));
    }

    public void AttachAiAssistant(AiAssistantViewModel assistantVm)
    {
        AiAssistant = assistantVm;
        EnsureAiAssistantCommands();
        OnPropertyChanged(nameof(AiAssistantButtonBackgroundBrush));
    }

    private void EnsureAiAssistantCommands()
    {
        ToggleAiAssistantCommand ??= new RelayCommand(() =>
        {
            if (IsRunningContinuous)
            {
                StatusBarText = "Hãy dừng Chạy liên tục trước khi mở AI Assistant.";
                return;
            }
            IsAiAssistantOpen = !IsAiAssistantOpen;
        });

        OpenAiAssistantPopOutCommand ??= new RelayCommand(() =>
        {
            if (AiAssistant == null) return;
            IsAiAssistantOpen = false;
            RequestOpenAiAssistantWindow?.Invoke(AiAssistant);
        });
    }

    // ==================== HEADLESS / BRIDGE API CHO AI ASSISTANT & MCP ====================

    internal InspectionResult? LastRunResultForAi => _lastRun;
    internal string? LastRunErrorForAi => _lastRunError;

    internal void CreateNewJobForAi(
        bool starterGraph,
        string? productCode,
        int? stopPoint,
        int? stepSize,
        int? stopEa)
    {
        if (starterGraph)
        {
            CreateStarterGraph();
        }
        else
        {
            ClearActiveGraph();
            _config = new VisionConfig
            {
                ProductCode = "NewProduct",
                StopPoint = VisionConfig.DefaultStopPoint,
                StepSize = VisionConfig.DefaultStepSize,
                StopEa = VisionConfig.DefaultStopEa
            };
            ChessboardCalibrationService.EnsureCalibration(_config);
            CurrentJobFilePath = null;
            CurrentTempWorkingDir = null;
        }

        if (_config != null)
        {
            if (!string.IsNullOrWhiteSpace(productCode))
            {
                ProductCode = productCode.Trim();
                _config.ProductCode = ProductCode;
            }
            if (stopPoint.HasValue)
            {
                JobStopPoint = Math.Clamp(stopPoint.Value, 0, short.MaxValue);
                _config.StopPoint = JobStopPoint;
            }
            if (stepSize.HasValue)
            {
                JobStepSize = Math.Clamp(stepSize.Value, 0, short.MaxValue);
                _config.StepSize = JobStepSize;
            }
            if (stopEa.HasValue)
            {
                JobStopEa = Math.Max(0, stopEa.Value);
                _config.StopEa = JobStopEa;
            }
        }

        ResetStopEaCycleState();
        NotifyAiMutationCompleted();
    }

    internal ToolGraphNodeViewModel? FindNodeForAi(string? refNameOrId)
    {
        if (string.IsNullOrWhiteSpace(refNameOrId)) return null;
        return Nodes.FirstOrDefault(n =>
                   string.Equals(n.RefName, refNameOrId, StringComparison.OrdinalIgnoreCase))
               ?? Nodes.FirstOrDefault(n =>
                   string.Equals(n.Id, refNameOrId, StringComparison.OrdinalIgnoreCase));
    }

    internal ToolGraphNodeViewModel AddNodeForAi(string toolType, string? desiredRefName, double? x, double? y)
    {
        var canonicalType = VisionToolRegistry.Default.TryGet(toolType, out var desc)
            ? desc.ToolType
            : toolType;

        double posX = x ?? (Nodes.Count == 0 ? 100 : Nodes.Max(n => n.X) + 220);
        double posY = y ?? 120;

        _config ??= new VisionConfig
        {
            ProductCode = ProductCode,
            StopPoint = JobStopPoint,
            StepSize = JobStepSize,
            StopEa = JobStopEa
        };
        _config.ToolGraph ??= new ToolGraph();

        var node = new ToolGraphNodeViewModel
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = canonicalType,
            RefName = desiredRefName?.Trim() ?? string.Empty,
            X = Math.Round(posX / 10.0) * 10.0,
            Y = Math.Round(posY / 10.0) * 10.0
        };

        node.PropertyChanged += Node_PropertyChanged;
        Nodes.Add(node);
        EnsureDefinitionForNewNode(node);
        node.EnsurePortsInitialized();
        SelectedNode = node;
        NotifyAiMutationCompleted();
        return node;
    }

    internal bool RemoveNodeForAi(ToolGraphNodeViewModel node)
    {
        if (node == null) return false;
        bool removed = RemoveNode(node);
        if (removed)
        {
            if (ReferenceEquals(SelectedNode, node))
                SelectedNode = null;
            CompleteNodeDeletion();
        }
        return removed;
    }

    internal bool RemoveEdgeForAi(string fromNodeRef, string toNodeRef, string? fromPort, string? toPort)
    {
        var fromNode = FindNodeForAi(fromNodeRef);
        var toNode = FindNodeForAi(toNodeRef);
        if (fromNode == null || toNode == null) return false;

        int removed = 0;
        for (int i = Edges.Count - 1; i >= 0; i--)
        {
            var e = Edges[i];
            bool matchNodes = string.Equals(e.FromNodeId, fromNode.Id, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(e.ToNodeId, toNode.Id, StringComparison.OrdinalIgnoreCase);
            bool matchFrom = string.IsNullOrWhiteSpace(fromPort) ||
                             string.Equals(e.FromPort, fromPort, StringComparison.OrdinalIgnoreCase);
            bool matchTo = string.IsNullOrWhiteSpace(toPort) ||
                           string.Equals(e.ToPort, toPort, StringComparison.OrdinalIgnoreCase);

            if (matchNodes && matchFrom && matchTo)
            {
                ClearToolInputByEdge(e);
                Edges.RemoveAt(i);
                removed++;
            }
        }

        if (removed > 0)
        {
            NotifyAiMutationCompleted();
            return true;
        }
        return false;
    }

    internal Mat? GetWorkingMatForAi(string? nodeName, bool afterPreprocess)
    {
        ToolGraphNodeViewModel? targetNode = FindNodeForAi(nodeName);
        Mat? raw = null;

        if (targetNode != null)
        {
            if (VisionToolRegistry.Default.IsSameToolType(targetNode.Type, "ImageSource"))
            {
                var srcDef = _config?.ImageSources?.FirstOrDefault(s =>
                    string.Equals(s.Name, targetNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (srcDef != null)
                {
                    raw = GetImageSourceCache(srcDef.Name);
                    if (raw == null || raw.Empty())
                    {
                        raw?.Dispose();
                        raw = LoadImageFromSourceForPreview(srcDef);
                        if (raw != null && !raw.Empty())
                        {
                            SetImageSourceCache(srcDef.Name, srcDef.FilePath ?? srcDef.SourceType.ToString(), raw);
                            using var displayMat = PrepareDisplayImageForSharedContext(raw, srcDef);
                            _sharedImage.SetImage(displayMat);
                        }
                    }
                }
            }
            else
            {
                raw = GetWorkingImageSnapshotForNode(targetNode);
            }
        }
        else
        {
            raw = _sharedImage.GetSnapshot();
            if ((raw == null || raw.Empty()) && _config?.ImageSources?.Count > 0)
            {
                var firstSrc = _config.ImageSources[0];
                raw?.Dispose();
                raw = GetImageSourceCache(firstSrc.Name);
                if (raw == null || raw.Empty())
                {
                    raw?.Dispose();
                    raw = LoadImageFromSourceForPreview(firstSrc);
                    if (raw != null && !raw.Empty())
                    {
                        SetImageSourceCache(firstSrc.Name, firstSrc.FilePath ?? firstSrc.SourceType.ToString(), raw);
                        using var displayMat = PrepareDisplayImageForSharedContext(raw, firstSrc);
                        _sharedImage.SetImage(displayMat);
                    }
                }
            }
        }

        if (raw == null || raw.IsDisposed || raw.Empty())
        {
            raw?.Dispose();
            return null;
        }

        if (!afterPreprocess) return raw;

        try
        {
            if (targetNode != null)
            {
                var prep = ResolveToolImageForPreview(raw, targetNode);
                raw.Dispose();
                return prep;
            }
            var globalPrep = _preprocessor.Run(raw, _config?.Preprocess ?? new PreprocessSettings());
            raw.Dispose();
            return globalPrep;
        }
        catch
        {
            return raw;
        }
    }

    internal void ReloadImageSourceCacheForAi(ImageSourceDefinition srcDef)
    {
        if (srcDef == null) return;
        ClearImageSourceCache(srcDef.Name);
        if (srcDef.SourceType is ImageSourceType.File or ImageSourceType.Folder or ImageSourceType.Pdf)
        {
            using var mat = LoadImageFromSourceForPreview(srcDef);
            if (mat != null && !mat.Empty())
            {
                SetImageSourceCache(srcDef.Name, srcDef.FilePath ?? srcDef.FolderPath ?? srcDef.PdfPath, mat);
                using var displayMat = PrepareDisplayImageForSharedContext(mat, srcDef);
                _sharedImage.SetImage(displayMat);
            }
        }
    }

    internal (bool Ok, string Message, string? SavedPath) TeachTemplateForAi(string refName, Roi? templateRoi)
    {
        if (_config == null) return (false, "Chưa có Job đang mở.", null);
        var node = FindNodeForAi(refName);
        if (node == null) return (false, $"Không tìm thấy node '{refName}'.", null);

        SelectedNode = node;

        if (IsOriginNodeType(node.Type))
        {
            var origin = ResolveOriginDef(node.RefName, createIfMissing: true);
            if (origin == null) return (false, $"Không tìm thấy cấu hình Origin '{node.RefName}'.", null);
            if (templateRoi != null && templateRoi.Width > 0 && templateRoi.Height > 0)
            {
                origin.TemplateRoi = templateRoi;
                if (origin.SearchRoi.Width <= 0 || origin.SearchRoi.Height <= 0)
                {
                    origin.SearchRoi = ExpandRoi(templateRoi, 40);
                }
            }
            if (origin.TemplateRoi.Width <= 0 || origin.TemplateRoi.Height <= 0)
                return (false, "TemplateRoi chưa hợp lệ (width/height phải > 0).", null);

            origin.WorldPosition = RoiCenterToWorld(origin.TemplateRoi);
            var tplBaseName = Path.GetFileNameWithoutExtension(BuildOriginTemplateFileName(origin, _config));
            TrySaveTemplateImage(tplBaseName, origin.TemplateRoi, isOrigin: true, pointName: null);
            _lastRun = null;
            InvalidateOriginTemplatePreviewCache();
            RefreshOriginTemplatePreview();
            NotifyAiMutationCompleted();
            return (File.Exists(origin.TemplateImageFile),
                File.Exists(origin.TemplateImageFile)
                    ? $"Đã dạy mẫu Origin '{node.RefName}' ({origin.TemplateRoi.Width}x{origin.TemplateRoi.Height}px)."
                    : $"Không thể lưu template cho Origin '{node.RefName}' (kiểm tra ảnh nguồn).",
                origin.TemplateImageFile);
        }

        if (VisionToolRegistry.Default.IsSameToolType(node.Type, "Point"))
        {
            var pt = _config.Points.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            if (pt == null) return (false, $"Không tìm thấy Point '{node.RefName}'.", null);
            if (templateRoi != null && templateRoi.Width > 0 && templateRoi.Height > 0)
                pt.TemplateRoi = templateRoi;
            if (pt.TemplateRoi.Width <= 0 || pt.TemplateRoi.Height <= 0)
                return (false, "TemplateRoi của Point chưa hợp lệ.", null);

            TrySaveTemplateImage(pt.Name.ToLowerInvariant(), pt.TemplateRoi, isOrigin: false, pointName: pt.Name);
            NotifyAiMutationCompleted();
            return (File.Exists(pt.TemplateImageFile),
                $"Đã dạy mẫu Point '{pt.Name}'.",
                pt.TemplateImageFile);
        }

        if (VisionToolRegistry.Default.IsSameToolType(node.Type, "ObjectCounting"))
        {
            var oc = _config.ObjectCountings.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            if (oc == null) return (false, $"Không tìm thấy ObjectCounting '{node.RefName}'.", null);
            if (templateRoi != null && templateRoi.Width > 0 && templateRoi.Height > 0)
                oc.TemplateRoi = templateRoi;
            if (oc.TemplateRoi.Width <= 0 || oc.TemplateRoi.Height <= 0)
                return (false, "TemplateRoi của ObjectCounting chưa hợp lệ.", null);

            TrySaveObjectCountingTemplateImage(oc.Name, oc.TemplateRoi);
            RefreshObjectCountingTemplatePreview();
            NotifyAiMutationCompleted();
            return (File.Exists(oc.TemplateImageFile),
                $"Đã dạy mẫu ObjectCounting '{oc.Name}' ({oc.TemplateRoi.Width}x{oc.TemplateRoi.Height}px).",
                oc.TemplateImageFile);
        }

        if (VisionToolRegistry.Default.IsSameToolType(node.Type, "SurfaceCompare"))
        {
            var sc = _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            if (sc == null) return (false, $"Không tìm thấy SurfaceCompare '{node.RefName}'.", null);
            if (templateRoi != null && templateRoi.Width > 0 && templateRoi.Height > 0)
                sc.TemplateRoi = templateRoi;
            if (sc.TemplateRoi.Width <= 0 || sc.TemplateRoi.Height <= 0)
                return (false, "TemplateRoi của SurfaceCompare chưa hợp lệ.", null);

            TrySaveSurfaceCompareTemplateImage(sc.Name, sc.TemplateRoi);
            NotifyAiMutationCompleted();
            return (File.Exists(sc.TemplateImageFile),
                $"Đã dạy mẫu SurfaceCompare '{sc.Name}'.",
                sc.TemplateImageFile);
        }

        if (VisionToolRegistry.Default.IsSameToolType(node.Type, "ContourCompare"))
        {
            var cc = _config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            if (cc == null) return (false, $"Không tìm thấy ContourCompare '{node.RefName}'.", null);
            if (templateRoi != null && templateRoi.Width > 0 && templateRoi.Height > 0)
                cc.TemplateRoi = templateRoi;
            if (cc.TemplateRoi.Width <= 0 || cc.TemplateRoi.Height <= 0)
                return (false, "TemplateRoi của ContourCompare chưa hợp lệ.", null);

            TrySaveContourCompareTemplateImage(cc.Name, cc.TemplateRoi);
            NotifyAiMutationCompleted();
            return (File.Exists(cc.TemplateImageFile),
                $"Đã dạy mẫu ContourCompare '{cc.Name}'.",
                cc.TemplateImageFile);
        }

        return (false, $"Tool '{node.Type}' không hỗ trợ dạy mẫu template.", null);
    }

    internal async Task<(InspectionResult? Result, string? Error)> RunFlowForAiAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await RunFlowAsync().ConfigureAwait(true);
        return (_lastRun, _lastRunError);
    }

    internal void AutoLayoutAllNodesForAi(bool fitView)
    {
        if (Nodes.Count == 0) return;

        if (IsMultiCameraJob)
        {
            AutoLayoutByCameraBranches();
            if (fitView) TriggerAutoFitGraph();
            return;
        }

        var inDegree = Nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = Nodes.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var e in Edges)
        {
            if (outgoing.TryGetValue(e.FromNodeId, out var list) && inDegree.ContainsKey(e.ToNodeId))
            {
                list.Add(e.ToNodeId);
                inDegree[e.ToNodeId]++;
            }
        }

        var level = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        foreach (var id in queue) level[id] = 0;

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            int curLvl = level[cur];
            foreach (var next in outgoing[cur])
            {
                level[next] = Math.Max(level.GetValueOrDefault(next, 0), curLvl + 1);
                inDegree[next]--;
                if (inDegree[next] == 0) queue.Enqueue(next);
            }
        }

        foreach (var n in Nodes)
        {
            if (!level.ContainsKey(n.Id)) level[n.Id] = 0;
        }

        const double startX = 80;
        const double startY = 100;
        const double colStep = 240;
        const double rowStep = 170;

        var groups = Nodes.GroupBy(n => level[n.Id]).OrderBy(g => g.Key);
        foreach (var g in groups)
        {
            var items = g.OrderBy(n => n.Y).ThenBy(n => n.RefName).ToList();
            for (int row = 0; row < items.Count; row++)
            {
                items[row].X = startX + g.Key * colStep;
                items[row].Y = startY + row * rowStep;
            }
        }

        NotifyAiMutationCompleted();
        if (fitView) TriggerAutoFitGraph();
    }

    internal (bool Ok, string Message, string? Path) SaveJobForAi(string? filePath)
    {
        if (_config == null) return (false, "Chưa có Job để lưu.", null);
        var target = string.IsNullOrWhiteSpace(filePath) ? CurrentJobFilePath : filePath.Trim();
        if (string.IsNullOrWhiteSpace(target))
            return (false, "Job chưa có đường dẫn. Vui lòng truyền tham số filePath (.job).", null);

        if (!target.EndsWith(".job", StringComparison.OrdinalIgnoreCase))
            target += ".job";

        try
        {
            var workingDir = EnsureCurrentTempWorkingDir();
            _config.ProductCode = ProductCode;
            _config.StopPoint = JobStopPoint;
            _config.StepSize = JobStepSize;
            _config.StopEa = JobStopEa;
            SyncToolGraphToConfig();
            EnsureTemplatePathsAbsolute(_config);
            _jobService.SaveJob(_config, workingDir, target);
            CurrentJobFilePath = target;
            DiscardPendingAutoSave();
            IsDirty = false;
            _recentJobsService?.AddRecentJob(target);
            return (true, $"Đã lưu Job thành công tới '{target}'.", target);
        }
        catch (Exception ex)
        {
            return (false, $"Lưu Job thất bại: {ex.Message}", null);
        }
    }

    internal void NotifyAiMutationCompleted()
    {
        if (_config != null)
        {
            _config.ProductCode = ProductCode;
            _config.StopPoint = JobStopPoint;
            _config.StepSize = JobStepSize;
            _config.StopEa = JobStopEa;
        }
        SyncToolGraphToConfig();
        SyncAllAvailableReferenceNamesAndNotify();
        RefreshGraphBranchMetadata();
        RaiseToolPropertyPanelsChanged();
        UpdateNodeExecutionTimes();
        RefreshPreviews();
        RequestAutoSave();
    }

    internal void SetJobGlobalSettingsForAi(string? productCode, double? pixelsPerMm, int? stopPoint, int? stepSize, int? stopEa)
    {
        if (_config == null) return;
        if (!string.IsNullOrWhiteSpace(productCode))
        {
            ProductCode = productCode.Trim();
            _config.ProductCode = ProductCode;
        }
        if (pixelsPerMm.HasValue && pixelsPerMm.Value > 0)
        {
            _config.PixelsPerMm = pixelsPerMm.Value;
            OnPropertyChanged(nameof(PixelsPerMm));
        }
        if (stopPoint.HasValue)
        {
            JobStopPoint = Math.Clamp(stopPoint.Value, 0, short.MaxValue);
            _config.StopPoint = JobStopPoint;
        }
        if (stepSize.HasValue)
        {
            JobStepSize = Math.Clamp(stepSize.Value, 0, short.MaxValue);
            _config.StepSize = JobStepSize;
        }
        if (stopEa.HasValue)
        {
            JobStopEa = Math.Max(0, stopEa.Value);
            _config.StopEa = JobStopEa;
        }
        NotifyAiMutationCompleted();
    }

    internal List<(string Label, Roi Roi, Scalar Color)> CollectOverlayRoisForAi()
    {
        var list = new List<(string, Roi, Scalar)>();
        if (_config == null) return list;

        if (_config.Origin.SearchRoi.Width > 0 && _config.Origin.SearchRoi.Height > 0)
            list.Add(("Origin S", _config.Origin.SearchRoi, new Scalar(255, 200, 0)));
        if (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
            list.Add(("Origin T", _config.Origin.TemplateRoi, new Scalar(0, 255, 0)));

        foreach (var b in _config.BlobDetections)
            if (b.InspectRoi.Width > 0 && b.InspectRoi.Height > 0)
                list.Add((b.Name, b.InspectRoi, new Scalar(0, 165, 255)));

        foreach (var o in _config.ObjectCountings)
        {
            if (o.SearchRoi.Width > 0 && o.SearchRoi.Height > 0)
                list.Add((o.Name, o.SearchRoi, new Scalar(0, 220, 255)));
            if (o.TemplateRoi.Width > 0 && o.TemplateRoi.Height > 0)
                list.Add(($"{o.Name} T", o.TemplateRoi, new Scalar(0, 255, 120)));
        }

        foreach (var ocr in _config.Ocrs)
            if (ocr.SearchRoi.Width > 0 && ocr.SearchRoi.Height > 0)
                list.Add((ocr.Name, ocr.SearchRoi, new Scalar(255, 0, 255)));

        foreach (var cd in _config.CodeDetections)
            if (cd.SearchRoi.Width > 0 && cd.SearchRoi.Height > 0)
                list.Add((cd.Name, cd.SearchRoi, new Scalar(255, 128, 0)));

        foreach (var sc in _config.SurfaceCompares)
            if (sc.InspectRoi.Width > 0 && sc.InspectRoi.Height > 0)
                list.Add((sc.Name, sc.InspectRoi, new Scalar(0, 255, 255)));

        foreach (var cc in _config.ContourCompares)
            if (cc.InspectRoi.Width > 0 && cc.InspectRoi.Height > 0)
                list.Add((cc.Name, cc.InspectRoi, new Scalar(255, 255, 0)));

        foreach (var c in _config.CircleFinders)
            if (c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                list.Add((c.Name, c.SearchRoi, new Scalar(128, 255, 0)));

        foreach (var l in _config.Lines)
            if (l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)
                list.Add((l.Name, l.SearchRoi, new Scalar(255, 100, 100)));

        foreach (var cal in _config.Calipers)
            if (cal.SearchRoi.Width > 0 && cal.SearchRoi.Height > 0)
                list.Add((cal.Name, cal.SearchRoi, new Scalar(100, 180, 255)));

        return list;
    }

    private static Roi ExpandRoi(Roi r, int pad) => new()
    {
        X = Math.Max(0, r.X - pad),
        Y = Math.Max(0, r.Y - pad),
        Width = Math.Max(1, r.Width + pad * 2),
        Height = Math.Max(1, r.Height + pad * 2),
        Angle = r.Angle
    };
}
