using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.AiAssistant;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.AiAssistant;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class AiAssistantAndMcpTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("\n=========================================================");
        Console.WriteLine("🤖 RUNNING AI ASSISTANT & MCP SERVER TESTS (TASK 506)");
        Console.WriteLine("=========================================================");

        Test_01_ToolCatalog_And_VisionConfigPatchHelper_SchemaAndDeepMerge();
        Test_02_AiSecretStore_DpapiEncryptDecrypt_NoPlaintextOnDisk();
        Test_03_ImageFeatureAnalyzer_DetectsBlobsAndRendersGridBase64();
        Test_04_JobAutomationBridge_EndToEnd_BuildTeachRunAndSaveJob().GetAwaiter().GetResult();
        Test_05_AgentOrchestrator_MultiTurnToolLoop_WithMockLlm().GetAwaiter().GetResult();
        Test_06_LlmProviders_OpenAi_Gemini_Anthropic_RequestAndParsing().GetAwaiter().GetResult();
        Test_07_BridgeServer_And_StreamableHttpMcp_LiveLoopback().GetAwaiter().GetResult();
        Test_08_ExternalMcpServerExe_RealStdioSubprocess_EndToEnd().GetAwaiter().GetResult();
        Test_09_ToolEditorXaml_ContainsAiAssistantControls_NoLayoutRegression();
        Test_10_DeepSeek_And_ParallelToolCalls_ContiguousToolMessages_AndRollback().GetAwaiter().GetResult();
        Test_11_MarkdownFlowDocumentBuilder_RendersHeadingsTablesCodeListsAndInline();
        Test_12_ChatSessionStore_SaveLoadResumeDelete_AndViewModelRestore().GetAwaiter().GetResult();
        Test_13_ToolEditorView_SafeParent_HandlesFlowDocumentRunWithoutCrash();

        Console.WriteLine("✅ ALL AI ASSISTANT & MCP SERVER TESTS PASSED (13/13)!");
        Console.WriteLine("=========================================================\n");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception($"ASSERT FAILED: {msg}");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VisionInspectionApp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Không tìm thấy thư mục gốc Vision2026.");
    }

    private static int GetFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static string CreateSyntheticTestImage(string path)
    {
        using var mat = new Mat(600, 800, MatType.CV_8UC3, new Scalar(235, 235, 235));
        // Origin mark: distinctive L-shape / cross mark at (60, 60) -> (180, 180)
        Cv2.Rectangle(mat, new Rect(70, 70, 90, 26), Scalar.Black, -1);
        Cv2.Rectangle(mat, new Rect(70, 70, 26, 90), Scalar.Black, -1);
        Cv2.Circle(mat, new Point(150, 150), 14, new Scalar(40, 40, 40), -1);

        // 3 dark circular blobs inside inspect region (250..700, 150..450)
        Cv2.Circle(mat, new Point(340, 300), 32, Scalar.Black, -1);
        Cv2.Circle(mat, new Point(470, 300), 32, Scalar.Black, -1);
        Cv2.Circle(mat, new Point(600, 300), 32, Scalar.Black, -1);

        Cv2.ImWrite(path, mat);
        return path;
    }

    private static ToolEditorViewModel CreateHeadlessVm(string configDir)
    {
        var storeOpts = new ConfigStoreOptions { ConfigRootDirectory = configDir };
        var cfgService = new JsonConfigService(storeOpts);
        var shared = new SharedImageContext();
        var pre = new ImagePreprocessor();
        var line = new LineDetector();
        var matcher = new PatternMatcher();
        var dist = new DistanceCalculator();
        var defect = new DefectDetector();
        var insp = new InspectionService(pre, matcher, dist, line, defect);
        var jobSvc = new JobService();
        var undo = new UndoRedoManager();
        var camSvc = new CameraService();
        var plc = new VisionInspectionApp.Application.PLC.Services.PlcManagerService();
        var db = new VisionInspectionApp.Application.DB.Services.DbManagerService();

        var vm = new ToolEditorViewModel(cfgService, storeOpts, shared, pre, line, insp, camSvc, jobSvc, undo, plc, db);
        return vm;
    }

    private static void Test_01_ToolCatalog_And_VisionConfigPatchHelper_SchemaAndDeepMerge()
    {
        Console.Write("--- [1/9] Kiểm tra AiToolCatalog (20 tools) & VisionConfigPatchHelper schema/deep-merge... ");

        Assert(AiToolCatalog.All.Count == 20, $"Phải có đúng 20 tool, thực tế {AiToolCatalog.All.Count}");
        Assert(AiToolCatalog.All.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 20, "Tên tool phải duy nhất");

        var blobSchema = VisionConfigPatchHelper.BuildToolSchemaJson("BlobDetection");
        Assert(blobSchema.Contains("inspectRoi", StringComparison.OrdinalIgnoreCase), "Schema BlobDetection phải có inspectRoi");
        Assert(blobSchema.Contains("polarity", StringComparison.OrdinalIgnoreCase), "Schema BlobDetection phải có polarity");
        Assert(blobSchema.Contains("DarkOnLight", StringComparison.OrdinalIgnoreCase), "Schema BlobDetection phải liệt kê enum DarkOnLight");

        var def = new BlobDetectionDefinition
        {
            Name = "Blob1",
            InspectRoi = new Roi { X = 10, Y = 20, Width = 100, Height = 100 },
            MinBlobArea = 50
        };
        using var patchDoc = JsonDocument.Parse("""
            {
              "inspectRoi": { "x": 250, "width": 450 },
              "polarity": "DarkOnLight",
              "threshold": 120,
              "nonExistentField": 999
            }
            """);
        VisionConfigPatchHelper.ApplyPatch(def, patchDoc.RootElement, out var applied, out var warnings);
        Assert(def.InspectRoi.X == 250 && def.InspectRoi.Y == 20 && def.InspectRoi.Width == 450 && def.InspectRoi.Height == 100,
            "Deep-merge InspectRoi phải giữ nguyên Y và Height cũ");
        Assert(def.Polarity == BlobPolarity.DarkOnLight, "Enum string phải parse chính xác");
        Assert(applied.Count == 4, $"Phải áp dụng 4 trường, thực tế {applied.Count}");
        Assert(warnings.Any(w => w.Contains("nonExistentField")), "Phải cảnh báo thuộc tính không tồn tại");

        Console.WriteLine("PASSED");
    }

    private static void Test_02_AiSecretStore_DpapiEncryptDecrypt_NoPlaintextOnDisk()
    {
        Console.Write("--- [2/9] Kiểm tra AiSecretStore mã hóa Windows DPAPI (không lưu plaintext)... ");

        string tempFile = Path.Combine(Path.GetTempPath(), $"vision2026_secret_test_{Guid.NewGuid():N}.json");
        try
        {
            var store = new AiSecretStore(tempFile);
            const string secretValue = "sk-test-super-secret-key-123456";
            store.SetSecret(AiSecretStore.ProviderKey("openai"), secretValue);

            Assert(File.Exists(tempFile), "File secret phải được tạo");
            string rawDisk = File.ReadAllText(tempFile);
            Assert(!rawDisk.Contains(secretValue), "TUYỆT ĐỐI không được chứa plaintext API key trên đĩa");
            Assert(rawDisk.Contains("dpapi:"), "Giá trị trên đĩa phải có prefix dpapi:");

            var reload = new AiSecretStore(tempFile);
            Assert(reload.GetSecret(AiSecretStore.ProviderKey("openai")) == secretValue, "Giải mã DPAPI phải trả đúng secret gốc");
            Assert(reload.HasSecret(AiSecretStore.ProviderKey("openai")), "HasSecret phải trả true");

            reload.DeleteSecret(AiSecretStore.ProviderKey("openai"));
            Assert(!reload.HasSecret(AiSecretStore.ProviderKey("openai")), "Sau khi xóa HasSecret phải trả false");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_03_ImageFeatureAnalyzer_DetectsBlobsAndRendersGridBase64()
    {
        Console.Write("--- [3/9] Kiểm tra ImageFeatureAnalyzer phát hiện 3 blob tối & nén ảnh kèm lưới tọa độ... ");

        string tempImg = Path.Combine(Path.GetTempPath(), $"vision2026_feat_{Guid.NewGuid():N}.png");
        try
        {
            CreateSyntheticTestImage(tempImg);
            using var mat = Cv2.ImRead(tempImg, ImreadModes.Color);
            var json = ImageFeatureAnalyzer.AnalyzeToJson(mat, new Roi { X = 250, Y = 150, Width = 450, Height = 300 });
            using var doc = JsonDocument.Parse(json);
            int darkCount = doc.RootElement.GetProperty("darkBlobCount").GetInt32();
            Assert(darkCount == 3, $"Phải phát hiện đúng 3 dark blob trong ROI, thực tế {darkCount}");

            var b64 = ImageFeatureAnalyzer.EncodeImageWithGridBase64(mat, 640, true, new[] { ("Test", new Roi { X = 250, Y = 150, Width = 450, Height = 300 }, new Scalar(0, 255, 0)) }, out int sw, out int sh);
            Assert(!string.IsNullOrWhiteSpace(b64) && sw <= 640 && sh <= 640, "Base64 ảnh kèm lưới phải hợp lệ và đúng kích thước");
        }
        finally
        {
            try { if (File.Exists(tempImg)) File.Delete(tempImg); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_04_JobAutomationBridge_EndToEnd_BuildTeachRunAndSaveJob()
    {
        Console.Write("--- [4/9] Kiểm tra E2E Bridge: new_job -> source -> teach Origin -> Blob3 -> run_job -> save_job... ");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_ai_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string imgPath = CreateSyntheticTestImage(Path.Combine(workDir, "sample.png"));
        string jobPath = Path.Combine(workDir, "ai_built.job");

        try
        {
            var vm = CreateHeadlessVm(Path.Combine(workDir, "configs"));
            var bridge = new ToolEditorJobAutomationBridge(vm);

            async Task<AiToolExecutionResult> Exec(string name, object args)
            {
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(args));
                var r = await bridge.ExecuteToolAsync(name, doc.RootElement);
                Assert(r.Success, $"Tool '{name}' thất bại: {r.Error ?? r.Summary}");
                return r;
            }

            await Exec("new_job", new { starterGraph = true, productCode = "AI_DEMO_01", stopPoint = 8, stepSize = 1, stopEa = 50 });
            await Exec("configure_image_source", new { sourceType = "File", filePath = imgPath });

            await Exec("update_node_config", new
            {
                refName = "Origin",
                patch = new
                {
                    originAlgorithm = "TemplateMatch",
                    minScore = 0.7,
                    searchRoi = new { x = 40, y = 40, width = 180, height = 180 },
                    templateRoi = new { x = 60, y = 60, width = 115, height = 115 }
                }
            });
            await Exec("teach_template", new { refName = "Origin" });

            await Exec("add_node", new
            {
                toolType = "BlobDetection",
                refName = "Blob1",
                configPatch = new
                {
                    inspectRoi = new { x = 250, y = 180, width = 450, height = 240 },
                    polarity = "DarkOnLight",
                    threshold = 128,
                    minBlobArea = 500,
                    maxBlobArea = 20000,
                    maxAllowedBlobs = 5
                },
                connectFrom = new[] { new { fromNode = "CAM1" } }
            });

            await Exec("auto_layout_graph", new { fitView = true });
            var runRes = await Exec("run_job", new { includeDetails = true });
            using (var doc = JsonDocument.Parse(runRes.DataJson))
            {
                Assert(doc.RootElement.GetProperty("pass").GetBoolean(), $"run_job phải PASS, thực tế: {runRes.DataJson}");
                var blobs = doc.RootElement.GetProperty("blobs");
                Assert(blobs.GetArrayLength() == 1 && blobs[0].GetProperty("count").GetInt32() == 3,
                    $"Blob1 phải đếm đúng 3 vật thể, thực tế: {blobs.GetRawText()}");
            }

            await Exec("save_job", new { filePath = jobPath });
            Assert(File.Exists(jobPath), "Tệp .job phải được lưu ra đĩa");

            var vm2 = CreateHeadlessVm(Path.Combine(workDir, "configs2"));
            vm2.LoadJobFromFile(jobPath, autoRun: false);
            Assert(vm2.ProductCode == "AI_DEMO_01", "Job nạp lại phải giữ ProductCode");
            Assert(vm2.Nodes.Any(n => n.RefName == "Blob1"), "Job nạp lại phải có node Blob1");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private sealed class MockMultiTurnHandler : HttpMessageHandler
    {
        private int _turn;
        public List<string> CapturedBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            CapturedBodies.Add(body);
            _turn++;

            string json = _turn switch
            {
                1 => """
                    {
                      "model": "mock-gpt",
                      "choices": [{
                        "finish_reason": "tool_calls",
                        "message": {
                          "role": "assistant",
                          "content": "",
                          "tool_calls": [{
                            "id": "call_1",
                            "type": "function",
                            "function": { "name": "get_job_state", "arguments": "{}" }
                          }]
                        }
                      }]
                    }
                    """,
                2 => """
                    {
                      "model": "mock-gpt",
                      "choices": [{
                        "finish_reason": "tool_calls",
                        "message": {
                          "role": "assistant",
                          "content": "",
                          "tool_calls": [{
                            "id": "call_2",
                            "type": "function",
                            "function": { "name": "new_job", "arguments": "{\"productCode\":\"ORCH_TEST\"}" }
                          }]
                        }
                      }]
                    }
                    """,
                _ => """
                    {
                      "model": "mock-gpt",
                      "choices": [{
                        "finish_reason": "stop",
                        "message": { "role": "assistant", "content": "Đã hoàn tất tạo job ORCH_TEST." }
                      }]
                    }
                    """
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task Test_05_AgentOrchestrator_MultiTurnToolLoop_WithMockLlm()
    {
        Console.Write("--- [5/9] Kiểm tra JobAiAgentOrchestrator vòng lặp tool 3 lượt (mock LLM)... ");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_orch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var vm = CreateHeadlessVm(workDir);
            var bridge = new ToolEditorJobAutomationBridge(vm);
            var mock = new MockMultiTurnHandler();
            var orch = new JobAiAgentOrchestrator(bridge, new AiLlmClientFactory(mock));

            var toolsExecuted = new List<string>();
            orch.ToolCallCompleted += (req, _) => toolsExecuted.Add(req.Name);

            var settings = new AiAssistantSettings();
            var profile = settings.Providers.First(p => p.Id == "openai");
            var conv = new List<AiLlmMessage>();

            var reply = await orch.RunTurnAsync(profile, "sk-mock", settings, conv, "Tạo job mới ORCH_TEST", attachSourceImage: false);
            Assert(reply.Contains("ORCH_TEST"), $"Phản hồi cuối phải nhắc tới ORCH_TEST: {reply}");
            Assert(toolsExecuted.SequenceEqual(new[] { "get_job_state", "new_job" }), "Phải chạy đúng thứ tự 2 tool");
            Assert(vm.ProductCode == "ORCH_TEST", "Job trên ViewModel phải đổi thành ORCH_TEST");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private sealed class EchoCaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string LastBody { get; private set; } = string.Empty;
        public string ResponseJson { get; set; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task Test_06_LlmProviders_OpenAi_Gemini_Anthropic_RequestAndParsing()
    {
        Console.Write("--- [6/9] Kiểm tra format request/response & Vision cho OpenAI/OpenRouter, Gemini, Anthropic... ");

        var messages = new[]
        {
            new AiLlmMessage { Role = AiChatRole.System, Text = "SYS" },
            new AiLlmMessage { Role = AiChatRole.User, Text = "Inspect", ImageBase64 = "AAAA", ImageMimeType = "image/jpeg" }
        };
        var tools = new[] { AiToolCatalog.All[0] };

        // 1. OpenRouter (OpenAI-compatible)
        var h1 = new EchoCaptureHandler
        {
            ResponseJson = """{"model":"x","choices":[{"message":{"role":"assistant","content":"hi","tool_calls":[{"id":"t1","type":"function","function":{"name":"get_job_state","arguments":"{}"}}]}}]}"""
        };
        var openRouter = new AiProviderProfile { Id = "openrouter", DisplayName = "OpenRouter", Kind = AiProviderKind.OpenRouter, BaseUrl = "https://openrouter.ai/api/v1", Model = "openai/gpt-4o", SupportsVision = true };
        var r1 = await new OpenAiCompatibleLlmClient(h1).CompleteAsync(openRouter, "or-key", messages, tools, 0.2);
        Assert(h1.LastRequest!.Headers.Authorization?.Parameter == "or-key", "OpenRouter phải gửi Bearer token");
        Assert(h1.LastRequest.Headers.Contains("HTTP-Referer"), "OpenRouter phải gửi HTTP-Referer");
        Assert(h1.LastBody.Contains("image_url") && r1.ToolCalls.Count == 1, "OpenAI-compat phải gửi image_url & parse tool_calls");

        // 2. Google Gemini
        var h2 = new EchoCaptureHandler
        {
            ResponseJson = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_job_state","args":{}}}]}}]}"""
        };
        var gemini = new AiProviderProfile { Id = "gemini", DisplayName = "Google Gemini", Kind = AiProviderKind.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-2.5-flash", SupportsVision = true };
        var r2 = await new GeminiLlmClient(h2).CompleteAsync(gemini, "gem-key", messages, tools, 0.2);
        Assert(h2.LastRequest!.RequestUri!.Query.Contains("key=gem-key"), "Gemini phải gửi query key");
        Assert(h2.LastBody.Contains("functionDeclarations") && h2.LastBody.Contains("inlineData"), "Gemini phải gửi functionDeclarations & inlineData");
        Assert(!h2.LastBody.Contains("additionalProperties"), "Gemini schema phải loại bỏ additionalProperties");
        Assert(r2.ToolCalls.Count == 1 && r2.ToolCalls[0].Name == "get_job_state", "Gemini phải parse functionCall");

        // 3. Anthropic Claude
        var h3 = new EchoCaptureHandler
        {
            ResponseJson = """{"model":"claude-sonnet-4","content":[{"type":"text","text":"ok"},{"type":"tool_use","id":"u1","name":"get_job_state","input":{}}]}"""
        };
        var claude = new AiProviderProfile { Id = "anthropic", DisplayName = "Anthropic Claude", Kind = AiProviderKind.Anthropic, BaseUrl = "https://api.anthropic.com/v1", Model = "claude-sonnet-4-20250514", SupportsVision = true };
        var r3 = await new AnthropicLlmClient(h3).CompleteAsync(claude, "ant-key", messages, tools, 0.2);
        Assert(h3.LastRequest!.Headers.Contains("x-api-key") && h3.LastRequest.Headers.Contains("anthropic-version"), "Anthropic phải gửi x-api-key & anthropic-version");
        Assert(h3.LastBody.Contains("input_schema") && h3.LastBody.Contains("\"type\":\"image\""), "Anthropic phải gửi input_schema & image block");
        Assert(r3.ToolCalls.Count == 1 && r3.ToolCalls[0].Id == "u1", "Anthropic phải parse tool_use");

        Console.WriteLine("PASSED");
    }

    private static async Task Test_07_BridgeServer_And_StreamableHttpMcp_LiveLoopback()
    {
        Console.Write("--- [7/9] Kiểm tra VisionAiBridgeServer REST + Streamable HTTP /mcp + Bearer Auth... ");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_http_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        int port = GetFreeLoopbackPort();
        var vm = CreateHeadlessVm(workDir);
        var bridge = new ToolEditorJobAutomationBridge(vm);
        using var server = new VisionAiBridgeServer(bridge);
        using var http = new HttpClient();

        try
        {
            server.Start(port, requireAuth: true, authToken: "secret-token-xyz");

            var health = await http.GetStringAsync($"http://127.0.0.1:{port}/api/v1/health");
            Assert(health.Contains("\"ok\":true"), "Health endpoint phải trả ok:true");

            // Thiếu token -> 401
            var unauth = await http.PostAsync($"http://127.0.0.1:{port}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
            Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, $"Thiếu token phải trả 401, thực tế {unauth.StatusCode}");

            // Có token -> 200 & trả 20 tools
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-token-xyz");
            var listResp = await http.PostAsync($"http://127.0.0.1:{port}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
            Assert(listResp.StatusCode == HttpStatusCode.OK, "tools/list với token hợp lệ phải 200");
            var listBody = await listResp.Content.ReadAsStringAsync();
            using (var doc = JsonDocument.Parse(listBody))
            {
                Assert(doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() == 20, "MCP phải trả đủ 20 tools");
            }

            // resources/read
            var resResp = await http.PostAsync($"http://127.0.0.1:{port}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"vision2026://job/current"}}""", Encoding.UTF8, "application/json"));
            var resBody = await resResp.Content.ReadAsStringAsync();
            Assert(resBody.Contains("vision2026://job/current"), "resources/read phải trả về contents");
        }
        finally
        {
            server.Stop();
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static async Task Test_08_ExternalMcpServerExe_RealStdioSubprocess_EndToEnd()
    {
        Console.Write("--- [8/9] Kiểm tra tiến trình thật VisionInspectionApp.McpServer.exe qua stdio... ");

        string mcpExe = Path.Combine(AppContext.BaseDirectory, "mcp", "VisionInspectionApp.McpServer.exe");
        if (!File.Exists(mcpExe))
        {
            string root = FindRepoRoot();
            string config = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            var candidates = new[]
            {
                Path.Combine(root, "VisionInspectionApp.UI", "bin", "x64", config, "net8.0-windows", "mcp", "VisionInspectionApp.McpServer.exe"),
                Path.Combine(root, "VisionInspectionApp.McpServer", "bin", "x64", config, "net8.0", "VisionInspectionApp.McpServer.exe"),
                Path.Combine(root, "VisionInspectionApp.McpServer", "bin", config, "net8.0", "VisionInspectionApp.McpServer.exe")
            };
            mcpExe = candidates.FirstOrDefault(File.Exists) ?? mcpExe;
        }
        Assert(File.Exists(mcpExe), $"Không tìm thấy VisionInspectionApp.McpServer.exe (đã kiểm tra {mcpExe})");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_stdio_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string imgPath = CreateSyntheticTestImage(Path.Combine(workDir, "stdio_sample.png"));
        int port = GetFreeLoopbackPort();

        var vm = CreateHeadlessVm(workDir);
        var bridge = new ToolEditorJobAutomationBridge(vm);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { starterGraph = true, productCode = "STDIO_E2E" })))
            await bridge.ExecuteToolAsync("new_job", doc.RootElement);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceType = "File", filePath = imgPath })))
            await bridge.ExecuteToolAsync("configure_image_source", doc.RootElement);

        using var server = new VisionAiBridgeServer(bridge);
        server.Start(port);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = mcpExe,
                Arguments = $"--bridge-url http://127.0.0.1:{port}",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false)
            };

            using var proc = Process.Start(psi) ?? throw new Exception("Không khởi chạy được VisionInspectionApp.McpServer.exe");

            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_job_state","arguments":{}}}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_source_image","arguments":{"overlayGrid":true,"maxDimension":512}}}""");
            await proc.StandardInput.FlushAsync();
            proc.StandardInput.Close();

            var lines = new List<string>();
            while (await proc.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
            }
            await proc.WaitForExitAsync();

            Assert(lines.Count == 4, $"Phải nhận đúng 4 response JSON-RPC trên stdout, thực tế {lines.Count}");
            Assert(lines[0].Contains("vision2026-mcp"), "Response #1 phải là initialize result");
            Assert(lines[1].Contains("analyze_image_features"), "Response #2 phải chứa danh sách tool");
            Assert(lines[2].Contains("STDIO_E2E"), "Response #3 get_job_state phải chứa STDIO_E2E");
            Assert(lines[3].Contains("\"type\":\"image\"") && lines[3].Contains("image/jpeg"),
                "Response #4 get_source_image phải trả về cả MCP image block");
        }
        finally
        {
            server.Stop();
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_09_ToolEditorXaml_ContainsAiAssistantControls_NoLayoutRegression()
    {
        Console.Write("--- [9/9] Kiểm tra XAML ToolEditorView & AiAssistantPanel... ");

        string root = FindRepoRoot();
        string toolEditorXaml = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        string aiPanelXaml = Path.Combine(root, "VisionInspectionApp.UI", "Views", "AiAssistant", "AiAssistantPanel.xaml");

        var toolDoc = XDocument.Load(toolEditorXaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var btnAi = toolDoc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "BtnToolbarAiAssistant");
        var drawer = toolDoc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "AiAssistantDrawerOverlay");

        Assert(btnAi != null, "Thiếu nút BtnToolbarAiAssistant trong ToolEditorView.xaml");
        Assert(drawer != null, "Thiếu overlay AiAssistantDrawerOverlay trong ToolEditorView.xaml");

        var panelDoc = XDocument.Load(aiPanelXaml);
        Assert(panelDoc.Descendants().Any(e => e.Attribute(x + "Name")?.Value == "TxtAiChatInput"), "Thiếu TxtAiChatInput");
        Assert(panelDoc.Descendants().Any(e => e.Attribute(x + "Name")?.Value == "PwdAiApiKey"), "Thiếu PwdAiApiKey");

        Console.WriteLine("PASSED");
    }

    private sealed class MockParallelFourToolsHandler : HttpMessageHandler
    {
        private int _turn;
        public List<string> CapturedBodies { get; } = new();
        public bool FailSecondTurn { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            CapturedBodies.Add(body);
            _turn++;

            if (FailSecondTurn && _turn == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"simulated server error"}""", Encoding.UTF8, "application/json")
                };
            }

            string json = _turn switch
            {
                1 => """
                    {
                      "model": "mock-model",
                      "choices": [{
                        "finish_reason": "tool_calls",
                        "message": {
                          "role": "assistant",
                          "content": "",
                          "reasoning_content": "step1-reasoning",
                          "tool_calls": [
                            { "id": "call_a", "type": "function", "function": { "name": "get_job_state", "arguments": "{}" } },
                            { "id": "call_b", "type": "function", "function": { "name": "analyze_image_features", "arguments": "{}" } },
                            { "id": "call_c", "type": "function", "function": { "name": "get_source_image", "arguments": "{}" } },
                            { "id": "call_d", "type": "function", "function": { "name": "get_tool_schema", "arguments": "{\"toolType\":\"Origin\"}" } }
                          ]
                        }
                      }]
                    }
                    """,
                _ => """
                    {
                      "model": "mock-model",
                      "choices": [{
                        "finish_reason": "stop",
                        "message": { "role": "assistant", "content": "OK-4-TOOLS" }
                      }]
                    }
                    """
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task Test_10_DeepSeek_And_ParallelToolCalls_ContiguousToolMessages_AndRollback()
    {
        Console.Write("--- [10/10] Kiểm tra DeepSeek & 4 parallel tool calls liền kề + reasoning_content + rollback... ");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_ds_par_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string imgPath = CreateSyntheticTestImage(Path.Combine(workDir, "sample.png"));

        try
        {
            var vm = CreateHeadlessVm(workDir);
            var bridge = new ToolEditorJobAutomationBridge(vm);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { starterGraph = true, productCode = "DS_TEST" })))
                await bridge.ExecuteToolAsync("new_job", doc.RootElement);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceType = "File", filePath = imgPath })))
                await bridge.ExecuteToolAsync("configure_image_source", doc.RootElement);

            // 1. OpenAI (SupportsVision = true): 4 tin tool phải đứng LIỀN KỀ ngay sau assistant.tool_calls, ảnh user đứng SAU tool #4
            var openAiMock = new MockParallelFourToolsHandler();
            var openAiOrch = new JobAiAgentOrchestrator(bridge, new AiLlmClientFactory(openAiMock));
            var settings = new AiAssistantSettings();
            var openAiProfile = new AiProviderProfile
            {
                Id = "openai", DisplayName = "OpenAI", Kind = AiProviderKind.OpenAi,
                BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o", SupportsVision = true
            };
            var openAiConv = new List<AiLlmMessage>();
            var rOpenAi = await openAiOrch.RunTurnAsync(openAiProfile, "sk-test", settings, openAiConv, "Test 4 tools", attachSourceImage: true);
            Assert(rOpenAi == "OK-4-TOOLS", $"OpenAI reply sai: {rOpenAi}");
            using (var req2 = JsonDocument.Parse(openAiMock.CapturedBodies[1]))
            {
                var msgs = req2.RootElement.GetProperty("messages").EnumerateArray().ToList();
                int asstIdx = msgs.FindIndex(m => m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("tool_calls", out _));
                Assert(asstIdx >= 0, "Phải có assistant.tool_calls");
                var expectedIds = new[] { "call_a", "call_b", "call_c", "call_d" };
                for (int i = 0; i < 4; i++)
                {
                    var tm = msgs[asstIdx + 1 + i];
                    Assert(tm.GetProperty("role").GetString() == "tool", $"Message thứ {i + 1} sau tool_calls phải là role=tool");
                    Assert(tm.GetProperty("tool_call_id").GetString() == expectedIds[i], $"tool_call_id lệch tại index {i}");
                }
                Assert(msgs.Count > asstIdx + 5 && msgs[asstIdx + 5].GetProperty("role").GetString() == "user",
                    "Tin nhắn user chứa ảnh từ get_source_image phải đứng SAU toàn bộ 4 tin tool");
            }

            // 2. DeepSeek (kể cả khi user lỡ bật SupportsVision = true): chặn image_url, giữ reasoning_content, 4 tool liền kề
            var dsMock = new MockParallelFourToolsHandler();
            var dsOrch = new JobAiAgentOrchestrator(bridge, new AiLlmClientFactory(dsMock));
            var dsProfile = new AiProviderProfile
            {
                Id = "deepseek", DisplayName = "DeepSeek", Kind = AiProviderKind.DeepSeek,
                BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-reasoner", SupportsVision = true
            };
            var dsConv = new List<AiLlmMessage>();
            var rDs = await dsOrch.RunTurnAsync(dsProfile, "sk-ds", settings, dsConv, "Test DeepSeek", attachSourceImage: true);
            Assert(rDs == "OK-4-TOOLS", $"DeepSeek reply sai: {rDs}");
            Assert(!dsMock.CapturedBodies[0].Contains("image_url"), "DeepSeek turn 1 KHÔNG được gửi image_url");
            Assert(!dsMock.CapturedBodies[1].Contains("image_url"), "DeepSeek turn 2 KHÔNG được gửi image_url");
            Assert(dsMock.CapturedBodies[1].Contains("step1-reasoning"), "DeepSeek-reasoner phải giữ lại reasoning_content");
            Assert(dsMock.CapturedBodies[1].Contains("visionNote"), "DeepSeek get_source_image phải kèm visionNote text-only");

            // 3. Gemini & Anthropic gộp các tool message liên tiếp vào 1 tin user duy nhất
            var parallelMsgs = new List<AiLlmMessage>
            {
                new() { Role = AiChatRole.User, Text = "hi" },
                new()
                {
                    Role = AiChatRole.Assistant,
                    ToolCalls = new List<AiToolCallRequest>
                    {
                        new() { Id = "c1", Name = "get_job_state", ArgumentsJson = "{}" },
                        new() { Id = "c2", Name = "get_tool_schema", ArgumentsJson = "{\"toolType\":\"Origin\"}" }
                    }
                },
                new() { Role = AiChatRole.Tool, ToolCallId = "c1", ToolName = "get_job_state", Text = "{\"ok\":true}" },
                new() { Role = AiChatRole.Tool, ToolCallId = "c2", ToolName = "get_tool_schema", Text = "{\"ok\":true}" }
            };
            var gemBody = GeminiLlmClient.BuildRequestBody(
                new AiProviderProfile { Kind = AiProviderKind.GoogleGemini, Model = "gemini-2.5-flash", SupportsVision = true },
                parallelMsgs, Array.Empty<AiToolDefinition>(), 0.2);
            var gemContents = gemBody["contents"]!.AsArray();
            Assert(gemContents.Count == 3 && gemContents[2]!["parts"]!.AsArray().Count == 2,
                "Gemini phải gộp 2 functionResponse liên tiếp vào đúng 1 content user");

            var antBody = AnthropicLlmClient.BuildRequestBody(
                new AiProviderProfile { Kind = AiProviderKind.Anthropic, Model = "claude-sonnet-4-20250514", SupportsVision = true },
                parallelMsgs, Array.Empty<AiToolDefinition>(), 0.2);
            var antMsgs = antBody["messages"]!.AsArray();
            Assert(antMsgs.Count == 3 && antMsgs[2]!["content"]!.AsArray().Count == 2,
                "Anthropic phải gộp 2 tool_result liên tiếp vào đúng 1 message user");

            // 4. Rollback conversation khi HTTP lỗi giữa lượt
            var failMock = new MockParallelFourToolsHandler { FailSecondTurn = true };
            var failOrch = new JobAiAgentOrchestrator(bridge, new AiLlmClientFactory(failMock));
            var failConv = new List<AiLlmMessage>();
            bool threw = false;
            try
            {
                await failOrch.RunTurnAsync(dsProfile, "sk-ds", settings, failConv, "Will fail", attachSourceImage: false);
            }
            catch
            {
                threw = true;
            }
            Assert(threw, "Phải ném lỗi khi HTTP 500");
            Assert(failConv.All(m => m.Role != AiChatRole.Assistant && m.Role != AiChatRole.Tool && m.Role != AiChatRole.User),
                $"Conversation phải rollback sạch sau lỗi (chỉ còn System), thực tế còn {failConv.Count} msg");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_11_MarkdownFlowDocumentBuilder_RendersHeadingsTablesCodeListsAndInline()
    {
        Console.Write("--- [11/11] Kiểm tra MarkdownFlowDocumentBuilder (headings, table, code block, lists, inline)... ");

        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            try
            {
                const string sampleMarkdown = """
                    Đã hoàn tất theo đúng chuẩn bạn chỉ định. Job hiện **PASS** (208 ms).

                    ## Cây tool cuối cùng
                    `CAM1 → PRE1 → Origin → { CAL_LEFT, CAL_RIGHT, CAL_TOP, CAL_BOTTOM, QR1 }`

                    ## Thông số chính
                    | Node | Loại | Cấu hình |
                    |---|---|---|
                    | **Origin** | Origin | SearchRoi (1555,935,470,330), score 1.0 |
                    | **CAL_LEFT** | Caliper | ROI (1520,1450,200,500), `Horizontal`, LightToDark |
                    | **QR1** | CodeDetection | symbology `Qr`, tryHarder |

                    ## Kết quả chạy thử
                    - **Rộng tem ≈ 72.1 mm**
                    - **QR: `GH68-58023B`** — found, PASS

                    ## Lưu ý kỹ thuật
                    1. Quy ước `orientation` của **Caliper**
                    2. `stripCount × stripWidth` phải ≤ kích thước ROI

                    > Ghi chú quan trọng về độ nghiêng ~0.3°

                    ```json
                    { "pass": true, "totalMs": 208 }
                    ```
                    """;

                var doc = VisionInspectionApp.UI.Controls.MarkdownFlowDocumentBuilder.Build(
                    sampleMarkdown,
                    VisionInspectionApp.UI.Controls.MarkdownThemePalette.CreateLight(),
                    baseFontSize: 11.5);

                var blocks = doc.Blocks.ToList();
                var headings = blocks.OfType<System.Windows.Documents.Paragraph>()
                    .Where(p => p.FontWeight == System.Windows.FontWeights.Bold && p.FontSize > 11.5)
                    .ToList();
                Assert(headings.Count == 4, $"Phải có đúng 4 heading H2, thực tế {headings.Count}");

                var tables = blocks.OfType<System.Windows.Documents.Table>().ToList();
                Assert(tables.Count == 1, $"Phải có đúng 1 Table, thực tế {tables.Count}");
                Assert(tables[0].Columns.Count == 3, $"Table phải có 3 cột, thực tế {tables[0].Columns.Count}");
                int totalRows = tables[0].RowGroups.Sum(g => g.Rows.Count);
                Assert(totalRows == 4, $"Table phải có 1 header + 3 data rows = 4, thực tế {totalRows}");

                var lists = blocks.OfType<System.Windows.Documents.List>().ToList();
                Assert(lists.Count == 2, $"Phải có 2 List (unordered + ordered), thực tế {lists.Count}");
                Assert(lists[0].MarkerStyle == System.Windows.TextMarkerStyle.Disc, "List 1 phải là bullet Disc");
                Assert(lists[1].MarkerStyle == System.Windows.TextMarkerStyle.Decimal, "List 2 phải là đánh số Decimal");

                var sections = blocks.OfType<System.Windows.Documents.Section>().ToList();
                Assert(sections.Count == 2, $"Phải có 2 Section (blockquote + code block), thực tế {sections.Count}");

                var fullText = new System.Windows.Documents.TextRange(doc.ContentStart, doc.ContentEnd).Text;
                Assert(!fullText.Contains("**"), "Không được còn ký tự '**' thô sau khi render Markdown");
                Assert(!fullText.Contains("```"), "Không được còn ký tự '```' thô sau khi render Markdown");
                Assert(fullText.Contains("GH68-58023B"), "Phải giữ nguyên nội dung QR code");

                // Đảm bảo AiAssistantPanel.xaml gắn MarkdownTextView
                string root = FindRepoRoot();
                string aiPanelXaml = Path.Combine(root, "VisionInspectionApp.UI", "Views", "AiAssistant", "AiAssistantPanel.xaml");
                var xamlText = File.ReadAllText(aiPanelXaml);
                Assert(xamlText.Contains("MarkdownTextView"), "AiAssistantPanel.xaml phải sử dụng MarkdownTextView");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (staError != null) throw staError;
        Console.WriteLine("PASSED");
    }

    private sealed class SessionEchoMockHandler : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = new();
        private int _call;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            CapturedBodies.Add(body);
            _call++;

            string reply = $"Reply #{_call}";
            string json = JsonSerializer.Serialize(new
            {
                model = "mock-session-model",
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new { role = "assistant", content = reply }
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task Test_12_ChatSessionStore_SaveLoadResumeDelete_AndViewModelRestore()
    {
        Console.Write("--- [12/12] Kiểm tra AiChatSessionStore (strip ảnh, sanitize, CRUD) & khôi phục phiên ViewModel... ");

        string workDir = Path.Combine(Path.GetTempPath(), $"vision2026_sessions_{Guid.NewGuid():N}");
        string sessionsDir = Path.Combine(workDir, "sessions");
        string settingsPath = Path.Combine(workDir, "global_settings.json");
        string secretsPath = Path.Combine(workDir, "secrets.json");
        Directory.CreateDirectory(workDir);

        try
        {
            // 1. Store unit test: strip ImageBase64 + sanitize orphan tool_calls + delete
            var store = new AiChatSessionStore(sessionsDir);
            var rawSession = new AiChatSession
            {
                Id = "sess_alpha",
                Title = "Kiểm tra tem nhãn QR",
                ProductCode = "LABEL_01",
                ProviderId = "deepseek",
                Model = "deepseek-chat",
                DisplayMessages = new List<AiChatSessionMessage>
                {
                    new() { Role = "user", Text = "Đo tem nhãn", TimestampText = "09:10" },
                    new() { Role = "assistant", Text = "PASS", TimestampText = "09:11" }
                },
                LlmConversation = new List<AiLlmMessage>
                {
                    new() { Role = AiChatRole.System, Text = "SYS" },
                    new() { Role = AiChatRole.User, Text = "Đo tem nhãn", ImageBase64 = "SHOULD_BE_STRIPPED", ImageMimeType = "image/jpeg" },
                    new()
                    {
                        Role = AiChatRole.Assistant,
                        ToolCalls = new List<AiToolCallRequest> { new() { Id = "orphan_1", Name = "get_job_state" } }
                    }
                }
            };
            store.SaveSession(rawSession);

            string rawJson = File.ReadAllText(Path.Combine(sessionsDir, "sess_alpha.json"));
            Assert(!rawJson.Contains("SHOULD_BE_STRIPPED"), "Lưu phiên phải lược bỏ ImageBase64 nặng");

            var loaded = store.LoadSession("sess_alpha");
            Assert(loaded != null, "LoadSession phải trả phiên đã lưu");
            Assert(loaded!.DisplayMessages.Count == 2, "Phải khôi phục đủ DisplayMessages");
            Assert(loaded.LlmConversation.Count == 2 && loaded.LlmConversation.All(m => m.ToolCalls.Count == 0),
                "SanitizeConversationForResume phải loại bỏ assistant.tool_calls mồ côi");

            // 2. End-to-End ViewModel persistence + auto-restore + resume context + switch + delete
            var settingsSvc = new GlobalAppSettingsService(settingsPath, disableBackupSync: true);
            settingsSvc.Settings.AiAssistant.ActiveProviderId = "ollama";
            settingsSvc.Settings.AiAssistant.SendSourceImageAutomatically = false;
            var secretStore = new AiSecretStore(secretsPath);
            var vmEditor = CreateHeadlessVm(Path.Combine(workDir, "cfg"));
            var bridge = new ToolEditorJobAutomationBridge(vmEditor);
            using var bridgeServer = new VisionAiBridgeServer(bridge);

            var handler1 = new SessionEchoMockHandler();
            var aiVm1 = new VisionInspectionApp.UI.ViewModels.AiAssistant.AiAssistantViewModel(
                settingsSvc, secretStore, bridge, bridgeServer, new AiLlmClientFactory(handler1), store);

            aiVm1.InputText = "Tạo job mới cho mã QR";
            await aiVm1.SendMessageCommand.ExecuteAsync(null);
            Assert(!string.IsNullOrWhiteSpace(aiVm1.CurrentSessionId), "Phải tự sinh CurrentSessionId sau khi gửi");
            string firstSessionId = aiVm1.CurrentSessionId!;
            Assert(store.GetLastActiveSessionId() == firstSessionId, "last_session.txt phải trỏ về phiên mới nhất");

            // Giả lập đóng mở lại ứng dụng bằng instance aiVm2 mới
            var handler2 = new SessionEchoMockHandler();
            var aiVm2 = new VisionInspectionApp.UI.ViewModels.AiAssistant.AiAssistantViewModel(
                settingsSvc, secretStore, bridge, bridgeServer, new AiLlmClientFactory(handler2), store);

            Assert(aiVm2.CurrentSessionId == firstSessionId, "Mở lại app phải tự động khôi phục phiên gần nhất");
            Assert(aiVm2.Messages.Count == 2, $"Phải khôi phục đủ 2 tin nhắn (user + assistant), thực tế {aiVm2.Messages.Count}");

            // Gửi lệnh tiếp theo -> payload gửi LLM phải chứa ngữ cảnh cũ ("Tạo job mới cho mã QR")
            aiVm2.InputText = "Thêm kiểm tra Blob nữa";
            await aiVm2.SendMessageCommand.ExecuteAsync(null);
            Assert(handler2.CapturedBodies.Count == 1, $"Phải gọi LLM đúng 1 lần, thực tế {handler2.CapturedBodies.Count}");
            using (var capturedDoc = JsonDocument.Parse(handler2.CapturedBodies[0]))
            {
                var allContents = capturedDoc.RootElement.GetProperty("messages")
                    .EnumerateArray()
                    .Select(m => m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : string.Empty)
                    .ToList();
                Assert(allContents.Any(c => c != null && c.Contains("Tạo job mới cho mã QR")),
                    "Ra lệnh tiếp trong phiên cũ phải gửi kèm ngữ cảnh hội thoại trước đó");
            }

            // Tạo phiên thứ 2 rồi mở lại phiên thứ 1
            aiVm2.NewChatSessionCommand.Execute(null);
            Assert(aiVm2.CurrentSessionId == null && aiVm2.Messages.Count == 0, "Phiên mới phải sạch tin nhắn");
            var firstSummary = aiVm2.Sessions.FirstOrDefault(s => s.Id == firstSessionId);
            Assert(firstSummary != null, "Phiên cũ phải vẫn còn trong danh sách lịch sử");
            aiVm2.OpenSessionCommand.Execute(firstSummary);
            Assert(aiVm2.CurrentSessionId == firstSessionId && aiVm2.Messages.Count == 4, "Mở lại phiên 1 phải nạp đủ 4 tin nhắn");

            // Xóa phiên
            aiVm2.DeleteSessionCommand.Execute(firstSummary);
            Assert(aiVm2.CurrentSessionId == null && aiVm2.Messages.Count == 0, "Xóa phiên đang mở phải reset về phiên mới");

            // Kiểm tra XAML
            string root = FindRepoRoot();
            string panelXaml = File.ReadAllText(Path.Combine(root, "VisionInspectionApp.UI", "Views", "AiAssistant", "AiAssistantPanel.xaml"));
            Assert(panelXaml.Contains("BtnToggleHistoryView") && panelXaml.Contains("SessionsListBox"),
                "AiAssistantPanel.xaml phải chứa nút mở lịch sử và danh sách phiên");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }

        Console.WriteLine("PASSED");
    }

    private static void Test_13_ToolEditorView_SafeParent_HandlesFlowDocumentRunWithoutCrash()
    {
        Console.Write("--- [13/13] Kiểm tra ToolEditorView.GetSafeParent an toàn với System.Windows.Documents.Run & source guard... ");

        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            try
            {
                var run = new System.Windows.Documents.Run("Click test inside Markdown");
                var para = new System.Windows.Documents.Paragraph(run);
                var doc = new System.Windows.Documents.FlowDocument(para);
                var rtb = new System.Windows.Controls.RichTextBox(doc);

                var visited = new List<System.Windows.DependencyObject>();
                System.Windows.DependencyObject? cur = run;
                int guard = 0;
                while (cur != null && guard++ < 20)
                {
                    visited.Add(cur);
                    cur = VisionInspectionApp.UI.Views.ToolEditorView.GetSafeParent(cur);
                }

                Assert(visited.Contains(para), "GetSafeParent(Run) phải duyệt lên Paragraph");
                Assert(visited.Contains(doc), "GetSafeParent phải duyệt lên FlowDocument");
                Assert(visited.Contains(rtb), "GetSafeParent phải duyệt tới RichTextBox");
                Assert(VisionInspectionApp.UI.Views.ToolEditorView.GetSafeParent(null) == null, "GetSafeParent(null) phải trả null");

                // Source guard: chỉ cho phép đúng 1 lần VisualTreeHelper.GetParent bên trong GetSafeParent
                string root = FindRepoRoot();
                string viewCsPath = Path.Combine(root, "VisionInspectionApp.UI", "Views", "ToolEditorView.xaml.cs");
                string code = File.ReadAllText(viewCsPath);
                int count = System.Text.RegularExpressions.Regex.Matches(code, @"VisualTreeHelper\.GetParent\s*\(").Count;
                Assert(count == 1, $"ToolEditorView.xaml.cs chỉ được có 1 lời gọi VisualTreeHelper.GetParent trong GetSafeParent, thực tế: {count}");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (staError != null) throw staError;
        Console.WriteLine("PASSED");
    }
}
