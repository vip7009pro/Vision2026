using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class PerformanceSettingsViewModel : ObservableObject
{
    private readonly GlobalAppSettingsService _settingsService;

    [ObservableProperty]
    private int _continuousWorkerCount;

    [ObservableProperty]
    private int _maxConcurrentHeavyTools;

    [ObservableProperty]
    private int _openCvNumThreads;

    [ObservableProperty]
    private bool _skipSurfaceCompareDebugImagesInContinuous;

    [ObservableProperty]
    private bool _enableStaticTemplateCache;

    public int ProcessorCount => Math.Max(1, Environment.ProcessorCount);
    public string MachineCpuInfoText => $"CPU hệ thống: {ProcessorCount} luồng logic (Server GC đang bật)";

    public string EffectiveSummaryText
    {
        get
        {
            var preview = BuildDraftSettings();
            int largeWorkers = preview.ResolveEffectiveWorkerCount(ProcessorCount);
            int largeHeavy = preview.ResolveEffectiveMaxConcurrentHeavyTools(ProcessorCount, largeWorkers, 2);
            int largeCv = preview.ResolveEffectiveOpenCvThreads(ProcessorCount, largeWorkers);
            string largeCvText = largeCv > 0 ? $"{largeCv} luồng/op" : "Mặc định OpenCV";

            int smallWorkers = preview.ResolveEffectiveWorkerCountForImage(ProcessorCount, 640, 480);
            int smallHeavy = preview.ResolveEffectiveMaxConcurrentHeavyTools(ProcessorCount, smallWorkers, 2);
            int smallCv = preview.ResolveEffectiveOpenCvThreads(ProcessorCount, smallWorkers);
            string smallCvText = smallCv > 0 ? $"{smallCv} luồng/op" : "Mặc định OpenCV";

            return $"Ảnh lớn (>4MP): {largeWorkers}W × {largeHeavy} tool (OpenCV: {largeCvText})\n" +
                   $"Ảnh nhỏ (<=2MP, vd 640×480): {smallWorkers}W × {smallHeavy} tool (OpenCV: {smallCvText})";
        }
    }

    public IRelayCommand ResetToAutoCommand { get; }
    public IRelayCommand SaveCommand { get; }
    public event Action? RequestClose;

    public PerformanceSettingsViewModel(GlobalAppSettingsService settingsService)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        var current = settingsService.Settings.Performance ?? new PerformanceSettings();
        current.Sanitize();

        _continuousWorkerCount = current.ContinuousWorkerCount;
        _maxConcurrentHeavyTools = current.MaxConcurrentHeavyTools;
        _openCvNumThreads = current.OpenCvNumThreads;
        _skipSurfaceCompareDebugImagesInContinuous = current.SkipSurfaceCompareDebugImagesInContinuous;
        _enableStaticTemplateCache = current.EnableStaticTemplateCache;

        ResetToAutoCommand = new RelayCommand(ResetToAuto);
        SaveCommand = new RelayCommand(Save);
    }

    partial void OnContinuousWorkerCountChanged(int value) => OnPropertyChanged(nameof(EffectiveSummaryText));
    partial void OnMaxConcurrentHeavyToolsChanged(int value) => OnPropertyChanged(nameof(EffectiveSummaryText));
    partial void OnOpenCvNumThreadsChanged(int value) => OnPropertyChanged(nameof(EffectiveSummaryText));

    private PerformanceSettings BuildDraftSettings()
    {
        var draft = new PerformanceSettings
        {
            ContinuousWorkerCount = ContinuousWorkerCount,
            MaxConcurrentHeavyTools = MaxConcurrentHeavyTools,
            OpenCvNumThreads = OpenCvNumThreads,
            SkipSurfaceCompareDebugImagesInContinuous = SkipSurfaceCompareDebugImagesInContinuous,
            EnableStaticTemplateCache = EnableStaticTemplateCache
        };
        draft.Sanitize();
        return draft;
    }

    private void ResetToAuto()
    {
        ContinuousWorkerCount = 0;
        MaxConcurrentHeavyTools = 0;
        OpenCvNumThreads = 0;
        SkipSurfaceCompareDebugImagesInContinuous = true;
        EnableStaticTemplateCache = true;
    }

    private void Save()
    {
        var draft = BuildDraftSettings();
        var settings = _settingsService.Settings;
        settings.Performance = draft;
        _settingsService.UpdateSettings(settings);

        try
        {
            int threads = draft.OpenCvNumThreads > 0
                ? Math.Clamp(draft.OpenCvNumThreads, 1, ProcessorCount)
                : ProcessorCount;
            Cv2.SetNumThreads(threads);
        }
        catch { }

        RequestClose?.Invoke();
    }
}
