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
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.VisionEngine;
namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public ObservableCollection<ToolGraphNodeViewModel> SelectedNodes { get; } = new();
    
        partial void OnSelectedNodeChanged(ToolGraphNodeViewModel? value)
        {
            OnPropertyChanged(nameof(EnableRoiEditingInPreview));
            OnPropertyChanged(nameof(IsResultViewNode));

            // Xóa ô nhập SỐ ĐO THỰC TẾ khi chuyển sang công cụ KHÁC (giữ nguyên nếu vẫn là chính công cụ đó,
            // ví dụ sau khi chạy lại Flow hoặc calib xong) để tránh calib nhầm số đo của công cụ trước.
            if (!string.Equals(_selectedNodePrevRefName, value?.RefName, StringComparison.OrdinalIgnoreCase))
            {
                ResetCalibActualMm();
            }

            // LƯU Ý (PERFORMANCE): RaiseToolPropertyPanelsChanged() chỉ được gọi MỘT LẦN ở cuối hàm.
            // Trước đây gọi 2 lần (đầu + cuối) khiến mỗi lần chọn node phải raise ~60 property
            // và đọc lại file template Origin 2 lần => gây lag khi chuyển qua lại giữa các node.
            SelectedEdge = null;
            if (_selectedNodeHook is not null)
            {
                _selectedNodeHook.PropertyChanged -= SelectedNode_PropertyChanged;
            }
    
            _selectedNodeHook = value;
            if (_selectedNodeHook is not null)
            {
                _selectedNodeHook.PropertyChanged += SelectedNode_PropertyChanged;
            }
    
            _selectedNodePrevRefName = value?.RefName;
            if (value is null)
            {
                ActiveRoiLabel = string.Empty;
                ClearNodeSelection();
            }
            else
            {
                if (string.Equals(value.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} CIR";
                else if (string.Equals(value.Type, "Origin", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = "Origin S";
                else if (string.Equals(value.Type, "Point", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} S";
                else if (string.Equals(value.Type, "Line", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} L";
                else if (string.Equals(value.Type, "Caliper", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} Cal";
                else if (string.Equals(value.Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} LP";
                else if (string.Equals(value.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase) || string.Equals(value.Type, "EdgePair", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} EPD";
                else if (string.Equals(value.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} B";
                else if (string.Equals(value.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} SC";
                else if (string.Equals(value.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} CC";
                else if (string.Equals(value.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(value.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
                    ActiveRoiLabel = $"{value.RefName} OC";

                // If selection is empty or this node isn't part of multi-selection, treat it as a single-select.
                if (SelectedNodes.Count == 0 || !value.IsSelected)
                {
                    SetSingleNodeSelection(value);
                }
                else if (!SelectedNodes.Contains(value))
                {
                    // Safety: keep SelectedNodes consistent.
                    SelectedNodes.Add(value);
                }
            }
    
            SyncPreprocessChoices();
            SyncSelectedToolPreprocessChoiceFromGraph();
            SyncTextNodeConditionRows();
            SelectSurfaceCompareDebugNode(value);
            SelectContourCompareDebugNode(value);
            RaiseToolPropertyPanelsChanged();
            // Dùng RefreshPreviews() (có cơ chế coalescing) thay vì RefreshSelectedPreview() đồng bộ:
            // nhờ đó thao tác chọn node + xóa node + đổi thuộc tính trong cùng 1 khoảng debounce
            // chỉ tốn ĐÚNG 1 lượt dựng Preview => hết lag khi chuyển qua lại giữa các node.
            RefreshPreviews();
        }
    
        public void ClearNodeSelection()
        {
            foreach (var n in SelectedNodes)
            {
                n.IsSelected = false;
            }
    
            SelectedNodes.Clear();
        }
    
        public void SetSingleNodeSelection(ToolGraphNodeViewModel node)
        {
            if (node is null)
            {
                return;
            }
    
            ClearNodeSelection();
            node.IsSelected = true;
            SelectedNodes.Add(node);
        }

        public void SelectAllNodes()
        {
            ClearNodeSelection();
            SelectedEdge = null;

            foreach (var node in Nodes)
            {
                node.IsSelected = true;
                SelectedNodes.Add(node);
            }

            SelectedNode = Nodes.FirstOrDefault();
        }
    
        public void ToggleNodeSelection(ToolGraphNodeViewModel node)
        {
            if (node is null)
            {
                return;
            }
    
            if (node.IsSelected)
            {
                node.IsSelected = false;
                SelectedNodes.Remove(node);
                if (ReferenceEquals(SelectedNode, node))
                {
                    SelectedNode = SelectedNodes.Count > 0 ? SelectedNodes[0] : null;
                }
            }
            else
            {
                node.IsSelected = true;
                SelectedNodes.Add(node);
                // Keep the first-selected node as the primary for properties/preview.
                if (SelectedNode is null)
                {
                    SelectedNode = node;
                }
            }
        }
    
        private List<OverlayItem> _selectedNodeOverlayItems = new();

        /// <summary>Overlay của preview chính; bị chặn ghi đè khi đang xem lại nấc lịch sử (xem SelectedNodePreviewImage).</summary>
        public List<OverlayItem> SelectedNodeOverlayItems
        {
            get => _selectedNodeOverlayItems;
            set
            {
                if (IsViewingHistoricalRecentPart && !_allowHistoricalPreviewWrite) return;
                SetProperty(ref _selectedNodeOverlayItems, value);
            }
        }
        public ICommand DeleteSelectedNodeCommand { get; }
        public ICommand DeleteSelectedEdgeCommand { get; }
        public ICommand DeleteSelectionCommand { get; }
        public ICommand CopySelectedNodeCommand { get; }
        public ICommand PasteNodeCommand { get; }
        public ICommand AutoTunePreprocessCommand { get; }
        public ICommand CancelAutoTuneCommand { get; }
    
        public void SelectEdge(ToolGraphEdgeViewModel? edge)
        {
            SelectedNode = null;
            SelectedEdge = edge;
        }
        
        partial void OnSelectedEdgeChanged(ToolGraphEdgeViewModel? oldValue, ToolGraphEdgeViewModel? newValue)
        {
            if (oldValue != null)
            {
                oldValue.IsSelected = false;
            }
            if (newValue != null)
            {
                newValue.IsSelected = true;
            }
        }
    
        private void DeleteSelectedEdge()
        {
            if (SelectedEdge is null)
            {
                return;
            }
    
            ClearToolInputByEdge(SelectedEdge);
            Edges.Remove(SelectedEdge);
            SelectedEdge = null;
            SyncEdgesToConfig();
            RaiseToolPropertyPanelsChanged();
            RefreshPreviews();
            RequestAutoSave();
        }

        /// <summary>Ảnh chụp nhanh một node được copy (đủ để nhân bản định nghĩa + vị trí).</summary>
        private sealed class CopiedNodeSnapshot
        {
            public string RefName { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public double X { get; set; }
            public double Y { get; set; }
        }

        private readonly List<CopiedNodeSnapshot> _copiedNodes = new();
        private readonly List<(int FromIndex, int ToIndex, string FromPort, string ToPort)> _copiedInternalEdges = new();
        private readonly List<(int ToIndex, string FromNodeId, string FromPort, string ToPort)> _copiedIncomingEdges = new();

        private void CopySelectedNode()
        {
            bool IsCopyable(ToolGraphNodeViewModel? n) =>
                n is not null && !string.Equals(n.Type, "Origin", StringComparison.OrdinalIgnoreCase);

            // Copy toàn bộ vùng chọn (multi-select). Nếu chưa có multi-select thì chỉ copy node đang chọn.
            var sources = SelectedNodes.Where(IsCopyable).ToList();
            if (sources.Count == 0 && IsCopyable(SelectedNode))
            {
                sources.Add(SelectedNode!);
            }

            _copiedNodes.Clear();
            _copiedInternalEdges.Clear();
            _copiedIncomingEdges.Clear();
            if (sources.Count == 0)
            {
                return;
            }

            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < sources.Count; i++)
            {
                var n = sources[i];
                _copiedNodes.Add(new CopiedNodeSnapshot { RefName = n.RefName, Type = n.Type, X = n.X, Y = n.Y });
                if (!string.IsNullOrWhiteSpace(n.Id))
                {
                    indexById[n.Id] = i;
                }
            }

            // Ghi nhớ các cạnh: cạnh nội bộ (2 đầu đều thuộc vùng chọn) và cạnh đi vào từ node bên ngoài.
            foreach (var e in Edges)
            {
                var fromInternal = indexById.TryGetValue(e.FromNodeId, out var fromIdx);
                var toInternal = indexById.TryGetValue(e.ToNodeId, out var toIdx);

                if (fromInternal && toInternal)
                {
                    _copiedInternalEdges.Add((fromIdx, toIdx, e.FromPort, e.ToPort));
                }
                else if (!fromInternal && toInternal)
                {
                    _copiedIncomingEdges.Add((toIdx, e.FromNodeId, e.FromPort, e.ToPort));
                }
            }
        }

        private void PasteNode()
        {
            if (_copiedNodes.Count == 0 || _config is null)
            {
                return;
            }

            var options = new System.Text.Json.JsonSerializerOptions();
            var newNodes = new List<ToolGraphNodeViewModel>(_copiedNodes.Count);

            // Dịch chuyển nhẹ để các bản sao không nằm đè lên node gốc.
            const double pasteOffset = 30.0;

            foreach (var snap in _copiedNodes)
            {
                var newName = GenerateDefaultRefName(snap.Type);
                var newNode = new ToolGraphNodeViewModel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = snap.Type,
                    RefName = newName,
                    X = Math.Round((snap.X + pasteOffset) / 10.0) * 10.0,
                    Y = Math.Round((snap.Y + pasteOffset) / 10.0) * 10.0
                };
                newNode.PropertyChanged += Node_PropertyChanged;
                newNode.EnsurePortsInitialized();

                CloneNodeDefinition(snap.Type, snap.RefName, newName, options);

                Nodes.Add(newNode);
                newNodes.Add(newNode);
            }

            // Tái tạo các cạnh nối giữa những node vừa được nhân bản (giữ nguyên cấu trúc graph con).
            foreach (var (fromIdx, toIdx, fromPort, toPort) in _copiedInternalEdges)
            {
                if (fromIdx < 0 || fromIdx >= newNodes.Count || toIdx < 0 || toIdx >= newNodes.Count)
                {
                    continue;
                }
                Edges.Add(new ToolGraphEdgeViewModel(newNodes[fromIdx], newNodes[toIdx], fromPort, toPort));
            }

            // Tái tạo các cạnh đi vào từ node bên ngoài vùng chọn (ví dụ Preprocess -> Caliper).
            foreach (var (toIdx, fromNodeId, fromPort, toPort) in _copiedIncomingEdges)
            {
                if (toIdx < 0 || toIdx >= newNodes.Count)
                {
                    continue;
                }
                var fromNode = Nodes.FirstOrDefault(n => string.Equals(n.Id, fromNodeId, StringComparison.OrdinalIgnoreCase));
                if (fromNode is not null)
                {
                    Edges.Add(new ToolGraphEdgeViewModel(fromNode, newNodes[toIdx], fromPort, toPort));
                }
            }

            SyncEdgesToConfig();

            // Chọn toàn bộ các node vừa dán để người dùng thấy kết quả multi-copy.
            ClearNodeSelection();
            foreach (var n in newNodes)
            {
                n.IsSelected = true;
                SelectedNodes.Add(n);
            }
            SelectedNode = newNodes[newNodes.Count - 1];

            SyncSelectedToolPreprocessChoiceFromGraph();
            SyncAllAvailableReferenceNamesAndNotify();
            RaiseToolPropertyPanelsChanged();
            RefreshPreviews();
            RequestAutoSave();
        }

        /// <summary>
        /// Nhân bản định nghĩa (definition) của một node theo Type. Tách riêng để dùng chung cho
        /// cả copy 1 node lẫn copy nhiều node cùng lúc.
        /// </summary>
        private void CloneNodeDefinition(string type, string oldName, string newName, System.Text.Json.JsonSerializerOptions options)
        {
            if (_config is null || string.IsNullOrWhiteSpace(type))
            {
                return;
            }

            if (type.Equals("Point", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Points, oldName, newName, options);
            else if (type.Equals("Line", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Lines, oldName, newName, options);
            else if (type.Equals("Caliper", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Calipers, oldName, newName, options);
            else if (type.Equals("Distance", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Distances, oldName, newName, options);
            else if (type.Equals("LineLineDistance", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.LineToLineDistances, oldName, newName, options);
            else if (type.Equals("PointLineDistance", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.PointToLineDistances, oldName, newName, options);
            else if (type.Equals("SegmentLineDistance", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.SegmentLineDistances, oldName, newName, options);
            else if (type.Equals("Angle", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Angles, oldName, newName, options);
            else if (type.Equals("Condition", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Conditions, oldName, newName, options);
            else if (type.Equals("BlobDetection", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.BlobDetections, oldName, newName, options);
            else if (type.Equals("LinePairDetection", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.LinePairDetections, oldName, newName, options);
            else if (type.Equals("EdgePair", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.EdgePairs, oldName, newName, options);
            else if (type.Equals("EdgePairDetect", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.EdgePairDetections, oldName, newName, options);
            else if (type.Equals("CircleFinder", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CircleFinders, oldName, newName, options);
            else if (type.Equals("Diameter", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Diameters, oldName, newName, options);
            else if (type.Equals("CodeDetection", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CodeDetections, oldName, newName, options);
            else if (type.Equals("OCR", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Ocrs, oldName, newName, options);
            else if (type.Equals("SurfaceCompare", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.SurfaceCompares, oldName, newName, options);
            else if (type.Equals("ContourCompare", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.ContourCompares, oldName, newName, options);
            else if ((type.Equals("ObjectCounting", StringComparison.OrdinalIgnoreCase) || type.Equals("ObjectCouting", StringComparison.OrdinalIgnoreCase)) && _config.ObjectCountings is not null) CloneDefinition(_config.ObjectCountings, oldName, newName, options);
            else if (type.Equals("Text", StringComparison.OrdinalIgnoreCase) || type.Equals("TextNode", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.TextNodes, oldName, newName, options);
            else if (type.Equals("ImageSource", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.ImageSources, oldName, newName, options);
            else if (type.Equals("ImageOutput", StringComparison.OrdinalIgnoreCase) || type.Equals("OutputImage", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.ImageOutputs, oldName, newName, options);
            else if (type.Equals("Preprocess", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.PreprocessNodes, oldName, newName, options);
            else if (type.Equals("Crop", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.Crops, oldName, newName, options);
            else if (type.Equals("ColorDiff", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.ColorDiffs, oldName, newName, options);
            else if (type.Equals("ImgArithmetic", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.ImgArithmetics, oldName, newName, options);
            else if (type.Equals("CreatePoint", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CreatePoints, oldName, newName, options);
            else if (type.Equals("CreateLine", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CreateLines, oldName, newName, options);
            else if (type.Equals("CreateRect", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CreateRects, oldName, newName, options);
            else if (type.Equals("CreateCircle", StringComparison.OrdinalIgnoreCase)) CloneDefinition(_config.CreateCircles, oldName, newName, options);
            else if (type.Equals("ResultTransfer", StringComparison.OrdinalIgnoreCase) && _config.ResultTransfers is not null) CloneDefinition(_config.ResultTransfers, oldName, newName, options);
            else if (type.Equals("PlcRead", StringComparison.OrdinalIgnoreCase) && _config.PlcReads is not null) CloneDefinition(_config.PlcReads, oldName, newName, options);
            else if (type.Equals("PlcWrite", StringComparison.OrdinalIgnoreCase) && _config.PlcWrites is not null) CloneDefinition(_config.PlcWrites, oldName, newName, options);
            else if (type.Equals("PlcWait", StringComparison.OrdinalIgnoreCase) && _config.PlcWaits is not null) CloneDefinition(_config.PlcWaits, oldName, newName, options);
            else if (type.Equals("PlcTrigger", StringComparison.OrdinalIgnoreCase) && _config.PlcTriggers is not null) CloneDefinition(_config.PlcTriggers, oldName, newName, options);
        }

        private void CloneDefinition<T>(List<T> list, string oldName, string newName, System.Text.Json.JsonSerializerOptions options) where T : class
        {
            var def = list.FirstOrDefault(x => {
                var prop = x.GetType().GetProperty("Name");
                if (prop != null)
                {
                    var val = prop.GetValue(x) as string;
                    return string.Equals(val, oldName, StringComparison.OrdinalIgnoreCase);
                }
                return false;
            });
            
            if (def != null)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(def, options);
                var clone = System.Text.Json.JsonSerializer.Deserialize<T>(json, options);
                if (clone != null)
                {
                    var prop = clone.GetType().GetProperty("Name");
                    if (prop != null && prop.CanWrite)
                    {
                        prop.SetValue(clone, newName);
                    }
                    list.Add(clone);
                }
            }
        }

    
        public void DeleteEdge(ToolGraphEdgeViewModel edge)
        {
            if (edge is null)
            {
                return;
            }
    
            ClearToolInputByEdge(edge);
            Edges.Remove(edge);
            SelectedEdge = null;
            SyncEdgesToConfig();
            RaiseToolPropertyPanelsChanged();
            RefreshPreviews();
            RequestAutoSave();
        }
    
        private PreprocessNodeDefinition? SelectedPreprocessNodeDef()
        {
            if (_config is null || SelectedNode is null)
                return null;
            if (!string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.IsNullOrWhiteSpace(SelectedNode.RefName))
            {
                SelectedNode.RefName = "PRE1";
            }

            var def = _config.PreprocessNodes.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
            if (def is null)
            {
                def = new PreprocessNodeDefinition
                {
                    Name = SelectedNode.RefName,
                    Settings = new PreprocessSettings()
                };
                _config.PreprocessNodes.Add(def);
            }
            return def;
        }
    
        private void RemoveEdgesToSelectedNodePortsBeyondConditionCount(int inputCount)
        {
            if (SelectedNode is null)
                return;
            for (var i = Edges.Count - 1; i >= 0; i--)
            {
                var e = Edges[i];
                if (!string.Equals(e.ToNodeId, SelectedNode.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
    
                if (e.ToPort.StartsWith("In", StringComparison.OrdinalIgnoreCase) && int.TryParse(e.ToPort.Substring(2), out var idx) && idx > inputCount)
                {
                    Edges.RemoveAt(i);
                }
            }
        }
    
        private void RemoveEdgesToSelectedNodePort(string toPort)
        {
            if (SelectedNode is null)
                return;
            for (int i = Edges.Count - 1; i >= 0; i--)
            {
                var e = Edges[i];
                if (string.Equals(e.ToNodeId, SelectedNode.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(e.ToPort, toPort, StringComparison.OrdinalIgnoreCase))
                {
                    Edges.RemoveAt(i);
                }
            }
        }
    
        private void SelectedNode_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ToolGraphNodeViewModel.RefName) or nameof(ToolGraphNodeViewModel.Type))
            {
                if (e.PropertyName is nameof(ToolGraphNodeViewModel.RefName))
                {
                    RenameSelectedDefinitionIfNeeded();
                }
    
                RefreshPreviews();
                RaiseToolPropertyPanelsChanged();
            }
        }
    
        private sealed record NodeDefinitionSnapshot(System.Collections.IList Collection, object Definition);
        private sealed record DeletedNodeSnapshot(ToolGraphNodeViewModel Node, NodeDefinitionSnapshot? Definition);

        private void DeleteSelection()
        {
            if (SelectedEdge != null)
            {
                DeleteSelectedEdge();
                return;
            }

            var nodesToDelete = SelectedNodes.Where(Nodes.Contains).ToList();
            if (nodesToDelete.Count == 0 && SelectedNode is not null && Nodes.Contains(SelectedNode))
            {
                nodesToDelete.Add(SelectedNode);
            }

            if (nodesToDelete.Count == 0)
                return;

            DeleteNodesUndoably(nodesToDelete);
        }

        public void DeleteSelectedNode()
        {
            var node = SelectedNode;
            if (node is not null && Nodes.Contains(node))
                DeleteNodesUndoably(new[] { node });
        }

        private void DeleteNodesUndoably(IReadOnlyList<ToolGraphNodeViewModel> nodes)
        {
            var nodeSnapshots = nodes.Select(node => new DeletedNodeSnapshot(node, CaptureNodeDefinition(node))).ToList();
            var nodeIds = nodes.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var connectedEdges = Edges.Where(edge => nodeIds.Contains(edge.FromNodeId) || nodeIds.Contains(edge.ToNodeId)).ToList();
            var primaryNode = SelectedNode;

            UndoManager.Execute(new UndoRedoManager.DelegateAction(
                doAction: () => RemoveNodesFromGraph(nodes),
                undoAction: () => RestoreDeletedNodes(nodeSnapshots, connectedEdges, primaryNode)));
        }

        private NodeDefinitionSnapshot? CaptureNodeDefinition(ToolGraphNodeViewModel node)
        {
            var collection = GetNodeDefinitionCollection(node.Type);
            if (collection is null || string.IsNullOrWhiteSpace(node.RefName))
                return null;

            var definition = collection.Cast<object>().FirstOrDefault(item =>
                string.Equals(GetDefinitionName(item), node.RefName, StringComparison.OrdinalIgnoreCase));
            if (definition is null)
                return null;

            var definitionType = definition.GetType();
            var json = System.Text.Json.JsonSerializer.Serialize(definition, definitionType);
            var clone = System.Text.Json.JsonSerializer.Deserialize(json, definitionType);
            return clone is null ? null : new NodeDefinitionSnapshot(collection, clone);
        }

        private System.Collections.IList? GetNodeDefinitionCollection(string type)
        {
            if (_config is null)
                return null;

            return type.ToUpperInvariant() switch
            {
                "PREPROCESS" => _config.PreprocessNodes,
                "POINT" => _config.Points,
                "LINE" => _config.Lines,
                "CALIPER" => _config.Calipers,
                "DISTANCE" => _config.Distances,
                "LINELINEDISTANCE" => _config.LineToLineDistances,
                "POINTLINEDISTANCE" => _config.PointToLineDistances,
                "SEGMENTLINEDISTANCE" => _config.SegmentLineDistances,
                "ANGLE" => _config.Angles,
                "CONDITION" => _config.Conditions,
                "IMAGESOURCE" => _config.ImageSources,
                "IMAGEOUTPUT" or "OUTPUTIMAGE" => _config.ImageOutputs,
                "TEXT" or "TEXTNODE" => _config.TextNodes,
                "BLOBDETECTION" => _config.BlobDetections,
                "SURFACECOMPARE" => _config.SurfaceCompares,
                "CONTOURCOMPARE" => _config.ContourCompares,
                "OBJECTCOUNTING" or "OBJECTCOUTING" => _config.ObjectCountings,
                "LINEPAIRDETECTION" => _config.LinePairDetections,
                "EDGEPAIRDETECT" => _config.EdgePairDetections,
                "CIRCLEFINDER" => _config.CircleFinders,
                "DIAMETER" => _config.Diameters,
                "EDGEPAIR" => _config.EdgePairs,
                "CODEDETECTION" => _config.CodeDetections,
                "OCR" => _config.Ocrs,
                "CROP" => _config.Crops,
                "COLORDIFF" => _config.ColorDiffs,
                "IMGARITHMETIC" => _config.ImgArithmetics,
                "CREATEPOINT" => _config.CreatePoints,
                "CREATELINE" => _config.CreateLines,
                "CREATERECT" => _config.CreateRects,
                "CREATECIRCLE" => _config.CreateCircles,
                "RESULTTRANSFER" => _config.ResultTransfers,
                "PLCREAD" => _config.PlcReads,
                "PLCWRITE" => _config.PlcWrites,
                "PLCWAIT" => _config.PlcWaits,
                "PLCTRIGGER" => _config.PlcTriggers,
                "DBNODE" or "DATABASE" => _config.DbNodes,
                _ => null
            };
        }

        private static string? GetDefinitionName(object definition)
        {
            var type = definition.GetType();
            return (type.GetProperty("Name") ?? type.GetProperty("RefName"))?.GetValue(definition) as string;
        }

        private void RemoveNodesFromGraph(IReadOnlyList<ToolGraphNodeViewModel> nodes)
        {
            foreach (var node in nodes)
                RemoveNode(node);

            ClearNodeSelection();
            SelectedNode = null;
            CompleteNodeDeletion();
        }

        private void RestoreDeletedNodes(
            IReadOnlyList<DeletedNodeSnapshot> snapshots,
            IReadOnlyList<ToolGraphEdgeViewModel> edges,
            ToolGraphNodeViewModel? primaryNode)
        {
            foreach (var snapshot in snapshots)
            {
                if (snapshot.Definition is { } definition &&
                    !definition.Collection.Cast<object>().Any(item =>
                        string.Equals(GetDefinitionName(item), snapshot.Node.RefName, StringComparison.OrdinalIgnoreCase)))
                {
                    definition.Collection.Add(definition.Definition);
                }

                if (!Nodes.Contains(snapshot.Node))
                {
                    snapshot.Node.PropertyChanged += Node_PropertyChanged;
                    Nodes.Add(snapshot.Node);
                }
            }

            foreach (var edge in edges)
            {
                if (!Edges.Contains(edge))
                    Edges.Add(edge);
            }

            ClearNodeSelection();
            foreach (var snapshot in snapshots)
            {
                snapshot.Node.IsSelected = true;
                SelectedNodes.Add(snapshot.Node);
            }
            SelectedNode = primaryNode is not null && Nodes.Contains(primaryNode)
                ? primaryNode
                : snapshots.FirstOrDefault()?.Node;
            SelectedEdge = null;
            CompleteNodeDeletion();
        }

        private bool RemoveNode(ToolGraphNodeViewModel toRemove)
        {
            var idx = Nodes.IndexOf(toRemove);
            if (idx < 0)
            {
                return false;
            }
    
            if (_config is not null && !string.IsNullOrWhiteSpace(toRemove.RefName))
            {
                if (string.Equals(toRemove.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PreprocessNodes.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Point", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Points.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Line", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Lines.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Caliper", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Calipers.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Distance", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Distances.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase))
                {
                    _config.LineToLineDistances.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PointToLineDistances.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
                {
                    _config.SegmentLineDistances?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Angle", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Angles.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Condition", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Conditions.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ImageSources.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) || string.Equals(toRemove.Type, "OutputImage", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ImageOutputs?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Text", StringComparison.OrdinalIgnoreCase))
                {
                    _config.TextNodes.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
                {
                    _config.BlobDetections.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                {
                    _config.SurfaceCompares.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ContourCompares.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(toRemove.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ObjectCountings?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase))
                {
                    _config.LinePairDetections.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase))
                {
                    _config.EdgePairDetections.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CircleFinders.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "Diameter", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Diameters.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "EdgePair", StringComparison.OrdinalIgnoreCase))
                {
                    _config.EdgePairs.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
    
                if (string.Equals(toRemove.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CodeDetections.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "OCR", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Ocrs.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "Crop", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Crops.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ColorDiff", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ColorDiffs.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ImgArithmetics.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "CreatePoint", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CreatePoints.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "CreateLine", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CreateLines.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "CreateRect", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CreateRects.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "CreateCircle", StringComparison.OrdinalIgnoreCase))
                {
                    _config.CreateCircles.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ResultTransfer", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ResultTransfers?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "PlcRead", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PlcReads?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "PlcWrite", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PlcWrites?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "PlcWait", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PlcWaits?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "PlcTrigger", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PlcTriggers?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "DbNode", StringComparison.OrdinalIgnoreCase) || string.Equals(toRemove.Type, "Database", StringComparison.OrdinalIgnoreCase))
                {
                    _config.DbNodes?.RemoveAll(x => string.Equals(x.RefName, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "TextNode", StringComparison.OrdinalIgnoreCase))
                {
                    _config.TextNodes?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) || string.Equals(toRemove.Type, "OutputImage", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ImageOutputs?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    _config.PreprocessNodes?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    _config.ImageSources?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }

                if (string.Equals(toRemove.Type, "Condition", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Conditions?.RemoveAll(x => string.Equals(x.Name, toRemove.RefName, StringComparison.OrdinalIgnoreCase));
                }
            }
    
            Nodes.RemoveAt(idx);
            toRemove.PropertyChanged -= Node_PropertyChanged;
            for (var i = Edges.Count - 1; i >= 0; i--)
            {
                var e = Edges[i];
                if (string.Equals(e.FromNodeId, toRemove.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToNodeId, toRemove.Id, StringComparison.OrdinalIgnoreCase))
                {
                    Edges.RemoveAt(i);
                }
            }
    
            return true;
        }

        private void CompleteNodeDeletion()
        {
            _lastRun = null;
            _lastRunError = null;
            UpdateNodeExecutionTimes();
            SyncToolGraphToConfig();
            SyncAllAvailableReferenceNamesAndNotify();
            RefreshPreviews();
            RequestAutoSave();
        }
    
        public void AddNode(string type, System.Windows.Point canvasPosition)
        {
            _config ??= new VisionConfig
            {
                ProductCode = ProductCode,
                StopPoint = JobStopPoint,
                StepSize = JobStepSize
            };
            _config.ToolGraph ??= new ToolGraph();
            var node = new ToolGraphNodeViewModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = type,
                RefName = string.Empty,
                X = Math.Round(canvasPosition.X / 10.0) * 10.0,
                Y = Math.Round(canvasPosition.Y / 10.0) * 10.0
            };

            UndoManager.Execute(new UndoRedoManager.DelegateAction(
                doAction: () => AddNodeToGraph(node),
                undoAction: () =>
                {
                    if (RemoveNode(node))
                    {
                        ClearNodeSelection();
                        SelectedNode = null;
                        CompleteNodeDeletion();
                    }
                }));
        }

        private void AddNodeToGraph(ToolGraphNodeViewModel node)
        {
            _config ??= new VisionConfig
            {
                ProductCode = ProductCode,
                StopPoint = JobStopPoint,
                StepSize = JobStepSize
            };
            _config.ToolGraph ??= new ToolGraph();
            node.PropertyChanged += Node_PropertyChanged;
            Nodes.Add(node);
            // Ensure there is a backing definition in config so ROI overlays exist and can be taught immediately.
            EnsureDefinitionForNewNode(node);
            SyncAllAvailableReferenceNamesAndNotify();
            SelectedNode = node;
            RaiseToolPropertyPanelsChanged();
            CompleteNodeDeletion();
        }

        public void NotifyCanvasNodesMoved()
        {
            _lastRun = null;
            _lastRunError = null;
            IsDirty = true;
            RequestAutoSave();
            RefreshPreviews();
        }
    
        public void CreateEdge(ToolGraphNodeViewModel fromNode, ToolGraphNodeViewModel toNode, string fromPort = "Out", string toPort = "In")
        {
            if (fromNode is null || toNode is null)
            {
                return;
            }
    
            if (ReferenceEquals(fromNode, toNode))
            {
                return;
            }
    
            // Image-processing and SegmentLineDistance input ports accept a single source connection.
            // Replacing the prior edge keeps Properties Panel selection and canvas wiring synchronized.
            var isSegmentLineSinglePort = string.Equals(toNode.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(toPort, "L1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "L2", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "LineA", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "LineB", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "InA", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "InB", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "In1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toPort, "In2", StringComparison.OrdinalIgnoreCase));

            if (string.Equals(toPort, "Image", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toPort, "Preprocess", StringComparison.OrdinalIgnoreCase)
                || isSegmentLineSinglePort)
            {
                for (var i = Edges.Count - 1; i >= 0; i--)
                {
                    var e = Edges[i];
                    if (string.Equals(e.ToNodeId, toNode.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(e.ToPort, toPort, StringComparison.OrdinalIgnoreCase))
                    {
                        Edges.RemoveAt(i);
                    }
                }
            }
    
            var existed = Edges.Any(x => string.Equals(x.FromNodeId, fromNode.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ToNodeId, toNode.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(x.FromPort, fromPort, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ToPort, toPort, StringComparison.OrdinalIgnoreCase));
            if (existed)
            {
                return;
            }
    
            Edges.Add(new ToolGraphEdgeViewModel(fromNode, toNode, fromPort, toPort));
            SyncEdgesToConfig();
            // Auto-fill tool inputs based on graph wiring (VisionPro-like).
            if (_config is null)
            {
                return;
            }
    
            if (string.Equals(toNode.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) || string.Equals(toNode.Type, "OutputImage", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.ImageOutputs.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    def.InputNodeName = fromNode.RefName;
                    OnPropertyChanged(nameof(ImageOutput_InputNodeChoice));
                    RefreshPreviews();
                }
            }

            if (string.Equals(toNode.Type, "Distance", StringComparison.OrdinalIgnoreCase) && (string.Equals(fromNode.Type, "Point", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "Diameter", StringComparison.OrdinalIgnoreCase)))
            {
                var def = _config.Distances.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "P1", StringComparison.OrdinalIgnoreCase))
                        def.PointA = fromNode.RefName;
                    else if (string.Equals(toPort, "P2", StringComparison.OrdinalIgnoreCase))
                        def.PointB = fromNode.RefName;
                }
            }
            else if (string.Equals(toNode.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase) && (string.Equals(fromNode.Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "Caliper", StringComparison.OrdinalIgnoreCase)))
            {
                var def = _config.LineToLineDistances.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "L1", StringComparison.OrdinalIgnoreCase))
                        def.LineA = fromNode.RefName;
                    else if (string.Equals(toPort, "L2", StringComparison.OrdinalIgnoreCase))
                        def.LineB = fromNode.RefName;
                }
            }
            else if (string.Equals(toNode.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.PointToLineDistances.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "P1", StringComparison.OrdinalIgnoreCase) && string.Equals(fromNode.Type, "Point", StringComparison.OrdinalIgnoreCase))
                    {
                        def.Point = fromNode.RefName;
                    }
                    else if (string.Equals(toPort, "L1", StringComparison.OrdinalIgnoreCase) && (string.Equals(fromNode.Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "Caliper", StringComparison.OrdinalIgnoreCase)))
                    {
                        def.Line = fromNode.RefName;
                    }
                }
            }
            else if (string.Equals(toNode.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                _config.SegmentLineDistances ??= new List<SegmentLineDistance>();
                var def = _config.SegmentLineDistances.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is null && !string.IsNullOrWhiteSpace(toNode.RefName))
                {
                    def = new SegmentLineDistance { Name = toNode.RefName };
                    _config.SegmentLineDistances.Add(def);
                }

                if (def is not null && IsLineSourceNodeType(fromNode.Type))
                {
                    if (string.Equals(toPort, "L1", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "LineA", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "InA", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "In1", StringComparison.OrdinalIgnoreCase))
                        def.LineA = fromNode.RefName;
                    else if (string.Equals(toPort, "L2", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "LineB", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "InB", StringComparison.OrdinalIgnoreCase) || string.Equals(toPort, "In2", StringComparison.OrdinalIgnoreCase))
                        def.LineB = fromNode.RefName;
                    else if (string.IsNullOrWhiteSpace(def.LineA))
                        def.LineA = fromNode.RefName;
                    else if (string.IsNullOrWhiteSpace(def.LineB) && !string.Equals(def.LineA, fromNode.RefName, StringComparison.OrdinalIgnoreCase))
                        def.LineB = fromNode.RefName;
                }
            }
            else if (string.Equals(toNode.Type, "Angle", StringComparison.OrdinalIgnoreCase) && (string.Equals(fromNode.Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "Caliper", StringComparison.OrdinalIgnoreCase)))
            {
                var def = _config.Angles.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "L1", StringComparison.OrdinalIgnoreCase))
                        def.LineA = fromNode.RefName;
                    else if (string.Equals(toPort, "L2", StringComparison.OrdinalIgnoreCase))
                        def.LineB = fromNode.RefName;
                }
            }
            else if (string.Equals(toNode.Type, "EdgePair", StringComparison.OrdinalIgnoreCase) && (string.Equals(fromNode.Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(fromNode.Type, "Caliper", StringComparison.OrdinalIgnoreCase)))
            {
                var def = _config.EdgePairs.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "E1", StringComparison.OrdinalIgnoreCase))
                        def.RefA = fromNode.RefName;
                    else if (string.Equals(toPort, "E2", StringComparison.OrdinalIgnoreCase))
                        def.RefB = fromNode.RefName;
                }
            }
            else if (string.Equals(toNode.Type, "Diameter", StringComparison.OrdinalIgnoreCase) && string.Equals(fromNode.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.Diameters.FirstOrDefault(x => string.Equals(x.Name, toNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    if (string.Equals(toPort, "C1", StringComparison.OrdinalIgnoreCase))
                        def.CircleRef = fromNode.RefName;
                }
            }
    
            if (!_syncingInputs)
            {
                RaiseToolPropertyPanelsChanged();
                RefreshPreviews();
            }
        }
    
        private Dictionary<string, OpenCvSharp.Point2d> GetCurrentPointsMap()
        {
            var dict = new Dictionary<string, OpenCvSharp.Point2d>(StringComparer.OrdinalIgnoreCase);
            var overlayRun = ActiveOverlayRun;
            if (overlayRun?.Points != null)
            {
                foreach (var p in overlayRun.Points)
                    dict[p.Name] = p.Position;
            }
            if (overlayRun?.Origin != null && overlayRun.Origin.Pass)
            {
                dict["Origin"] = overlayRun.Origin.Position;
            }
            if (overlayRun?.CreatePoints != null)
            {
                foreach (var cp in overlayRun.CreatePoints)
                    dict[cp.Name] = new OpenCvSharp.Point2d(cp.X, cp.Y);
            }
            if (overlayRun?.CircleFinders != null)
            {
                foreach (var cf in overlayRun.CircleFinders)
                    if (cf.Found) dict[cf.Name] = cf.Center;
            }
            return dict;
        }

        private void AddConfigRoisForNode(ToolGraphNodeViewModel node, List<OverlayItem> dst)
        {
            if (_config is null || !ShowRoisInSelectedPreview)
            {
                return;
            }
    
            var config = _config;
            var showRois = ShowRoisInSelectedPreview;

            void AddPointRoi(string pointName)
            {
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, pointName, StringComparison.OrdinalIgnoreCase));
                if (p is null)
                {
                    return;
                }
    
                if (p.SearchRoi.Width > 0 && p.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(p.SearchRoi, Brushes.DeepSkyBlue, $"{p.Name} S"));
                }
    
                if (p.TemplateRoi.Width > 0 && p.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(p.TemplateRoi, Brushes.DeepSkyBlue, $"{p.Name} T"));
                }
            }
    
            void AddLineRoi(string lineName)
            {
                var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (l is not null)
                {
                    if (l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)
                    {
                        dst.Add(CreateRotatedRoi(l.SearchRoi, Brushes.MediumPurple, $"{l.Name} L"));
                    }
    
                    return;
                }
    
                var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }
    
                if (c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(c.SearchRoi, Brushes.Gold, $"{c.Name} Cal"));
                }
            }
    
            void AddCircleRoi(string circleName)
            {
                var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, circleName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }
    
                if (c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(c.SearchRoi, Brushes.MediumPurple, $"{c.Name} CIR"));
                }
            }
    
            void AddDistanceAnchorRoi(string anchorName)
            {
                if (string.IsNullOrWhiteSpace(anchorName))
                {
                    return;
                }
    
                // Point
                if (_config.Points.Any(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase)))
                {
                    AddPointRoi(anchorName);
                    return;
                }
    
                // CircleFinder
                if (_config.CircleFinders.Any(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase)))
                {
                    AddCircleRoi(anchorName);
                    return;
                }
    
                // Diameter -> CircleFinder
                var dia = _config.Diameters.FirstOrDefault(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase));
                if (dia is not null && !string.IsNullOrWhiteSpace(dia.CircleRef))
                {
                    AddCircleRoi(dia.CircleRef);
                }
            }
    
            void AddBlobRoi(string blobName)
            {
                var b = config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, blobName, StringComparison.OrdinalIgnoreCase));
                if (b is null)
                {
                    return;
                }
    
                if (!showRois)
                {
                    return;
                }

                var r = ActiveOverlayRun?.BlobDetections?.FirstOrDefault(x => string.Equals(x.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                var stroke = r is not null ? (r.Pass ? Brushes.LimeGreen : Brushes.Crimson) : Brushes.Gold;
                var distPart = (r is not null && b.MinBlobDistance > 0 && r.MeasuredMinDistance.HasValue) ? $" d:{r.MeasuredMinDistance.Value:0.#}" : string.Empty;
                var statusSuffix = r is not null ? $" [{r.Count}/{b.MaxAllowedBlobs}{distPart} {(r.Pass ? "OK" : "NG")}]" : string.Empty;
    
                if (b.Rois is not null && b.Rois.Count > 0)
                {
                    var hasValidInclude = false;
                    for (var i = 0; i < b.Rois.Count; i++)
                    {
                        var rr = b.Rois[i];
                        if (rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                        {
                            continue;
                        }
    
                        if (rr.Mode == BlobRoiMode.Exclude)
                        {
                            dst.Add(CreateRotatedRoi(rr.Roi, Brushes.Red, $"{b.Name} BX{i + 1}"));
                        }
                        else
                        {
                            hasValidInclude = true;
                            dst.Add(CreateRotatedRoi(rr.Roi, stroke, $"{b.Name} B{i + 1}{statusSuffix}"));
                        }
                    }
    
                    if (!hasValidInclude && b.InspectRoi.Width > 0 && b.InspectRoi.Height > 0)
                    {
                        dst.Add(CreateRotatedRoi(b.InspectRoi, stroke, $"{b.Name} B{statusSuffix}"));
                    }
    
                    return;
                }
    
                if (b.InspectRoi.Width > 0 && b.InspectRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(b.InspectRoi, stroke, $"{b.Name} B{statusSuffix}"));
                }
            }
    
            void AddSurfaceCompareRoi(string surfaceCompareName)
            {
                var sc = config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, surfaceCompareName, StringComparison.OrdinalIgnoreCase));
                if (sc is null)
                {
                    return;
                }
    
                if (!showRois)
                {
                    return;
                }
    
                if (sc.InspectRoi.Width > 0 && sc.InspectRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(sc.InspectRoi, Brushes.DeepSkyBlue, $"{sc.Name} SC"));
                }
    
                if (sc.TemplateRoi.Width > 0 && sc.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(sc.TemplateRoi, Brushes.DeepSkyBlue, $"{sc.Name} SCT"));
                }
    
                if (sc.Rois is not null && sc.Rois.Count > 0)
                {
                    for (var i = 0; i < sc.Rois.Count; i++)
                    {
                        var rr = sc.Rois[i];
                        if (rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                        {
                            continue;
                        }
    
                        if (rr.Mode == BlobRoiMode.Exclude)
                        {
                            dst.Add(CreateRotatedRoi(rr.Roi, Brushes.Red, $"{sc.Name} SCX{i + 1}"));
                        }
                        else
                        {
                            dst.Add(CreateRotatedRoi(rr.Roi, Brushes.DeepSkyBlue, $"{sc.Name} SC{i + 1}"));
                        }
                    }
                }
            }

            void AddContourCompareRoi(string contourCompareName)
            {
                var cc = config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, contourCompareName, StringComparison.OrdinalIgnoreCase));
                if (cc is null || !showRois) return;

                if (cc.InspectRoi.Width > 0 && cc.InspectRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(cc.InspectRoi, Brushes.MediumSpringGreen, $"{cc.Name} CC"));
                }

                if (cc.TemplateRoi.Width > 0 && cc.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(cc.TemplateRoi, Brushes.MediumSpringGreen, $"{cc.Name} CCT"));
                }
            }

            void AddObjectCountingRoi(string ocName)
            {
                var oc = config.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, ocName, StringComparison.OrdinalIgnoreCase));
                if (oc is null || !showRois) return;

                var r = ActiveOverlayRun?.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, oc.Name, StringComparison.OrdinalIgnoreCase));
                var stroke = r is not null ? (r.Pass ? Brushes.LimeGreen : Brushes.Crimson) : Brushes.DeepSkyBlue;
                var statusSuffix = r is not null ? $" [{r.Count}/{oc.NominalCount} {(r.Pass ? "OK" : "NG")}]" : string.Empty;

                if (oc.SearchRoi.Width > 0 && oc.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(oc.SearchRoi, stroke, $"{oc.Name} OC{statusSuffix}"));
                }

                if (oc.TemplateRoi.Width > 0 && oc.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(oc.TemplateRoi, Brushes.Gold, $"{oc.Name} OCT"));
                }
            }

            if (string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                var preDef = _config.PreprocessNodes.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (preDef is not null && preDef.Rois is not null && showRois)
                {
                    var overlayRun = ActiveOverlayRun;
                    bool hasOriginPose = overlayRun is not null && _config.Origin is not null && overlayRun.Origin is not null
                        && (overlayRun.Origin.MatchRect.Width > 0 || overlayRun.Origin.Position.X != 0 || overlayRun.Origin.Position.Y != 0);

                    var originTeach = new OpenCvSharp.Point2d(0, 0);
                    var originFound = new OpenCvSharp.Point2d(0, 0);
                    double angleDeg = 0.0;

                    if (hasOriginPose && _config.Origin is not null && overlayRun?.Origin is not null)
                    {
                        originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                        if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
                        {
                            originTeach = new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
                        }
                        else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
                        {
                            originTeach = new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                        }

                        var mr = overlayRun.Origin.MatchRect;
                        originFound = (mr.Width > 0 && mr.Height > 0)
                            ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                            : new OpenCvSharp.Point2d(overlayRun.Origin.Position.X, overlayRun.Origin.Position.Y);
                        angleDeg = overlayRun.Origin.AngleDeg;
                    }

                    for (var i = 0; i < preDef.Rois.Count; i++)
                    {
                        var rr = preDef.Rois[i];
                        var stroke = rr.Mode == PreprocessRoiMode.Exclude ? PreprocessMaskGeometryBuilder.ExcludeStrokeBrush : Brushes.Lime;
                        var prefix = rr.Mode == PreprocessRoiMode.Exclude ? "PRX" : "PR";
                        bool applyPose = rr.FollowOrigin && hasOriginPose;

                        if (rr.Shape == PreprocessRoiShape.Circle)
                        {
                            var centerFound = applyPose
                                ? TransformPose(new OpenCvSharp.Point2d(rr.CircleCenterX, rr.CircleCenterY), originTeach, originFound, angleDeg)
                                : new OpenCvSharp.Point2d(rr.CircleCenterX, rr.CircleCenterY);

                            dst.Add(new OverlayCircleItem
                            {
                                CenterX = centerFound.X,
                                CenterY = centerFound.Y,
                                Radius = Math.Max(5, rr.CircleRadius),
                                Stroke = stroke,
                                StrokeThickness = 2.0,
                                Label = $"{preDef.Name} {prefix}C{i + 1}"
                            });
                        }
                        else if (rr.Shape == PreprocessRoiShape.Polygon)
                        {
                            if (rr.PolygonPoints != null && rr.PolygonPoints.Count >= 3)
                            {
                                // 1. Closed Polyline outline for the Polygon
                                var polyPoints = rr.PolygonPoints.Select(p =>
                                {
                                    var pf = applyPose
                                        ? TransformPose(new OpenCvSharp.Point2d(p.X, p.Y), originTeach, originFound, angleDeg)
                                        : new OpenCvSharp.Point2d(p.X, p.Y);
                                    return new System.Windows.Point(pf.X, pf.Y);
                                }).ToList();

                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = polyPoints,
                                    IsClosed = true,
                                    Stroke = stroke,
                                    StrokeThickness = 2.0,
                                    Label = $"{preDef.Name} {prefix}P{i + 1}"
                                });

                                // 2. Clean vertex point markers (Cyan Point Dots) for each corner
                                for (int vIdx = 0; vIdx < polyPoints.Count; vIdx++)
                                {
                                    var pt = polyPoints[vIdx];
                                    dst.Add(new OverlayPointItem
                                    {
                                        X = pt.X,
                                        Y = pt.Y,
                                        Radius = 5.0,
                                        Fill = Brushes.Cyan,
                                        Stroke = Brushes.Black,
                                        StrokeThickness = 1.0,
                                        Label = $"{preDef.Name} {prefix}P{i + 1}_V{vIdx + 1}"
                                    });
                                }
                            }
                        }
                        else
                        {
                            var rectRoi = new Roi
                            {
                                X = rr.X,
                                Y = rr.Y,
                                Width = Math.Max(10, rr.Width),
                                Height = Math.Max(10, rr.Height),
                                Angle = rr.Angle
                            };

                            if (applyPose)
                            {
                                dst.Add(CreateRotatedRoiWithPose(rectRoi, stroke, $"{preDef.Name} {prefix}{i + 1}"));
                            }
                            else
                            {
                                dst.Add(new OverlayRectItem
                                {
                                    X = rectRoi.X,
                                    Y = rectRoi.Y,
                                    Width = rectRoi.Width,
                                    Height = rectRoi.Height,
                                    Angle = rectRoi.Angle,
                                    Stroke = stroke,
                                    Label = $"{preDef.Name} {prefix}{i + 1}"
                                });
                            }
                        }
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois && _config.Origin.SearchRoi.Width > 0 && _config.Origin.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(_config.Origin.SearchRoi, Brushes.Lime, "Origin S"));
                }

                if (showRois && _config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(_config.Origin.TemplateRoi, Brushes.Gold, "Origin T"));
                }

                return;
            }

            if (string.Equals(node.Type, "Crop", StringComparison.OrdinalIgnoreCase))
            {
                var cropDef = _config.Crops?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cropDef is not null && showRois)
                {
                    if (cropDef.CropRoi == null || cropDef.CropRoi.Width <= 0 || cropDef.CropRoi.Height <= 0)
                    {
                        cropDef.CropRoi = new Roi { X = 50, Y = 50, Width = 150, Height = 150 };
                    }
                    dst.Add(CreateRotatedRoi(cropDef.CropRoi, Brushes.Orange, $"{cropDef.Name} Crop"));
                }
                return;
            }

            if (string.Equals(node.Type, "ColorDiff", StringComparison.OrdinalIgnoreCase))
            {
                var colorDiffDef = _config.ColorDiffs?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (colorDiffDef is not null && showRois)
                {
                    if (colorDiffDef.InspectRoi == null || colorDiffDef.InspectRoi.Width <= 0 || colorDiffDef.InspectRoi.Height <= 0)
                    {
                        colorDiffDef.InspectRoi = new Roi { X = 50, Y = 50, Width = 150, Height = 150 };
                    }
                    dst.Add(CreateRotatedRoiWithPose(colorDiffDef.InspectRoi, Brushes.DeepPink, $"{colorDiffDef.Name} Sample"));

                    if (!colorDiffDef.UseRefColor && colorDiffDef.RefRoi != null)
                    {
                        if (colorDiffDef.RefRoi.Width <= 0 || colorDiffDef.RefRoi.Height <= 0)
                        {
                            colorDiffDef.RefRoi = new Roi { X = 50, Y = 50, Width = 150, Height = 150 };
                        }
                        dst.Add(CreateRotatedRoiWithPose(colorDiffDef.RefRoi, Brushes.MediumOrchid, $"{colorDiffDef.Name} Ref"));
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "Point", StringComparison.OrdinalIgnoreCase))
            {
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (p is null)
                {
                    return;
                }

                if (showRois)
                    AddPointRoi(p.Name);
                return;
            }

            if (string.Equals(node.Type, "Line", StringComparison.OrdinalIgnoreCase))
            {
                var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (l is null)
                {
                    return;
                }

                if (showRois)
                    AddLineRoi(l.Name);
                return;
            }

            if (string.Equals(node.Type, "Caliper", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }

                if (showRois && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    // 1. Khung Caliper ROI Thống Nhất Duy Nhất
                    dst.Add(CreateRotatedRoiWithPose(c.SearchRoi, Brushes.Gold, $"{c.Name} Cal"));

                    var stripCount = Math.Clamp(c.StripCount, 1, 100);

                    // Tự động đồng bộ StripLength theo kích thước cạnh quét của khung ROI
                    var scanLength = (c.Orientation == CaliperOrientation.Horizontal) ? c.SearchRoi.Width : c.SearchRoi.Height;
                    if (c.StripLength != scanLength && scanLength >= 3)
                    {
                        c.StripLength = scanLength;
                    }

                    var overlayRun = ActiveOverlayRun;
                    var hasOriginPose = overlayRun?.Origin is not null && overlayRun.Origin.Pass && (overlayRun.Origin.MatchRect.Width > 0 || overlayRun.Origin.Position.X != 0 || overlayRun.Origin.Position.Y != 0);
                    var originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                        ? new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0)
                        : new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                    if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
                    {
                        originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                    }

                    var mr = overlayRun?.Origin?.MatchRect ?? default;
                    var originFound = (mr.Width > 0 && mr.Height > 0)
                        ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                        : new OpenCvSharp.Point2d(overlayRun?.Origin?.Position.X ?? originTeach.X, overlayRun?.Origin?.Position.Y ?? originTeach.Y);
                    var angleDeg = hasOriginPose ? overlayRun!.Origin.AngleDeg : 0.0;

                    var centerTeach = new OpenCvSharp.Point2d(c.SearchRoi.X + c.SearchRoi.Width / 2.0, c.SearchRoi.Y + c.SearchRoi.Height / 2.0);
                    var centerFound = hasOriginPose ? TransformPose(centerTeach, originTeach, originFound, angleDeg) : centerTeach;
                    var totalAngle = angleDeg + c.SearchRoi.Angle;
                    var rad = totalAngle * Math.PI / 180.0;
                    var cos = Math.Cos(rad);
                    var sin = Math.Sin(rad);

                    void AddLocalLine(double lx1, double ly1, double lx2, double ly2, Brush stroke, double thickness)
                    {
                        var gx1 = centerFound.X + (lx1 * cos - ly1 * sin);
                        var gy1 = centerFound.Y + (lx1 * sin + ly1 * cos);
                        var gx2 = centerFound.X + (lx2 * cos - ly2 * sin);
                        var gy2 = centerFound.Y + (lx2 * sin + ly2 * cos);
                        dst.Add(new OverlayLineItem { X1 = gx1, Y1 = gy1, X2 = gx2, Y2 = gy2, Stroke = stroke, StrokeThickness = thickness });
                    }

                    // 2. Vẽ các vạch strips con vừa khít bên trong khung ROI duy nhất & Mũi tên hướng quét
                    if (c.Orientation == CaliperOrientation.Vertical)
                    {
                        for (var i = 0; i < stripCount; i++)
                        {
                            var xLocal = (i + 0.5) * c.SearchRoi.Width / stripCount - c.SearchRoi.Width / 2.0;
                            var y1Local = -c.SearchRoi.Height / 2.0;
                            var y2Local = c.SearchRoi.Height / 2.0;

                            var p1x = centerFound.X + (xLocal * cos - y1Local * sin);
                            var p1y = centerFound.Y + (xLocal * sin + y1Local * cos);
                            var p2x = centerFound.X + (xLocal * cos - y2Local * sin);
                            var p2y = centerFound.Y + (xLocal * sin + y2Local * cos);

                            dst.Add(new OverlayLineItem { X1 = p1x, Y1 = p1y, X2 = p2x, Y2 = p2y, Stroke = Brushes.Lime, StrokeThickness = 1.0 });
                        }

                        // Mũi tên chỉ hướng quét từ Trên xuống Dưới
                        var arrowHalf = Math.Min(18.0, c.SearchRoi.Height * 0.3);
                        if (arrowHalf > 4.0)
                        {
                            var aStartY = -arrowHalf;
                            var aEndY = arrowHalf;
                            var aTipX = 0.0;
                            var aTipY = aEndY;
                            var aLeftX = -4.0;
                            var aLeftY = aEndY - 5.0;
                            var aRightX = 4.0;
                            var aRightY = aEndY - 5.0;

                            AddLocalLine(0.0, aStartY, 0.0, aEndY, Brushes.Cyan, 2.0);
                            AddLocalLine(aTipX, aTipY, aLeftX, aLeftY, Brushes.Cyan, 2.0);
                            AddLocalLine(aTipX, aTipY, aRightX, aRightY, Brushes.Cyan, 2.0);
                        }
                    }
                    else
                    {
                        for (var i = 0; i < stripCount; i++)
                        {
                            var yLocal = (i + 0.5) * c.SearchRoi.Height / stripCount - c.SearchRoi.Height / 2.0;
                            var x1Local = -c.SearchRoi.Width / 2.0;
                            var x2Local = c.SearchRoi.Width / 2.0;

                            var p1x = centerFound.X + (x1Local * cos - yLocal * sin);
                            var p1y = centerFound.Y + (x1Local * sin + yLocal * cos);
                            var p2x = centerFound.X + (x2Local * cos - yLocal * sin);
                            var p2y = centerFound.Y + (x2Local * sin + yLocal * cos);

                            dst.Add(new OverlayLineItem { X1 = p1x, Y1 = p1y, X2 = p2x, Y2 = p2y, Stroke = Brushes.Lime, StrokeThickness = 1.0 });
                        }

                        // Mũi tên chỉ hướng quét từ Trái sang Phải
                        var arrowHalf = Math.Min(18.0, c.SearchRoi.Width * 0.3);
                        if (arrowHalf > 4.0)
                        {
                            var aStartX = -arrowHalf;
                            var aEndX = arrowHalf;
                            var aTipX = aEndX;
                            var aTipY = 0.0;
                            var aTopX = aEndX - 5.0;
                            var aTopY = -4.0;
                            var aBottomX = aEndX - 5.0;
                            var aBottomY = 4.0;

                            AddLocalLine(aStartX, 0.0, aEndX, 0.0, Brushes.Cyan, 2.0);
                            AddLocalLine(aTipX, aTipY, aTopX, aTopY, Brushes.Cyan, 2.0);
                            AddLocalLine(aTipX, aTipY, aBottomX, aBottomY, Brushes.Cyan, 2.0);
                        }
                    }
                }

                return;
            }

            if (string.Equals(node.Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase))
            {
                var l = _config.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (l is null)
                {
                    return;
                }

                if (showRois && l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(l.SearchRoi, Brushes.MediumPurple, $"{l.Name} LP"));
                }

                return;
            }

            if (string.Equals(node.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }

                if (showRois && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(c.SearchRoi, Brushes.Lime, $"{c.Name} C"));
                }

                return;
            }

            if (string.Equals(node.Type, "OCR", StringComparison.OrdinalIgnoreCase))
            {
                var ocr = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ocr is null) return;

                if (showRois && ocr.SearchRoi.Width > 0 && ocr.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(ocr.SearchRoi, Brushes.MediumSpringGreen, $"{ocr.Name} OCR"));
                }

                return;
            }

            if (string.Equals(node.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois)
                    AddBlobRoi(node.RefName);
                return;
            }

            if (string.Equals(node.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois)
                    AddSurfaceCompareRoi(node.RefName);
                return;
            }

            if (string.Equals(node.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois)
                    AddContourCompareRoi(node.RefName);
                return;
            }

            if (string.Equals(node.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(node.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois)
                    AddObjectCountingRoi(node.RefName);
                return;
            }

            if (string.Equals(node.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase))
            {
                var e = _config.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (e is not null)
                {
                    AddEpdSearchStripsOverlay(dst, e, showRois);
                }

                return;
            }

            if (string.Equals(node.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }

                if (showRois && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(c.SearchRoi, Brushes.MediumPurple, $"{c.Name} CIR"));
                    if (c.Algorithm == CircleFindAlgorithm.RadialCaliper)
                    {
                        var pose = GetRoiPose(c.SearchRoi);
                        var nominalR = Math.Min(c.SearchRoi.Width, c.SearchRoi.Height) / 2.0;
                        AddRadialCaliperStripsOverlay(dst, pose.Center, nominalR, c.StripCount, c.StripLength, c.StripWidth, c.MinAngleDeg, c.MaxAngleDeg, pose.AngleDeg, Brushes.DeepSkyBlue);
                    }
                }

                return;
            }

            if (string.Equals(node.Type, "Distance", StringComparison.OrdinalIgnoreCase))
            {
                var d = _config.Distances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (d is null)
                {
                    return;
                }

                if (showRois)
                {
                    AddDistanceAnchorRoi(d.PointA);
                    AddDistanceAnchorRoi(d.PointB);
                }

                return;
            }

            if (string.Equals(node.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = _config.LineToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                if (showRois)
                {
                    AddLineRoi(dd.LineA);
                    AddLineRoi(dd.LineB);
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "Angle", StringComparison.OrdinalIgnoreCase))
            {
                var ad = _config.Angles.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ad is null)
                {
                    return;
                }
    
                if (showRois)
                {
                    AddLineRoi(ad.LineA);
                    AddLineRoi(ad.LineB);
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = _config.PointToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                if (showRois)
                {
                    AddPointRoi(dd.Point);
                    AddLineRoi(dd.Line);
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "EdgePair", StringComparison.OrdinalIgnoreCase))
            {
                var ep = _config.EdgePairs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ep is null)
                {
                    return;
                }
    
                if (showRois)
                {
                    AddLineRoi(ep.RefA);
                    AddLineRoi(ep.RefB);
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = _config.SegmentLineDistances?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                if (showRois)
                {
                    AddLineRoi(dd.LineA);
                    AddLineRoi(dd.LineB);
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "DefectRoi", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois && _config.DefectConfig.InspectRoi.Width > 0 && _config.DefectConfig.InspectRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(_config.DefectConfig.InspectRoi, Brushes.Orange, "DefectROI"));
                }
                return;
            }

            if (string.Equals(node.Type, "CreatePoint", StringComparison.OrdinalIgnoreCase))
            {
                var cp = _config.CreatePoints?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cp is not null && showRois)
                {
                    var pts = GetCurrentPointsMap();
                    var res = GeometryCreationProcessor.EvaluateCreatePoint(cp, pts);
                    dst.Add(CreateRotatedRoi(new Roi { X = (int)res.X - 10, Y = (int)res.Y - 10, Width = 20, Height = 20 }, Brushes.LimeGreen, $"{cp.Name} Point ({res.X:F1}, {res.Y:F1})"));
                    AddCross(dst, res.X, res.Y, 20, Brushes.LimeGreen, 2.0);
                    AddCircle(dst, res.X, res.Y, 6, Brushes.LimeGreen, 1.5);
                }
                return;
            }

            if (string.Equals(node.Type, "CreateLine", StringComparison.OrdinalIgnoreCase))
            {
                var cl = _config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cl is not null && showRois)
                {
                    var pts = GetCurrentPointsMap();
                    var res = GeometryCreationProcessor.EvaluateCreateLine(cl, pts);
                    double minX = Math.Min(res.X1, res.X2);
                    double minY = Math.Min(res.Y1, res.Y2);
                    double w = Math.Max(10, Math.Abs(res.X2 - res.X1));
                    double h = Math.Max(10, Math.Abs(res.Y2 - res.Y1));
                    dst.Add(CreateRotatedRoi(new Roi { X = (int)minX, Y = (int)minY, Width = (int)w, Height = (int)h, Angle = res.Angle }, Brushes.LimeGreen, $"{cl.Name} Line"));
                    dst.Add(new OverlayLineItem { X1 = res.X1, Y1 = res.Y1, X2 = res.X2, Y2 = res.Y2, Stroke = Brushes.LimeGreen, StrokeThickness = 2.5, Label = $"{cl.Name} (L={res.Length:F1}px)" });
                    AddCross(dst, res.X1, res.Y1, 10, Brushes.LimeGreen, 1.5);
                    AddCross(dst, res.X2, res.Y2, 10, Brushes.LimeGreen, 1.5);
                }
                return;
            }

            if (string.Equals(node.Type, "CreateRect", StringComparison.OrdinalIgnoreCase))
            {
                var cr = _config.CreateRects?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cr is not null && showRois)
                {
                    var pts = GetCurrentPointsMap();
                    var res = GeometryCreationProcessor.EvaluateCreateRect(cr, pts);
                    dst.Add(CreateRotatedRoi(new Roi { X = (int)res.TopLeftX, Y = (int)res.TopLeftY, Width = (int)res.Width, Height = (int)res.Height, Angle = res.Angle }, Brushes.LimeGreen, $"{cr.Name} Rect"));
                    AddCross(dst, res.X, res.Y, 12, Brushes.LimeGreen, 1.5);
                }
                return;
            }

            if (string.Equals(node.Type, "CreateCircle", StringComparison.OrdinalIgnoreCase))
            {
                var cc = _config.CreateCircles?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cc is not null && showRois)
                {
                    var pts = GetCurrentPointsMap();
                    var res = GeometryCreationProcessor.EvaluateCreateCircle(cc, pts);
                    int r = (int)res.Radius;
                    dst.Add(CreateRotatedRoi(new Roi { X = (int)res.CenterX - r, Y = (int)res.CenterY - r, Width = r * 2, Height = r * 2 }, Brushes.LimeGreen, $"{cc.Name} Circle"));
                    AddCircle(dst, res.CenterX, res.CenterY, res.Radius, Brushes.LimeGreen, 2.5);
                    AddCross(dst, res.CenterX, res.CenterY, 15, Brushes.LimeGreen, 1.5);
                }
                return;
            }
        }
    }
}
