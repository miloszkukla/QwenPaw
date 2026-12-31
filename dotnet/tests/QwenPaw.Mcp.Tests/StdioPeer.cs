using System.Text.Json;

namespace QwenPaw.Mcp.Tests;

// The test assembly doubles as a real newline-delimited stdio peer. No Python or shell needed.
internal static class StdioPeer
{
    internal static StdioMcpServer Server()
    {
        var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var host = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        return new StdioMcpServer("local", host, [typeof(StdioPeer).Assembly.Location, "--peer", "one argument"]);
    }

    private static async Task Main(string[] args)
    {
        if (args is not ["--peer", "one argument"])
            return;

        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            if (!message.TryGetProperty("id", out var id))
                continue;

            var method = message.GetProperty("method").GetString();
            if (method == "server/discover")
            {
                var error = new { code = -32601, message = "Unknown method" };
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error }));
                continue;
            }

            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2025-11-25",
                    serverInfo = new { name = "offline-stdio", version = "1" },
                    capabilities = new { tools = new { }, resources = new { }, prompts = new { } }
                },
                "tools/list" => new
                {
                    tools = new[] { new { name = "echo", inputSchema = new { type = "object" } } }
                },
                "tools/call" => Echo(message.GetProperty("params")),
                "resources/list" or "resources/read" or "prompts/list" or "prompts/get" =>
                    CatalogPeer.Respond(method, message.TryGetProperty("params", out var argsJson) ? argsJson : default),
                _ => throw new InvalidOperationException(method)
            };
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
        }
    }

    private static object Echo(JsonElement parameters)
    {
        var value = parameters.GetProperty("arguments").GetProperty("text").GetString();
        return new
        {
            content = new[] { new { type = "text", text = value } },
            structuredContent = new
            {
                mapped = Environment.GetEnvironmentVariable("QWENPAW_TEST_COPY") is not null,
                inherited = Environment.GetEnvironmentVariable("PATH") is not null
            }
        };
    }
}
