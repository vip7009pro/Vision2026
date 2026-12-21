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
        private void SyncAllAvailableReferenceNamesAndNotify()
        {
            if (SyncAvailablePointNames())
                OnPropertyChanged(nameof(AvailablePointNames));
            if (SyncAvailableDistanceRefNames())
                OnPropertyChanged(nameof(AvailableDistanceRefNames));
            if (SyncAvailableLineNames())
                OnPropertyChanged(nameof(AvailableLineNames));
        }
        private void SyncInputEdgeForPort(
            string expectedNodeType,
            string port,
            string? refName,
            Func<ToolGraphNodeViewModel, bool> sourcePredicate)
        {
            if (_syncingInputs)
                return;
            if (_config is null || SelectedNode is null)
                return;
            if (!string.Equals(SelectedNode.Type, expectedNodeType, StringComparison.OrdinalIgnoreCase))
                return;
            _syncingInputs = true;
            try
            {
                RemoveEdgesToSelectedNodePort(port);
                if (!string.IsNullOrWhiteSpace(refName))
                {
                    var from = Nodes.FirstOrDefault(n =>
                        string.Equals(n.RefName, refName, StringComparison.OrdinalIgnoreCase) && sourcePredicate(n));
                    if (from is not null)
                    {
                        from.EnsurePortsInitialized();
                        SelectedNode.EnsurePortsInitialized();
                        CreateEdge(from, SelectedNode, from.OutPorts.FirstOrDefault()?.Name ?? "Out", port);
                    }
                }
            }
            finally
            {
                _syncingInputs = false;
            }
        }
        private void SyncInputEdgeForDistancePort(string port, string? pointName) =>
            SyncInputEdgeForPort("Distance", port, pointName, n =>
                string.Equals(n.Type, "Point", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.Type, "Diameter", StringComparison.OrdinalIgnoreCase));
        private void SyncInputEdgeForLineLineDistancePort(string port, string? lineName) =>
            SyncInputEdgeForPort("LineLineDistance", port, lineName, n => IsLineSourceNodeType(n.Type));
        private void SyncInputEdgeForPointLineDistancePort(string port, string? refName) =>
            SyncInputEdgeForPort("PointLineDistance", port, refName, n =>
                (string.Equals(port, "P1", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(n.Type, "Point", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Type, "CreatePoint", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Type, "Origin", StringComparison.OrdinalIgnoreCase)))
                || (string.Equals(port, "L1", StringComparison.OrdinalIgnoreCase) && IsLineSourceNodeType(n.Type)));
        private void SyncInputEdgeForSegmentLineDistancePort(string port, string? lineName) =>
            SyncInputEdgeForPort("SegmentLineDistance", port, lineName, n =>
                IsLineSourceNodeType(n.Type) || string.Equals(n.Type, "EdgePair", StringComparison.OrdinalIgnoreCase));
        public ObservableCollection<SegmentLineDistanceMode> AvailableSegmentLineDistanceModes { get; } = new ObservableCollection<SegmentLineDistanceMode>((SegmentLineDistanceMode[])Enum.GetValues(typeof(SegmentLineDistanceMode)));
        public ObservableCollection<SegmentLineExtensionMode> AvailableSegmentLineExtensionModes { get; } = new ObservableCollection<SegmentLineExtensionMode>((SegmentLineExtensionMode[])Enum.GetValues(typeof(SegmentLineExtensionMode)));
        public ObservableCollection<CaliperOrientation> AvailableCaliperOrientations { get; } = new ObservableCollection<CaliperOrientation>((CaliperOrientation[])Enum.GetValues(typeof(CaliperOrientation)));
        public ObservableCollection<IlluminationCorrectionPreset> AvailableIlluminationCorrectionPresets { get; } = new ObservableCollection<IlluminationCorrectionPreset>((IlluminationCorrectionPreset[])Enum.GetValues(typeof(IlluminationCorrectionPreset)));
        public ObservableCollection<EdgePolarity> AvailableEdgePolarities { get; } = new ObservableCollection<EdgePolarity>((EdgePolarity[])Enum.GetValues(typeof(EdgePolarity)));
        public ObservableCollection<EdgeSelection> AvailableEdgeSelections { get; } = new ObservableCollection<EdgeSelection>((EdgeSelection[])Enum.GetValues(typeof(EdgeSelection)));
        public ObservableCollection<CircleFindAlgorithm> AvailableCircleFindAlgorithms { get; } = new ObservableCollection<CircleFindAlgorithm>((CircleFindAlgorithm[])Enum.GetValues(typeof(CircleFindAlgorithm)));
    
        public ObservableCollection<string> AvailableCircleFinderNames
        {
            get
            {
                var list = new ObservableCollection<string>();
                if (_config is null)
                    return list;
                foreach (var c in _config.CircleFinders.Select(x => x.Name).Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    list.Add(c);
                }
    
                return list;
            }
        }
    
        private void SyncInputEdgeForDiameterPort(string port, string? circleName) =>
            SyncInputEdgeForPort("Diameter", port, circleName, n =>
                string.Equals(n.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase));
    

    }
}
