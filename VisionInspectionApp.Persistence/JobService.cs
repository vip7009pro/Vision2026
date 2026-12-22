using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Persistence;

public sealed class JobService : IJobService
{
    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public VisionConfig LoadJob(string jobFilePath, out string tempWorkingDir)
    {
        if (string.IsNullOrWhiteSpace(jobFilePath) || !File.Exists(jobFilePath))
        {
            throw new FileNotFoundException($"Job file not found: {jobFilePath}");
        }

        tempWorkingDir = Path.Combine(Path.GetTempPath(), "Vision2026", "Jobs", Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempWorkingDir);
        
        ZipFile.ExtractToDirectory(jobFilePath, tempWorkingDir, overwriteFiles: true);

        var jsonFiles = Directory.GetFiles(tempWorkingDir, "*.json");
        if (jsonFiles.Length == 0)
        {
            throw new FileNotFoundException("No configuration JSON found in the job file.");
        }
        
        var json = File.ReadAllText(jsonFiles[0]);
        var config = JsonSerializer.Deserialize<VisionConfig>(json, CreateJsonOptions());
        if (config is null) throw new InvalidDataException("Failed to deserialize job configuration.");
        
        // BẮT BUỘC CHỈ RESOLVE VÀ GÁN ĐƯỜNG DẪN TEMPLATE TRONG NỘI BỘ tempWorkingDir ĐƯỢC GIẢI NÉN TỪ FILE .JOB
        ResolveAndBindJobTemplates(config, tempWorkingDir);

        VisionInspectionApp.Application.Services.ChessboardCalibrationService.EnsureCalibration(config);

        return config;
    }

