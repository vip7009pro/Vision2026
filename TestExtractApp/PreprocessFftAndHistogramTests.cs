using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Views;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class PreprocessFftAndHistogramTests
{
    public static void RunAllTests()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("==========================================================");
        Console.WriteLine(" RUNNING SUITE: PREPROCESS FFT FILTER & BINARY HISTOGRAM");
        Console.WriteLine("==========================================================");
        Console.ResetColor();

        Test_01_Fft_LowPass_HighPass_BandPass_BandStop();
        Test_02_Fft_AutoNotch_PeriodicStripeRemoval();
        Test_03_BinaryThreshold_ZeroLow_And_PreThresholdHistogramAccuracy();
        Test_04_JsonSerialization_BackwardCompat_AutoTunerClone_And_Soak();
        Test_05_Wpf_TwoWaySync_HistogramVerticalLines_And_FftPanel();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("----------------------------------------------------------");
        Console.WriteLine(" ALL PREPROCESS FFT & HISTOGRAM TESTS PASSED (5/5)!");
        Console.WriteLine("----------------------------------------------------------\n");
        Console.ResetColor();
    }

    private static double ComputeStdDev(Mat gray)
    {
        Cv2.MeanStdDev(gray, out _, out var std);
        return std.Val0;
    }

    private static Mat CreateSineImage(int rows, int cols, double cyclesX, double cyclesY, double dc = 128.0, double amp = 60.0)
    {
        var m = new Mat(rows, cols, MatType.CV_8UC1);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                double phase = 2.0 * Math.PI * (cyclesX * x / cols + cyclesY * y / rows);
                byte val = (byte)Math.Clamp(Math.Round(dc + amp * Math.Sin(phase)), 0, 255);
                m.Set(y, x, val);
            }
        }
        return m;
    }

    private static void Test_01_Fft_LowPass_HighPass_BandPass_BandStop()
    {
        Console.Write("[Test 01] FFT LowPass / HighPass / BandPass / BandStop & Windows... ");
        var prep = new ImagePreprocessor();

        // Low-frequency wave (2 cycles) + high-frequency wave (24 cycles)
        using var lowFreq = CreateSineImage(128, 128, 2, 0, dc: 128, amp: 50);
        using var highFreq = CreateSineImage(128, 128, 24, 0, dc: 128, amp: 50);

        // LowPass: preserves lowFreq, suppresses highFreq across all 3 windows
        foreach (var win in Enum.GetValues<PreprocessFftWindowType>())
        {
            var lpSettings = new PreprocessSettings
            {
                UseFftFilter = true,
                FftFilterType = PreprocessFftFilterType.LowPass,
                FftWindowType = win,
                FftCutoffLow = 15.0,
                FftButterworthOrder = 3
            };
            using var lpLow = prep.Run(lowFreq, lpSettings);
            using var lpHigh = prep.Run(highFreq, lpSettings);
            double stdLow = ComputeStdDev(lpLow);
            double stdHigh = ComputeStdDev(lpHigh);
            Assert(stdLow > 20.0, $"LowPass ({win}) should keep low-freq signal, std={stdLow:F2}");
            Assert(stdHigh < stdLow * 0.35, $"LowPass ({win}) should suppress high-freq: high={stdHigh:F2}, low={stdLow:F2}");
        }

        // HighPass: suppresses lowFreq, keeps highFreq
        var hpSettings = new PreprocessSettings
        {
            UseFftFilter = true,
            FftFilterType = PreprocessFftFilterType.HighPass,
            FftWindowType = PreprocessFftWindowType.Gaussian,
            FftCutoffLow = 18.0
        };
        using (var hpLow = prep.Run(lowFreq, hpSettings))
        using (var hpHigh = prep.Run(highFreq, hpSettings))
        {
            double stdLow = ComputeStdDev(hpLow);
            double stdHigh = ComputeStdDev(hpHigh);
            Assert(stdHigh > stdLow * 2.0, $"HighPass should pass high-freq over low-freq: high={stdHigh:F2}, low={stdLow:F2}");
        }

        // BandPass centered around ~37.5% Nyquist (24 cycles in 128px => 2*24/128 = 0.375 = 37.5%)
        var bpSettings = new PreprocessSettings
        {
            UseFftFilter = true,
            FftFilterType = PreprocessFftFilterType.BandPass,
            FftWindowType = PreprocessFftWindowType.Butterworth,
            FftCutoffLow = 28.0,
            FftCutoffHigh = 48.0,
            FftButterworthOrder = 2,
            FftNormalizeOutput = true
        };
        using var midBand = CreateSineImage(128, 128, 24, 0, dc: 128, amp: 50);
        using (var bpMid = prep.Run(midBand, bpSettings))
        {
            Cv2.MinMaxLoc(bpMid, out double minV, out double maxV);
            Assert(minV <= 5 && maxV >= 250, $"FftNormalizeOutput should span 0..255, got {minV}..{maxV}");
        }

        // BandStop suppresses midBand (~37.5% Nyquist) while preserving lowFreq (~3.1% Nyquist)
        var bsSettings = new PreprocessSettings
        {
            UseFftFilter = true,
            FftFilterType = PreprocessFftFilterType.BandStop,
            FftWindowType = PreprocessFftWindowType.Ideal,
            FftCutoffLow = 28.0,
            FftCutoffHigh = 48.0
        };
        using (var bsLow = prep.Run(lowFreq, bsSettings))
        using (var bsMid = prep.Run(midBand, bsSettings))
        {
            Assert(ComputeStdDev(bsLow) > ComputeStdDev(bsMid) * 3.0,
                $"BandStop should attenuate 37.5% Nyquist wave: low={ComputeStdDev(bsLow):F2}, mid={ComputeStdDev(bsMid):F2}");
        }

        // Odd and tiny dimensions (73x91 and 2x2)
        using var oddImg = CreateSineImage(73, 91, 4, 3);
        using (var oddOut = prep.Run(oddImg, new PreprocessSettings { UseFftFilter = true, FftFilterType = PreprocessFftFilterType.LowPass, FftCutoffLow = 25.0 }))
        {
            Assert(oddOut.Rows == 73 && oddOut.Cols == 91 && oddOut.Channels() == 1, "Odd size output dimensions must match input");
        }

        using var tinyImg = new Mat(2, 2, MatType.CV_8UC1, new Scalar(120));
        using (var tinyOut = prep.Run(tinyImg, new PreprocessSettings { UseFftFilter = true, FftFilterType = PreprocessFftFilterType.BandPass }))
        {
            Assert(tinyOut.Rows == 2 && tinyOut.Cols == 2, "Tiny 2x2 image must not throw");
        }

        // Color BGR input automatically converts to grayscale when UseFftFilter is enabled
        using var bgrImg = new Mat(64, 64, MatType.CV_8UC3, new Scalar(40, 120, 200));
        using (var bgrOut = prep.Run(bgrImg, new PreprocessSettings { UseGray = false, UseFftFilter = true, FftFilterType = PreprocessFftFilterType.LowPass }))
        {
            Assert(bgrOut.Rows == 64 && bgrOut.Cols == 64 && bgrOut.Channels() == 1, "BGR input with FFT should output single-channel gray");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_02_Fft_AutoNotch_PeriodicStripeRemoval()
    {
        Console.Write("[Test 02] FFT AutoNotch Periodic Stripe Removal... ");
        var prep = new ImagePreprocessor();

        using var img = new Mat(128, 128, MatType.CV_8UC1);
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 128; x++)
            {
                double stripe = 45.0 * Math.Sin(2.0 * Math.PI * 16.0 * x / 128.0);
                img.Set(y, x, (byte)Math.Clamp(Math.Round(128.0 + stripe), 0, 255));
            }
        }
        // Local dark defect square
        Cv2.Rectangle(img, new OpenCvSharp.Rect(52, 52, 24, 24), new Scalar(30), -1);

        using var cleanBgPatch = new Mat(img, new OpenCvSharp.Rect(4, 4, 40, 40));
        double bgStdBefore = ComputeStdDev(cleanBgPatch);

        using var filtered = prep.Run(img, new PreprocessSettings
        {
            UseFftFilter = true,
            FftFilterType = PreprocessFftFilterType.AutoNotch,
            FftCutoffLow = 5.0,
            FftNotchStrength = 3.0
        });

        using var filteredBgPatch = new Mat(filtered, new OpenCvSharp.Rect(4, 4, 40, 40));
        double bgStdAfter = ComputeStdDev(filteredBgPatch);
        double bgMeanAfter = Cv2.Mean(filteredBgPatch).Val0;
        double defectMeanAfter = Cv2.Mean(new Mat(filtered, new OpenCvSharp.Rect(58, 58, 12, 12))).Val0;

        Assert(bgStdAfter < bgStdBefore * 0.45,
            $"AutoNotch must strongly reduce periodic stripe variance: before={bgStdBefore:F2}, after={bgStdAfter:F2}");
        Assert(bgMeanAfter - defectMeanAfter > 50.0,
            $"AutoNotch must preserve local defect contrast: bg={bgMeanAfter:F1}, defect={defectMeanAfter:F1}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_03_BinaryThreshold_ZeroLow_And_PreThresholdHistogramAccuracy()
    {
        Console.Write("[Test 03] Binary Threshold (Low=0, High=200) & Pre-Threshold Histogram... ");
        var prep = new ImagePreprocessor();

        // Image with 3 known gray bands: 100 pixels of 50, 100 pixels of 150, 100 pixels of 220
        using var src = new Mat(30, 10, MatType.CV_8UC1);
        using (var top = new Mat(src, new OpenCvSharp.Rect(0, 0, 10, 10))) top.SetTo(new Scalar(50));
        using (var mid = new Mat(src, new OpenCvSharp.Rect(0, 10, 10, 10))) mid.SetTo(new Scalar(150));
        using (var bot = new Mat(src, new OpenCvSharp.Rect(0, 20, 10, 10))) bot.SetTo(new Scalar(220));

        // 1. Edge case: ThresholdLow = 0, ThresholdHigh = 200 -> 50 and 150 become 255; 220 becomes 0
        using (var binZeroLow = prep.Run(src, new PreprocessSettings
        {
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Binary,
            ThresholdLow = 0,
            ThresholdHigh = 200,
            InvertBinary = false
        }))
        {
            Assert(binZeroLow.Get<byte>(5, 5) == 255, "Value 50 must be 255 for [0..200]");
            Assert(binZeroLow.Get<byte>(15, 5) == 255, "Value 150 must be 255 for [0..200]");
            Assert(binZeroLow.Get<byte>(25, 5) == 0, "Value 220 must be 0 for [0..200]");
        }

        // Inverted [0..200]
        using (var binInv = prep.Run(src, new PreprocessSettings
        {
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Binary,
            ThresholdLow = 0,
            ThresholdHigh = 200,
            InvertBinary = true
        }))
        {
            Assert(binInv.Get<byte>(5, 5) == 0, "Inverted: 50 must be 0");
            Assert(binInv.Get<byte>(25, 5) == 255, "Inverted: 220 must be 255");
        }

        // 2. RunWithPreThresholdHistogram must reflect grayscale BEFORE Threshold (not 0/255 output)
        using (var outBin = prep.RunWithPreThresholdHistogram(src, new PreprocessSettings
        {
            UseBrightnessContrast = true,
            ContrastAlpha = 1.0,
            BrightnessBeta = 10.0, // shifts 50->60, 150->160, 220->230
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Binary,
            ThresholdLow = 100,
            ThresholdHigh = 200
        }, out var hist))
        {
            Assert(hist.Length == 256, "Histogram must have 256 bins");
            Assert(hist[60] == 100 && hist[160] == 100 && hist[230] == 100,
                $"Expected pre-threshold peaks at 60/160/230 = 100, got {hist[60]}/{hist[160]}/{hist[230]}");
            Assert(hist[0] == 0 && hist[255] == 0, "Histogram must NOT come from post-binary 0/255 output");
            Assert(outBin.Get<byte>(5, 5) == 0 && outBin.Get<byte>(15, 5) == 255 && outBin.Get<byte>(25, 5) == 0,
                "Binary output must apply threshold to brightness-shifted values");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_04_JsonSerialization_BackwardCompat_AutoTunerClone_And_Soak()
    {
        Console.Write("[Test 04] JSON Round-Trip, Backward Compat, AutoTuner Clone & Soak... ");

        var def = new PreprocessSettings();
        Assert(!def.HasAnyActiveFilter(), "Default settings must have HasAnyActiveFilter == false");

        var fftOnly = new PreprocessSettings { UseFftFilter = true };
        Assert(fftOnly.HasAnyActiveFilter(), "UseFftFilter must make HasAnyActiveFilter == true");

        var custom = new PreprocessSettings
        {
            UseFftFilter = true,
            FftFilterType = PreprocessFftFilterType.BandPass,
            FftWindowType = PreprocessFftWindowType.Butterworth,
            FftCutoffLow = 12.5,
            FftCutoffHigh = 44.0,
            FftButterworthOrder = 4,
            FftNotchStrength = 5.5,
            FftNormalizeOutput = true
        };

        string json = JsonSerializer.Serialize(custom);
        var deser = JsonSerializer.Deserialize<PreprocessSettings>(json);
        Assert(deser != null, "Deserialized not null");
        Assert(deser!.UseFftFilter
               && deser.FftFilterType == PreprocessFftFilterType.BandPass
               && deser.FftWindowType == PreprocessFftWindowType.Butterworth
               && Math.Abs(deser.FftCutoffLow - 12.5) < 1e-6
               && Math.Abs(deser.FftCutoffHigh - 44.0) < 1e-6
               && deser.FftButterworthOrder == 4
               && Math.Abs(deser.FftNotchStrength - 5.5) < 1e-6
               && deser.FftNormalizeOutput, "All FFT fields must round-trip via JSON");

        var cloned = PreprocessAutoTuner.CloneSettings(custom);
        Assert(cloned.UseFftFilter
               && cloned.FftFilterType == PreprocessFftFilterType.BandPass
               && cloned.FftWindowType == PreprocessFftWindowType.Butterworth
               && Math.Abs(cloned.FftCutoffLow - 12.5) < 1e-6
               && Math.Abs(cloned.FftCutoffHigh - 44.0) < 1e-6
               && cloned.FftButterworthOrder == 4
               && Math.Abs(cloned.FftNotchStrength - 5.5) < 1e-6
               && cloned.FftNormalizeOutput, "CloneSettings must copy all FFT fields");

        string legacyJson = @"{ ""UseGray"": true, ""UseThreshold"": true, ""ThresholdLow"": 110 }";
        var legacy = JsonSerializer.Deserialize<PreprocessSettings>(legacyJson);
        Assert(legacy != null && !legacy.UseFftFilter && legacy.FftFilterType == PreprocessFftFilterType.LowPass,
            "Legacy JSON without FFT fields must keep safe defaults");

        // Soak loop (40 iterations) across FFT + histogram
        var prep = new ImagePreprocessor();
        using var soakSrc = CreateSineImage(160, 160, 10, 6);
        long memBefore = GC.GetTotalMemory(true);
        for (int i = 0; i < 40; i++)
        {
            using var dst = prep.RunWithPreThresholdHistogram(soakSrc, custom, out var hist);
            Assert(dst.Rows == 160 && dst.Cols == 160 && hist.Length == 256, $"Soak iter {i} valid");
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        long delta = GC.GetTotalMemory(true) - memBefore;
        Assert(delta < 5 * 1024 * 1024, $"FFT soak memory delta too high: {delta / 1024} KB");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_05_Wpf_TwoWaySync_HistogramVerticalLines_And_FftPanel()
    {
        Console.Write("[Test 05] WPF Two-Way Sync (Histogram Vertical Lines & FFT Panel)... ");

        string panelXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "PreprocessSettingsPanel.xaml");
        var doc = XDocument.Load(panelXamlPath);
        int bareSliders = doc.Descendants().Count(e => e.Name.LocalName == "Slider");
        Assert(bareSliders == 0, $"PreprocessSettingsPanel.xaml must have 0 bare <Slider>, found {bareSliders}");
        Assert(doc.Descendants().Any(e => e.Name.LocalName == "BinaryThresholdHistogramControl"),
            "PreprocessSettingsPanel.xaml must embed BinaryThresholdHistogramControl");
        Assert(doc.ToString().Contains("UseFftFilter", StringComparison.Ordinal),
            "PreprocessSettingsPanel.xaml must bind UseFftFilter");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var vm = new ToolEditorViewModel();
                vm.NewGraphCommand.Execute(null);

                var pre1 = new ToolGraphNodeViewModel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = "Preprocess",
                    RefName = "PRE1",
                    X = 100,
                    Y = 100
                };
                var pre2 = new ToolGraphNodeViewModel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = "Preprocess",
                    RefName = "PRE2",
                    X = 240,
                    Y = 100
                };
                vm.Nodes.Add(pre1);
                vm.Nodes.Add(pre2);
                vm.Config!.PreprocessNodes.Clear();
                vm.Config!.PreprocessNodes.Add(new PreprocessNodeDefinition
                {
                    Name = "PRE1",
                    Settings = new PreprocessSettings
                    {
                        UseThreshold = true,
                        ThresholdType = PreprocessThresholdType.Binary,
                        ThresholdLow = 80,
                        ThresholdHigh = 200
                    }
                });
                vm.Config!.PreprocessNodes.Add(new PreprocessNodeDefinition
                {
                    Name = "PRE2",
                    Settings = new PreprocessSettings
                    {
                        UseThreshold = true,
                        ThresholdType = PreprocessThresholdType.Otsu,
                        ThresholdLow = 40,
                        ThresholdHigh = 180,
                        UseFftFilter = true,
                        FftFilterType = PreprocessFftFilterType.AutoNotch
                    }
                });
                vm.SelectedNode = pre1;

                using var testMat = new Mat(20, 20, MatType.CV_8UC1, new Scalar(120));
                vm.UpdateBinaryThresholdHistogramFromMat(testMat);

                var histCtrl = new BinaryThresholdHistogramControl { Width = 271, Height = 118 };
                histCtrl.SetBinding(BinaryThresholdHistogramControl.HistogramBinsProperty, new Binding(nameof(ToolEditorViewModel.BinaryThresholdHistogramBins)));
                histCtrl.SetBinding(BinaryThresholdHistogramControl.ThresholdLowProperty, new Binding(nameof(ToolEditorViewModel.ThresholdLow)) { Mode = BindingMode.TwoWay });
                histCtrl.SetBinding(BinaryThresholdHistogramControl.ThresholdHighProperty, new Binding(nameof(ToolEditorViewModel.ThresholdHigh)) { Mode = BindingMode.TwoWay });
                histCtrl.SetBinding(BinaryThresholdHistogramControl.InvertBinaryProperty, new Binding(nameof(ToolEditorViewModel.InvertBinary)));

                var panel = new PreprocessSettingsPanel();
                var stack = new System.Windows.Controls.StackPanel();
                stack.Children.Add(histCtrl);
                stack.Children.Add(panel);

                var win = new System.Windows.Window
                {
                    DataContext = vm,
                    Content = stack,
                    Width = 420,
                    Height = 640,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                win.Show();
                try
                {
                    // A. Initial sync from VM -> Histogram control & vertical line X positions
                    var be = BindingOperations.GetBindingExpression(histCtrl, BinaryThresholdHistogramControl.ThresholdLowProperty);
                    Assert(histCtrl.ThresholdLow == 80 && histCtrl.ThresholdHigh == 200,
                        $"Initial histogram thresholds must be 80/200, got {histCtrl.ThresholdLow}/{histCtrl.ThresholdHigh} (vm={vm.ThresholdLow}/{vm.ThresholdHigh}, dcMatch={ReferenceEquals(histCtrl.DataContext, vm)}, status={be?.Status}, preCount={vm.Config!.PreprocessNodes.Count})");
                    double xLow80 = histCtrl.GetLowLineX(271);
                    double xHigh200 = histCtrl.GetHighLineX(271);
                    Assert(xLow80 < xHigh200, "Low vertical line X must be left of High vertical line X");

                    // B. Updating VM updates vertical lines symmetrically
                    vm.ThresholdLow = 128;
                    Assert(histCtrl.ThresholdLow == 128, $"Histogram ThresholdLow must sync to 128, got {histCtrl.ThresholdLow}");
                    double xLow128 = histCtrl.GetLowLineX(271);
                    Assert(xLow128 > xLow80, "Moving ThresholdLow up must move left vertical line right");

                    // C. Dragging Low line on histogram updates VM & summary
                    double targetX64 = histCtrl.ValueToX(64, 271);
                    histCtrl.ApplyDragFromX(targetX64, 271, dragLow: true);
                    Assert(vm.ThresholdLow == 64, $"Dragging Low line to 64 must update VM, got {vm.ThresholdLow}");
                    Assert(vm.BinaryThresholdHistogramSummaryText.Contains("L: 64", StringComparison.Ordinal),
                        $"Summary must reflect L: 64, got '{vm.BinaryThresholdHistogramSummaryText}'");

                    // D. Dragging Low past High keeps Low <= High invariant
                    double targetX230 = histCtrl.ValueToX(230, 271);
                    histCtrl.ApplyDragFromX(targetX230, 271, dragLow: true);
                    Assert(vm.ThresholdLow == 230 && vm.ThresholdHigh == 230,
                        $"Dragging Low past High must push High up: L={vm.ThresholdLow}, H={vm.ThresholdHigh}");

                    // E. Dragging High below Low keeps Low <= High invariant
                    double targetX50 = histCtrl.ValueToX(50, 271);
                    histCtrl.ApplyDragFromX(targetX50, 271, dragLow: false);
                    Assert(vm.ThresholdLow == 50 && vm.ThresholdHigh == 50,
                        $"Dragging High below Low must pull Low down: L={vm.ThresholdLow}, H={vm.ThresholdHigh}");

                    // F. Switching to PRE2 updates ThresholdType (Otsu) & FFT settings
                    vm.SelectedNode = pre2;
                    Assert(!vm.IsThresholdBinary && vm.UseFftFilter && vm.FftFilterType == PreprocessFftFilterType.AutoNotch,
                        "Switching to PRE2 must sync Otsu & AutoNotch state");
                    Assert(vm.IsFftNotchStrengthVisible && !vm.IsFftWindowTypeVisible,
                        "AutoNotch must show NotchStrength and hide WindowType");

                    // G. Reset command restores defaults
                    vm.ResetPreprocessSettingsCommand.Execute(null);
                    Assert(!vm.UseFftFilter && vm.FftFilterType == PreprocessFftFilterType.LowPass
                           && vm.ThresholdLow == 128 && vm.ThresholdHigh == 255,
                        "Reset must restore FFT and Threshold defaults");
                    Assert(histCtrl.ThresholdLow == 128 && histCtrl.ThresholdHigh == 255,
                        "Reset must sync histogram vertical lines back to 128/255");
                }
                finally
                {
                    win.Close();
                }
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
        {
            throw new Exception(staEx.Message, staEx);
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate repo file: {Path.Combine(relativeParts)}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception($"ASSERT FAILED: {message}");
        }
    }
}
