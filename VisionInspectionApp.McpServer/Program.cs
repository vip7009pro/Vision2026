using System;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.McpServer;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string bridgeUrl = Environment.GetEnvironmentVariable("VISION2026_BRIDGE_URL") ?? "http://127.0.0.1:47891";
        string? authToken = Environment.GetEnvironmentVariable("VISION2026_MCP_TOKEN");

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if ((a == "--bridge-url" || a == "-u") && i + 1 < args.Length)
            {
                bridgeUrl = args[++i];
            }
            else if ((a == "--token" || a == "-t") && i + 1 < args.Length)
            {
                authToken = args[++i];
            }
            else if (a == "--help" || a == "-h")
            {
                Console.Error.WriteLine("Usage: VisionInspectionApp.McpServer [--bridge-url http://127.0.0.1:47891] [--token <bearer>]");
                return 0;
            }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var server = new McpStdioServer(bridgeUrl, authToken);
        await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cts.Token).ConfigureAwait(false);
        return 0;
    }
}