    public void SaveJob(VisionConfig config, string tempWorkingDir, string jobFilePath)
    {
        if (string.IsNullOrWhiteSpace(tempWorkingDir) || !Directory.Exists(tempWorkingDir))
        {
            throw new DirectoryNotFoundException($"Temp directory not found: {tempWorkingDir}");
        }

        var templatesDir = Path.Combine(tempWorkingDir, "templates");
        Directory.CreateDirectory(templatesDir);

        // 1. Đảm bảo tất cả file ảnh template thực tế được lưu/copy vào tempWorkingDir/templates/
        EnsureTemplateFilesPresentInTemp(config, tempWorkingDir, templatesDir);

        // 2. Chuẩn bị bản sao config sạch để serialize ra JSON trong file .job:
        // TẤT CẢ các templateImageFile CHỈ LƯU TÊN FILE TƯƠNG ĐỐI (ví dụ "origin.png", "p1.png"),
        // TUYỆT ĐỐI KHÔNG BAO GIỜ GHI ĐƯỜNG DẪN TUYỆT ĐỐI CỦA MÁY VÀO FILE .JOB
        var configJson = SerializeConfigWithRelativeTemplatePaths(config);
        var jsonFilePath = Path.Combine(tempWorkingDir, "config.json");
        File.WriteAllText(jsonFilePath, configJson);

        if (File.Exists(jobFilePath))
        {
            File.Delete(jobFilePath);
        }

        var dirName = Path.GetDirectoryName(jobFilePath);
        if (!string.IsNullOrWhiteSpace(dirName))
        {
            Directory.CreateDirectory(dirName);
        }

        // 3. Tối ưu hóa dung lượng tệp .job (Decoupled Image Storage):
        // Loại bỏ triệt để các tệp ảnh lớn ở root của tempWorkingDir (đặc biệt là teach_image.png hoặc các file ảnh chụp 20-30MB)
        // Chỉ cho phép lưu config.json, thumbnail nén nhẹ teach_preview.jpg (nếu có) và thư mục con templates/
        try
        {
            var rootFiles = Directory.GetFiles(tempWorkingDir, "*.*", SearchOption.TopDirectoryOnly);
            foreach (var file in rootFiles)
            {
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, "config.json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "teach_preview.jpg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Xóa các file ảnh không phải thumbnail ở thư mục gốc để không bị nén vào .job
                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                if (ext is ".png" or ".bmp" or ".tif" or ".tiff" or ".jpg" or ".jpeg")
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }

        ZipFile.CreateFromDirectory(tempWorkingDir, jobFilePath, CompressionLevel.Fastest, includeBaseDirectory: false);
    }

    /// <summary>
    /// Tìm kiếm và gán đường dẫn file template CHỈ trong nội bộ thư mục giải nén của file Job.
    /// Không bao giờ tìm kiếm ra thư mục configs bên ngoài máy.
    /// </summary>
    public static void ResolveAndBindJobTemplates(VisionConfig config, string tempWorkingDir)
    {
        if (config is null || string.IsNullOrWhiteSpace(tempWorkingDir) || !Directory.Exists(tempWorkingDir))
            return;

        var templatesSubdir = Path.Combine(tempWorkingDir, "templates");

        string? FindFileInJob(string? currentPath, string fallbackFileName, string fallbackPattern)
        {
            // Trích xuất tên file sạch (bỏ mọi đường dẫn tuyệt đối cũ nếu có trong json)
            var cleanFileName = !string.IsNullOrWhiteSpace(currentPath) ? Path.GetFileName(currentPath) : fallbackFileName;

            // 1. Tìm trong tempWorkingDir/templates/{cleanFileName}
            if (!string.IsNullOrWhiteSpace(cleanFileName) && Directory.Exists(templatesSubdir))
            {
                var p1 = Path.Combine(templatesSubdir, cleanFileName);
                if (File.Exists(p1)) return Path.GetFullPath(p1);
            }

            // 2. Tìm trong tempWorkingDir/{cleanFileName} (gốc zip)
            if (!string.IsNullOrWhiteSpace(cleanFileName))
            {
                var p2 = Path.Combine(tempWorkingDir, cleanFileName);
                if (File.Exists(p2)) return Path.GetFullPath(p2);
            }

            // 3. Nếu cleanFileName khác fallbackFileName, thử tìm fallbackFileName
            if (!string.IsNullOrWhiteSpace(fallbackFileName))
            {
                if (Directory.Exists(templatesSubdir))
                {
                    var p3 = Path.Combine(templatesSubdir, fallbackFileName);
                    if (File.Exists(p3)) return Path.GetFullPath(p3);
                }
                var p4 = Path.Combine(tempWorkingDir, fallbackFileName);
                if (File.Exists(p4)) return Path.GetFullPath(p4);
            }

            // 4. Tìm kiếm theo wildcard pattern trong tempWorkingDir/templates
            if (!string.IsNullOrWhiteSpace(fallbackPattern) && Directory.Exists(templatesSubdir))
            {
                var matches = Directory.GetFiles(templatesSubdir, fallbackPattern);
                if (matches.Length > 0) return Path.GetFullPath(matches[0]);
            }

            // 5. Tìm kiếm theo wildcard pattern trong tempWorkingDir
            if (!string.IsNullOrWhiteSpace(fallbackPattern))
            {
                var matches = Directory.GetFiles(tempWorkingDir, fallbackPattern);
                if (matches.Length > 0) return Path.GetFullPath(matches[0]);
            }

            return null;
        }

        // Origin
        if (config.Origin != null)
        {
            var found = FindFileInJob(config.Origin.TemplateImageFile, "origin.png", "origin*.png");
            if (!string.IsNullOrWhiteSpace(found))
            {
                config.Origin.TemplateImageFile = found;
            }
        }

        // Branch Origins (Multi-Camera)
        if (config.Origins != null)
        {
            foreach (var bo in config.Origins)
            {
                if (bo == null) continue;
                var safe = MultiCameraPalette.SanitizeCameraFolderName(bo.Name).ToLowerInvariant();
                var fb = $"origin_{safe}.png";
                var found = FindFileInJob(bo.TemplateImageFile, fb, $"origin_{safe}*.png");
                if (!string.IsNullOrWhiteSpace(found))
                {
                    bo.TemplateImageFile = found;
                }
            }
        }

        // Points
        if (config.Points != null)
        {
            foreach (var p in config.Points)
            {
                if (p == null) continue;
                var fb = !string.IsNullOrWhiteSpace(p.Name) ? $"{p.Name.ToLowerInvariant()}.png" : "point.png";
                var pattern = !string.IsNullOrWhiteSpace(p.Name) ? $"{p.Name.ToLowerInvariant()}*.png" : "point*.png";
                var found = FindFileInJob(p.TemplateImageFile, fb, pattern);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    p.TemplateImageFile = found;
                }
            }
        }

        // SurfaceCompares
        if (config.SurfaceCompares != null)
        {
            foreach (var sc in config.SurfaceCompares)
            {
                if (sc == null) continue;
                var fb = !string.IsNullOrWhiteSpace(sc.Name) ? $"{sc.Name.ToLowerInvariant()}.png" : "surface.png";
                var pattern = !string.IsNullOrWhiteSpace(sc.Name) ? $"{sc.Name.ToLowerInvariant()}*.png" : "surface*.png";
                var found = FindFileInJob(sc.TemplateImageFile, fb, pattern);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    sc.TemplateImageFile = found;
                }
            }
        }

