using System.Configuration;
using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Plc;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private IHost? _host;
    public IServiceProvider ServiceProvider => _host!.Services;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var culture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;

        ThreadPool.GetMinThreads(out int minWorkerThreads, out int minIoThreads);
        int targetMinWorkers = Math.Max(minWorkerThreads, Math.Max(Environment.ProcessorCount * 2, 32));
        ThreadPool.SetMinThreads(targetMinWorkers, Math.Max(minIoThreads, 16));

        // Đăng ký quản lý Z-order và trả focus toàn cục cho tất cả các cửa sổ con trong toàn bộ app
        EventManager.RegisterClassHandler(typeof(Window), Window.LoadedEvent, new RoutedEventHandler(OnSubWindowLoaded));

        // 1. Hiển thị ngay lập tức SplashScreenWindow chuyên nghiệp
        var splash = new Views.SplashScreenWindow();
        splash.Show();
        splash.SetProgress(15, "Đang khởi tạo các dịch vụ & bộ nhớ...");

        // Nhường quyền cho Dispatcher vẽ splash screen ngay tức khắc
        await System.Windows.Threading.Dispatcher.Yield();

        splash.SetProgress(35, "Đang nạp cấu hình hệ thống & dependency injection...");

        // Khởi tạo thư mục dữ liệu chuẩn & tự động migrate / seed cấu hình
        VisionInspectionApp.Models.AppStoragePaths.EnsureStorageStructureAndMigrate();

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(new ConfigStoreOptions { ConfigRootDirectory = "configs" });
                services.AddSingleton<IConfigService, JsonConfigService>();
                services.AddSingleton<IJobService, JobService>();

                services.AddSingleton<ImagePreprocessor>();
                services.AddSingleton<PatternMatcher>();
                services.AddSingleton<DistanceCalculator>();
                services.AddSingleton<LineDetector>();
                services.AddSingleton<IDefectDetector, DefectDetector>();

                // Database Framework
                services.AddSingleton<Application.DB.Services.IDbManagerService, Application.DB.Services.DbManagerService>();

                // Enterprise License Framework
                services.AddSingleton<VisionInspectionApp.Application.Licensing.ILicenseService, VisionInspectionApp.Application.Licensing.LicenseService>();
                services.AddTransient<ViewModels.Licensing.LicenseViewModel>();
                services.AddTransient<Views.Licensing.LicenseDialog>();

                services.AddSingleton<IInspectionService, InspectionService>();

                services.AddSingleton<UndoRedoManager>();
                services.AddSingleton<GlobalAppSettingsService>();
                services.AddSingleton<ThemeService>();
                services.AddSingleton<SharedImageContext>();
                services.AddSingleton<VisionInspectionApp.Application.Services.IRecentJobsService, VisionInspectionApp.Application.Services.RecentJobsService>();

                // Camera & Batch Processing Services
                services.AddSingleton<CameraService>();
                services.AddSingleton<BatchProcessingService>();
                services.AddSingleton<VisionInspectionApp.Application.Services.DiskSpaceGuardService>();
                services.AddSingleton<VisionInspectionApp.Application.Services.IInspectionLogService, VisionInspectionApp.Application.Services.InspectionLogService>();
                services.AddTransient<InspectionLogViewModel>();

                // PLC Framework
                services.AddSingleton<Application.PLC.Services.IPlcManagerService, Application.PLC.Services.PlcManagerService>();
                services.AddTransient<ViewModels.PLC.PlcManagerViewModel>();
                services.AddTransient<ViewModels.PLC.PlcMonitorViewModel>();
                services.AddTransient<ViewModels.PLC.PlcBrowserViewModel>();
                services.AddTransient<ViewModels.PLC.PlcOscilloscopeViewModel>();

                // Lighting Controller, Server & Pattern Service
                services.AddSingleton<LightingControllerService>(sp =>
                {
                    var settingsService = sp.GetRequiredService<GlobalAppSettingsService>();
                    var svc = new LightingControllerService
                    {
                        ControllerType = VisionInspectionApp.Models.LightingControllerProfile.ParseOrDefault(settingsService.Settings.Lighting.ControllerType)
                    };
                    return svc;
                });
                services.AddSingleton<LightingControlServer>(sp =>
                {
                    var hw = sp.GetRequiredService<LightingControllerService>();
                    return new LightingControlServer(hw);
                });
                services.AddSingleton<LightingPatternService>();

                // Legacy PLC (MX Component)
                services.AddSingleton<IPlcClient, MxComponentPlcClient>();
                services.AddSingleton<PlcOrchestratorService>();

                // OQC Framework
                services.AddSingleton<Application.OQC.IOqcScannerService, Application.OQC.OqcScannerService>();

                // Remote Server & Job Manager Framework
                services.AddSingleton<VisionInspectionApp.Application.Services.IRemoteServerService, VisionInspectionApp.Application.Services.RemoteServerService>();
                services.AddSingleton<JobManagerViewModel>();
                services.AddTransient<Views.OQC.JobManagerWindow>();

                // OTA Update Framework
                services.AddSingleton<VisionInspectionApp.Application.Services.IOtaUpdateService, VisionInspectionApp.Application.Services.OtaUpdateService>();
                services.AddSingleton<VisionInspectionApp.Application.Services.IOtaPublisherService, VisionInspectionApp.Application.Services.OtaPublisherService>();
                services.AddTransient<OtaUpdateViewModel>();
                services.AddTransient<Views.OTA.OtaUpdateDialog>();

                // .NET Runtime Environment & Prerequisite Service
                services.AddSingleton<VisionInspectionApp.Application.Services.IDotnetRuntimeService, VisionInspectionApp.Application.Services.DotnetRuntimeService>();
                services.AddTransient<Views.PLC.DotnetRuntimePromptDialog>();

                // PDF Document Rendering Service (Bản vẽ PDF 100%)
                services.AddSingleton<VisionInspectionApp.Application.Services.IPdfDocumentService, VisionInspectionApp.Application.Services.PdfDocumentService>();

                // System Configuration Backup & Restore Framework (Toàn bộ App, PLC, Database, OQC)
                services.AddSingleton<VisionInspectionApp.Application.Services.ISystemConfigBackupService, VisionInspectionApp.Application.Services.SystemConfigBackupService>();
                services.AddTransient<ViewModels.SystemConfigBackupViewModel>();
                services.AddTransient<Views.SystemConfigBackupWindow>();

                // AI Assistant & MCP Server Framework
                services.AddSingleton<VisionInspectionApp.Application.AiAssistant.AiSecretStore>();
                services.AddSingleton<VisionInspectionApp.Application.AiAssistant.AiChatSessionStore>();
                services.AddSingleton<VisionInspectionApp.Application.AiAssistant.AiLlmClientFactory>();
                services.AddSingleton<Services.AiAssistant.ToolEditorJobAutomationBridge>();
                services.AddSingleton<VisionInspectionApp.Application.AiAssistant.IJobAutomationBridge>(sp => sp.GetRequiredService<Services.AiAssistant.ToolEditorJobAutomationBridge>());
                services.AddSingleton<Services.AiAssistant.VisionAiBridgeServer>();
                services.AddSingleton<ViewModels.AiAssistant.AiAssistantViewModel>();


                services.AddSingleton<TeachViewModel>();
                services.AddSingleton<ToolEditorViewModel>();
                services.AddSingleton<CalibrationViewModel>();
                services.AddSingleton<ManualInspectionViewModel>();
                services.AddSingleton<InspectionViewModel>();
                services.AddSingleton<OqcScannerViewModel>();
                services.AddSingleton<CameraSettingsViewModel>();
                services.AddSingleton<MainWindowViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        splash.SetProgress(65, "Đang nạp theme & giao diện chính...");

        var themeService = _host.Services.GetRequiredService<ThemeService>();
        themeService.ApplyTheme();

        var mainWindow = _host.Services.GetRequiredService<MainWindow>();

        splash.SetProgress(85, "Đang kết nối camera & cảm biến...");

        var cameraService = _host.Services.GetRequiredService<CameraService>();
        _ = cameraService.StartSavedCameraAsync();

        // Kiểm tra điều kiện tiên quyết: .NET Desktop Runtime (x86) cho module PLC Bridge
        var dotnetService = _host.Services.GetRequiredService<VisionInspectionApp.Application.Services.IDotnetRuntimeService>();
        var settingsService = _host.Services.GetRequiredService<GlobalAppSettingsService>();
        if (settingsService.Settings.Performance?.OpenCvNumThreads > 0)
        {
            try
            {
                OpenCvSharp.Cv2.SetNumThreads(Math.Clamp(settingsService.Settings.Performance.OpenCvNumThreads, 1, Math.Max(1, Environment.ProcessorCount)));
            }
            catch { }
        }
        if (!dotnetService.IsX86RuntimeInstalled() && !settingsService.Settings.Plc.SuppressDotnetX86Prompt)
        {
            splash.SetProgress(82, "Phát hiện máy tính chưa có .NET Desktop Runtime (x86)...");
            var promptDlg = new Views.PLC.DotnetRuntimePromptDialog(dotnetService, settingsService);
            promptDlg.ShowDialog();
        }

        var plcManager = _host.Services.GetRequiredService<Application.PLC.Services.IPlcManagerService>();
        _ = plcManager.AutoConnectStartupAsync();

        splash.SetProgress(90, "Đang xác thực bản quyền máy trạm...");
        var licenseService = _host.Services.GetRequiredService<VisionInspectionApp.Application.Licensing.ILicenseService>();
        var licResult = await licenseService.ValidateLicenseAsync();
        if (!licResult.IsValid)
        {
            splash.SetProgress(95, "Phần mềm chưa kích hoạt bản quyền...");
            var licDialog = _host.Services.GetRequiredService<Views.Licensing.LicenseDialog>();
            licDialog.ShowDialog();

            licResult = await licenseService.ValidateLicenseAsync();
            if (!licResult.IsValid)
            {
                // Nếu người dùng đóng hộp thoại mà chưa được kích hoạt bản quyền, thoát ứng dụng an toàn!
                splash.Close();
                Shutdown();
                return;
            }
        }

        splash.SetProgress(100, "Hoàn tất! Đang mở ứng dụng...");

        // Gán tường minh MainWindow cho Application để tránh lỗi Owner tham chiếu nhầm Splash Screen
        MainWindow = mainWindow;
        mainWindow.Show();

        // Kết nối AI Assistant & khởi động MCP Bridge Server (loopback only) nếu AutoStart bật
        InitializeAiAssistantAndMcpBridge();

        // Đóng Splash Screen với animation mờ dần mượt mà
        _ = splash.FadeOutAndCloseAsync();

        // Auto-start Lighting Server LAN & Auto-connect Lighting Controller
        _ = Task.Run(async () =>
        {
            var settingsService = _host.Services.GetRequiredService<GlobalAppSettingsService>();
            MatExtensions.UseOriginalQualityPreview = settingsService.Settings.UseOriginalQualityPreview;
            var lightingServer = _host.Services.GetRequiredService<LightingControlServer>();
            var lightingService = _host.Services.GetRequiredService<LightingControllerService>();
            var lightingPatternService = _host.Services.GetRequiredService<LightingPatternService>();

            // 1. Tự động khởi động Lighting Control Server trên cổng mạng LAN ngay lập tức (không phụ thuộc vào cổng COM)
            try
            {
                var serverConfig = settingsService.Settings.LightingServer;
                if (serverConfig.AutoStartServer)
                {
                    int serverPort = serverConfig.Port > 0 ? serverConfig.Port : 5050;
                    if (!lightingServer.IsRunning)
                    {
                        await lightingServer.StartServerAsync(serverPort).ConfigureAwait(false);
                    }

                    var srvMsg = $"🖥️ [Lighting Server] Đang lắng nghe trên cổng {serverPort} (LAN).";
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            var mainVm = _host.Services.GetService<MainWindowViewModel>();
                            mainVm?.SetGlobalStatus(srvMsg, "Success");
                        }
                        catch { }
                    });
                }
            }
            catch (Exception srvEx)
            {
                System.Diagnostics.Debug.WriteLine($"[LightingServer AutoStart Error]: {srvEx.Message}");
            }

            // 2. Kết nối phần cứng điều khiển đèn (COM / Ethernet) và thiết lập độ sáng khởi động
            try
            {
                var lightingSettings = settingsService.Settings.Lighting;
                lightingService.ControllerType = VisionInspectionApp.Models.LightingControllerProfile.ParseOrDefault(lightingSettings.ControllerType);
                if (lightingSettings.AutoConnect)
                {
                    if (lightingSettings.InterfaceType == (int)VisionInspectionApp.Models.LightingInterfaceType.SerialCom)
                    {
                        string? le = lightingSettings.LineEnding switch
                        {
                            1 => "\r\n",
                            2 => "\r",
                            3 => "\n",
                            _ => null
                        };
                        await lightingService.ConnectSerialAsync(
                            lightingSettings.ComPort,
                            lightingSettings.BaudRate,
                            (System.IO.Ports.Parity)lightingSettings.Parity,
                            lightingSettings.DataBits,
                            (System.IO.Ports.StopBits)lightingSettings.StopBits,
                            readTimeoutMs: 3000,
                            writeTimeoutMs: 3000,
                            lineEnding: le,
                            dtrEnable: lightingSettings.DtrEnable,
                            rtsEnable: lightingSettings.RtsEnable,
                            autoReadState: lightingSettings.AutoReadOnConnect);
                    }
                    else
                    {
                        await lightingService.ConnectAsync(
                            lightingSettings.ControllerIp,
                            lightingSettings.Port,
                            (VisionInspectionApp.Models.LightingNetworkMode)lightingSettings.NetworkMode);
                    }

                    if (lightingService.IsConnected)
                    {
                        // a. Chạy kịch bản hiệu ứng nháy đèn khi bật app (Startup Blink Pattern) nếu được bật
                        if (lightingSettings.EnableStartupPattern)
                        {
                            try
                            {
                                await lightingPatternService.PlayStartupPatternAsync(
                                    lightingSettings.EnableStartupPattern,
                                    lightingSettings.StartupPatternId,
                                    lightingSettings.Patterns,
                                    lightingSettings.ChannelCount).ConfigureAwait(false);
                            }
                            catch (Exception patEx)
                            {
                                System.Diagnostics.Debug.WriteLine($"[StartupPattern Error]: {patEx.Message}");
                            }
                        }

                        // b. Tự động bật đèn ở các channel và mức sáng đã cài đặt khi app khởi động
                        if (lightingSettings.EnableStartupLighting)
                        {
                            var channels = lightingSettings.StartupChannels != null && lightingSettings.StartupChannels.Count > 0
                                ? lightingSettings.StartupChannels
                                : VisionInspectionApp.Models.LightingStartupChannelSettings.CreateDefaults(lightingSettings.ChannelCount);

                            int chCount = lightingSettings.ChannelCount == 8 ? 8 : 4;
                            await lightingService.ApplyStartupChannelsAsync(channels, chCount).ConfigureAwait(false);
                        }
                    }

                    if (lightingService.IsConnected)
                    {
                        var target = lightingSettings.InterfaceType == (int)VisionInspectionApp.Models.LightingInterfaceType.SerialCom
                            ? lightingSettings.ComPort
                            : $"{lightingSettings.ControllerIp}:{lightingSettings.Port}";
                        var successMsg = $"💡 [Đèn Chiếu Sáng] Đã kết nối ({target}) & thiết lập độ sáng khởi động thành công.";
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                        {
                            try
                            {
                                var mainVm = _host.Services.GetService<MainWindowViewModel>();
                                mainVm?.SetGlobalStatus(successMsg, "Success");
                            }
                            catch { }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                // Bắt toàn bộ lỗi timeout / không kết nối được để hiển thị thông báo ở status bar và không để văng app
                var warnMsg = $"⚠️ [Đèn Chiếu Sáng] {ex.Message}";
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var mainVm = _host.Services.GetService<MainWindowViewModel>();
                        mainVm?.SetGlobalStatus(warnMsg, "Warning");

                        var toolEditorVm = _host.Services.GetService<ToolEditorViewModel>();
                        if (toolEditorVm != null)
                        {
                            toolEditorVm.StatusBarText = warnMsg;
                        }
                    }
                    catch { }
                });
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Must shut down COM / background work synchronously: async void OnExit returns before await,
        // which previously left the MX Component STA thread and host running (zombie process).
        try
        {
            if (_host is not null)
            {
                ShutdownGracefullyAsync().GetAwaiter().GetResult();
            }
        }
        catch
        {
            // ignore — process is exiting
        }

        base.OnExit(e);

        // Terminate residual background threads / unmanaged COM hosts so process never lingers in Task Manager
        Environment.Exit(0);
    }

    private async Task ShutdownGracefullyAsync()
    {
        var host = _host;
        if (host is null)
        {
            return;
        }

        var services = host.Services;

        try
        {
            if (services.GetService<PlcOrchestratorService>() is { } orchestrator)
            {
                await orchestrator.DisposeAsync().ConfigureAwait(false);
            }

            if (services.GetService<VisionInspectionApp.Application.PLC.Services.IPlcManagerService>() is { } plcManager)
            {
                plcManager.Dispose();
            }

            if (services.GetService<Services.AiAssistant.VisionAiBridgeServer>() is { } aiBridgeServer)
            {
                try { aiBridgeServer.Dispose(); } catch { }
            }

            if (services.GetService<LightingControlServer>() is { } lightingServer)
            {
                try
                {
                    await lightingServer.StopServerAsync().ConfigureAwait(false);
                    lightingServer.Dispose();
                }
                catch { }
            }

            if (services.GetService<OqcScannerViewModel>() is { } oqcVm)
            {
                try
                {
                    if (services.GetService<Application.OQC.IOqcScannerService>() is { } oqcService)
                    {
                        oqcService.Config.AutoRunJob = oqcVm.AutoRunJob;
                        oqcService.Config.UseExternalScanner = oqcVm.UseExternalScanner;
                        oqcService.Config.SteelPunchMode = oqcVm.SteelPunchMode;
                        oqcService.SaveConfig(oqcService.Config);
                    }
                }
                catch { }
            }

            if (services.GetService<LightingControllerService>() is { } lightingService)
            {
                try
                {
                    var settingsService = services.GetService<GlobalAppSettingsService>();
                    var patternService = services.GetService<LightingPatternService>();
                    var lSettings = settingsService?.Settings?.Lighting;

                    if (lSettings != null && lightingService.IsConnected)
                    {
                        // 1. Chạy kịch bản nháy đèn khi tắt app (Shutdown Blink Pattern) nếu được bật
                        if (lSettings.EnableShutdownPattern && patternService != null)
                        {
                            try
                            {
                                await patternService.PlayShutdownPatternAsync(
                                    lSettings.EnableShutdownPattern,
                                    lSettings.ShutdownPatternId,
                                    lSettings.Patterns,
                                    lSettings.ChannelCount).ConfigureAwait(false);
                            }
                            catch { }
                        }

                        // 2. Tự động tắt toàn bộ các kênh đèn khi đóng app
                        if (lSettings.AutoTurnOffOnExit)
                        {
                            await lightingService.TurnOffAllChannelsAsync(lSettings.ChannelCount).ConfigureAwait(false);
                            await Task.Delay(100).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                    // ignore shutdown error
                }
                lightingService.Dispose();
            }

            if (services.GetService<CameraService>() is { } camera)
            {
                await camera.StopCameraAsync().ConfigureAwait(false);
                camera.Dispose();
            }

            try
            {
                await VisionInspectionApp.Application.Services.AsyncImageSaver.Instance.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            await host.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }

        try
        {
            host.Dispose();
        }
        catch
        {
            // ignore
        }

        _host = null;
    }

    #region Global Sub-Window Z-Order & Focus Management

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 8)
            return SetWindowLongPtr64(hWnd, nIndex, dwNewLong);
        return new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }

    private Views.AiAssistant.AiAssistantWindow? _aiAssistantPopOutWindow;

    private void InitializeAiAssistantAndMcpBridge()
    {
        if (_host == null) return;
        try
        {
            var toolEditorVm = _host.Services.GetRequiredService<ToolEditorViewModel>();
            var assistantVm = _host.Services.GetRequiredService<ViewModels.AiAssistant.AiAssistantViewModel>();
            var settingsService = _host.Services.GetRequiredService<GlobalAppSettingsService>();
            var secretStore = _host.Services.GetRequiredService<VisionInspectionApp.Application.AiAssistant.AiSecretStore>();
            var bridgeServer = _host.Services.GetRequiredService<Services.AiAssistant.VisionAiBridgeServer>();

            toolEditorVm.AttachAiAssistant(assistantVm);

            assistantVm.RequestCloseDrawer += () => toolEditorVm.IsAiAssistantOpen = false;
            assistantVm.RequestToggleDrawerWidth += () => toolEditorVm.ToggleAiAssistantDrawerWidth();
            assistantVm.RequestPopOut += () => toolEditorVm.OpenAiAssistantPopOutCommand?.Execute(null);
            ToolEditorViewModel.RequestOpenAiAssistantWindow += vm =>
            {
                if (_aiAssistantPopOutWindow != null && _aiAssistantPopOutWindow.IsLoaded)
                {
                    _aiAssistantPopOutWindow.Activate();
                    return;
                }
                _aiAssistantPopOutWindow = new Views.AiAssistant.AiAssistantWindow(vm)
                {
                    Owner = MainWindow
                };
                _aiAssistantPopOutWindow.Closed += (_, _) => _aiAssistantPopOutWindow = null;
                _aiAssistantPopOutWindow.Show();
            };

            var mcpCfg = settingsService.Settings.AiAssistant.Mcp;
            mcpCfg.Sanitize();
            if (mcpCfg.AutoStart)
            {
                var token = secretStore.GetSecret(VisionInspectionApp.Application.AiAssistant.AiSecretStore.McpAuthTokenKey);
                bridgeServer.Start(mcpCfg.Port, mcpCfg.RequireAuthToken, token);
                assistantVm.LoadFromSettings();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AI Assistant/MCP Init Error]: {ex.Message}");
        }
    }

    private const int GWL_HWNDPARENT = -8;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private void OnSubWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window win) return;
        if (win == MainWindow || win is Views.SplashScreenWindow) return;

        // Nếu window con chưa có Owner và MainWindow đã hiển thị, thiết lập HWND Parent Win32
        // để Windows OS liên kết Z-order và không đưa ứng dụng ngoài lên trước khi đóng cửa sổ con này
        if (win.Owner == null && MainWindow != null && MainWindow.IsLoaded)
        {
            try
            {
                var childHwnd = new WindowInteropHelper(win).Handle;
                var mainHwnd = new WindowInteropHelper(MainWindow).Handle;
                if (childHwnd != IntPtr.Zero && mainHwnd != IntPtr.Zero)
                {
                    SetWindowLongPtr(childHwnd, GWL_HWNDPARENT, mainHwnd);
                }
            }
            catch
            {
                // ignore
            }
        }

        win.Closed -= OnSubWindowClosed;
        win.Closed += OnSubWindowClosed;
    }

    private void OnSubWindowClosed(object? sender, EventArgs e)
    {
        // Chạy bất đồng bộ qua Dispatcher để đảm bảo native HWND của cửa sổ vừa đóng đã bị destroy hoàn toàn
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
        {
            try
            {
                // 1. Kiểm tra xem còn cửa sổ con nào khác đang mở và hiển thị không
                var activeOtherSubWindow = Windows.OfType<Window>()
                    .Where(w => w.IsLoaded && w.Visibility == Visibility.Visible && !(w is Views.SplashScreenWindow) && w != MainWindow && w != sender)
                    .LastOrDefault();

                var target = activeOtherSubWindow ?? MainWindow;
                if (target != null)
                {
                    BringWindowToForeground(target);
                }
            }
            catch
            {
                // ignore
            }
        }));
    }

    public static void BringWindowToForeground(Window window)
    {
        if (window == null) return;
        try
        {
            bool isMaximized = window.WindowState == WindowState.Maximized;
            if (window is MainWindow && window.WindowState == WindowState.Minimized)
            {
                isMaximized = true;
            }

            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = isMaximized ? WindowState.Maximized : WindowState.Normal;
            }

            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                if (isMaximized)
                {
                    ShowWindow(hwnd, SW_SHOWMAXIMIZED);
                }
                else if (window.WindowState == WindowState.Minimized)
                {
                    ShowWindow(hwnd, SW_RESTORE);
                }
                else
                {
                    ShowWindow(hwnd, SW_SHOW);
                }
                SetForegroundWindow(hwnd);
            }

            window.Show();
            if (isMaximized && window.WindowState != WindowState.Maximized)
            {
                window.WindowState = WindowState.Maximized;
            }
            window.Activate();
            window.Focus();
        }
        catch
        {
            // ignore
        }
    }

    #endregion
}
