using System.Text;
using System.Text.Json;
using QwenPaw.Plugins;

string marker = File.ReadAllText("fixture-marker");
File.AppendAllText(marker, $"{Environment.ProcessId}|{Directory.GetCurrentDirectory()}\n");
if (File.Exists("fixture-header"))
{
    using var input = new StreamReader(Console.OpenStandardInput());
    _ = await input.ReadLineAsync();
    using var output = Console.OpenStandardOutput();
    await output.WriteAsync(File.ReadAllBytes("fixture-header"));
    return 0;
}

return await PluginWorker.RunAsync(async (request, token) =>
{
    string mode = request.Arguments.GetProperty("message").GetString()!;
    string prefix = request.Config.TryGetProperty("prefix", out var value) ? value.GetString()! : "";
    switch (mode)
    {
        case "delay":
            File.AppendAllText(marker, "started\n");
            await Task.Delay(TimeSpan.FromSeconds(60), token);
            break;
        case "error":
            return new("Expected failure.", true);
        case "throw":
            throw new InvalidOperationException("Private worker exception.");
        case "flood":
            await Console.Error.WriteAsync(new string('x', 500_000));
            break;
        case "long":
            return new(new string('x', 80_000));
        case "secret":
            return new(request.Config.GetProperty("test_key").GetString()!);
        case "probe":
            return new(JsonSerializer.Serialize(new
            {
                request.PluginId, request.WorkspaceId, request.SessionId, request.ToolCallId,
                request.Method, request.Name, request.Generation, request.InstanceId,
                PrivateKey = request.Config.TryGetProperty("test_key", out _),
                AmbientHome = Environment.GetEnvironmentVariable("HOME"),
                AmbientPath = Environment.GetEnvironmentVariable("PATH"),
                EnvironmentCount = Environment.GetEnvironmentVariables().Count
            }));
        case "wrong-id":
            using (var output = Console.OpenStandardOutput())
            {
                byte[] body = """{"jsonrpc":"2.0","id":"wrong","result":"ignore"}"""u8.ToArray();
                await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), token);
                await output.WriteAsync(body, token);
            }
            break;
    }
    return new(prefix + mode);
});