        // ContourCompares
        if (config.ContourCompares != null)
        {
            foreach (var cc in config.ContourCompares)
            {
                if (cc == null) continue;
                var fb = !string.IsNullOrWhiteSpace(cc.Name) ? $"{cc.Name.ToLowerInvariant()}.png" : "contour.png";
                var pattern = !string.IsNullOrWhiteSpace(cc.Name) ? $"{cc.Name.ToLowerInvariant()}*.png" : "contour*.png";
                var found = FindFileInJob(cc.TemplateImageFile, fb, pattern);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    cc.TemplateImageFile = found;
                }
            }
        }

        // ObjectCountings
        if (config.ObjectCountings != null)
        {
            foreach (var oc in config.ObjectCountings)
            {
                if (oc == null) continue;
                var fb = !string.IsNullOrWhiteSpace(oc.Name) ? $"{oc.Name.ToLowerInvariant()}_oc.png" : "object_counting.png";
                var pattern = !string.IsNullOrWhiteSpace(oc.Name) ? $"{oc.Name.ToLowerInvariant()}*.png" : "object_counting*.png";
                var found = FindFileInJob(oc.TemplateImageFile, fb, pattern);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    oc.TemplateImageFile = found;
                }
            }
        }
    }


    private static void EnsureTemplateFilesPresentInTemp(VisionConfig config, string tempWorkingDir, string templatesDir)
    {
        void CheckAndCopy(string? sourcePath, string targetFileName)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) return;
            var destPath = Path.Combine(templatesDir, targetFileName);
            // Nếu trong tempWorkingDir/templates/ ĐÃ CÓ file của Job rồi thì ưu tiên giữ nguyên
            if (File.Exists(destPath))
            {
                return;
            }

            if (File.Exists(sourcePath) && !string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Copy(sourcePath, destPath, overwrite: true);
                }
                catch { }
            }
        }

        if (config.Origin != null && !string.IsNullOrWhiteSpace(config.Origin.TemplateImageFile))
        {
            var fn = Path.GetFileName(config.Origin.TemplateImageFile);
            if (string.IsNullOrWhiteSpace(fn)) fn = "origin.png";
            CheckAndCopy(config.Origin.TemplateImageFile, fn);
        }

        if (config.Origins != null)
        {
            foreach (var bo in config.Origins)
            {
                if (bo == null || string.IsNullOrWhiteSpace(bo.TemplateImageFile)) continue;
                var fn = Path.GetFileName(bo.TemplateImageFile);
                if (string.IsNullOrWhiteSpace(fn))
                    fn = $"origin_{MultiCameraPalette.SanitizeCameraFolderName(bo.Name).ToLowerInvariant()}.png";
                CheckAndCopy(bo.TemplateImageFile, fn);
            }
        }

        if (config.Points != null)
        {
            foreach (var p in config.Points)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.TemplateImageFile)) continue;
                var fn = Path.GetFileName(p.TemplateImageFile);
                if (string.IsNullOrWhiteSpace(fn)) fn = $"{p.Name.ToLowerInvariant()}.png";
                CheckAndCopy(p.TemplateImageFile, fn);
            }
        }

        if (config.SurfaceCompares != null)
        {
            foreach (var sc in config.SurfaceCompares)
            {
                if (sc == null || string.IsNullOrWhiteSpace(sc.TemplateImageFile)) continue;
                var fn = Path.GetFileName(sc.TemplateImageFile);
                if (string.IsNullOrWhiteSpace(fn)) fn = $"{sc.Name.ToLowerInvariant()}.png";
                CheckAndCopy(sc.TemplateImageFile, fn);
            }
        }

        if (config.ContourCompares != null)
        {
            foreach (var cc in config.ContourCompares)
            {
                if (cc == null || string.IsNullOrWhiteSpace(cc.TemplateImageFile)) continue;
                var fn = Path.GetFileName(cc.TemplateImageFile);
                if (string.IsNullOrWhiteSpace(fn)) fn = $"{cc.Name.ToLowerInvariant()}.png";
                CheckAndCopy(cc.TemplateImageFile, fn);
            }
        }

        if (config.ObjectCountings != null)
        {
            foreach (var oc in config.ObjectCountings)
            {
                if (oc == null || string.IsNullOrWhiteSpace(oc.TemplateImageFile)) continue;
                var fn = Path.GetFileName(oc.TemplateImageFile);
                if (string.IsNullOrWhiteSpace(fn)) fn = $"{oc.Name.ToLowerInvariant()}_oc.png";
                CheckAndCopy(oc.TemplateImageFile, fn);
            }
        }
    }

    private static string SerializeConfigWithRelativeTemplatePaths(VisionConfig config)
    {
        // Lưu tạm đường dẫn runtime hiện tại
        var originPath = config.Origin?.TemplateImageFile;
        var branchOriginPaths = config.Origins?.Select(bo => bo?.TemplateImageFile).ToList();
        var pointPaths = config.Points?.Select(p => p.TemplateImageFile).ToList();
        var scPaths = config.SurfaceCompares?.Select(sc => sc.TemplateImageFile).ToList();
        var ccPaths = config.ContourCompares?.Select(cc => cc.TemplateImageFile).ToList();
        var ocPaths = config.ObjectCountings?.Select(oc => oc.TemplateImageFile).ToList();

        try
        {
            // Chuyển toàn bộ sang tên file tương đối sạch (ví dụ "origin.png", "point1.png")
            if (config.Origin != null && !string.IsNullOrWhiteSpace(config.Origin.TemplateImageFile))
            {
                config.Origin.TemplateImageFile = Path.GetFileName(config.Origin.TemplateImageFile);
            }

            if (config.Origins != null)
            {
                foreach (var bo in config.Origins)
                {
                    if (bo != null && !string.IsNullOrWhiteSpace(bo.TemplateImageFile))
                    {
                        bo.TemplateImageFile = Path.GetFileName(bo.TemplateImageFile);
                    }
                }
            }

            if (config.Points != null)
            {
                foreach (var p in config.Points)
                {
                    if (p != null && !string.IsNullOrWhiteSpace(p.TemplateImageFile))
                    {
                        p.TemplateImageFile = Path.GetFileName(p.TemplateImageFile);
                    }
                }
            }

            if (config.SurfaceCompares != null)
            {
                foreach (var sc in config.SurfaceCompares)
                {
                    if (sc != null && !string.IsNullOrWhiteSpace(sc.TemplateImageFile))
                    {
                        sc.TemplateImageFile = Path.GetFileName(sc.TemplateImageFile);
                    }
                }
            }

            if (config.ContourCompares != null)
            {
                foreach (var cc in config.ContourCompares)
                {
                    if (cc != null && !string.IsNullOrWhiteSpace(cc.TemplateImageFile))
                    {
                        cc.TemplateImageFile = Path.GetFileName(cc.TemplateImageFile);
                    }
                }
            }

            if (config.ObjectCountings != null)
            {
                foreach (var oc in config.ObjectCountings)
                {
                    if (oc != null && !string.IsNullOrWhiteSpace(oc.TemplateImageFile))
                    {
                        oc.TemplateImageFile = Path.GetFileName(oc.TemplateImageFile);
                    }
                }
            }

            return JsonSerializer.Serialize(config, CreateJsonOptions());
        }
        finally
        {
            // Khôi phục lại đường dẫn runtime để ứng dụng tiếp tục hoạt động mượt mà
            if (config.Origin != null) config.Origin.TemplateImageFile = originPath;
            if (config.Origins != null && branchOriginPaths != null)
            {
                for (int i = 0; i < config.Origins.Count && i < branchOriginPaths.Count; i++)
                {
                    if (config.Origins[i] != null) config.Origins[i].TemplateImageFile = branchOriginPaths[i] ?? string.Empty;
                }
            }
            if (config.Points != null && pointPaths != null)
            {
                for (int i = 0; i < config.Points.Count && i < pointPaths.Count; i++)
                {
                    config.Points[i].TemplateImageFile = pointPaths[i];
                }
            }
            if (config.SurfaceCompares != null && scPaths != null)
            {
                for (int i = 0; i < config.SurfaceCompares.Count && i < scPaths.Count; i++)
                {
                    config.SurfaceCompares[i].TemplateImageFile = scPaths[i];
                }
            }
            if (config.ContourCompares != null && ccPaths != null)
            {
                for (int i = 0; i < config.ContourCompares.Count && i < ccPaths.Count; i++)
                {
                    config.ContourCompares[i].TemplateImageFile = ccPaths[i];
                }
            }
            if (config.ObjectCountings != null && ocPaths != null)
            {
                for (int i = 0; i < config.ObjectCountings.Count && i < ocPaths.Count; i++)
                {
                    config.ObjectCountings[i].TemplateImageFile = ocPaths[i];
                }
            }
        }
    }
}

