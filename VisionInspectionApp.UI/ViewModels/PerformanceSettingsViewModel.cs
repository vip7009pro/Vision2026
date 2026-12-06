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
            int workers = preview.ResolveEffectiveWorkerCount(ProcessorCount);
            int heavy = preview.ResolveEffectiveMaxConcurrentHeavyTools(ProcessorCount, workers, 2);
            int cv = preview.ResolveEffectiveOpenCvThreads(ProcessorCount, workers);
            string cvText = cv > 0 ? $"{cv} luồng/op" : "Mặc định OpenCV";
            return $"Hiệu lực khi Chạy liên tục: {workers} Worker song song × {heavy} Tool nặng/frame • OpenCV: {cvText}";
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
