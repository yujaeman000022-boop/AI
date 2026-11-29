using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AI.Services;

/// <summary>공식 MCP C# SDK의 Stdio 클라이언트입니다.</summary>
public sealed class McpToolClient : IAsyncDisposable
{
    private readonly McpClient _client;
    private McpToolClient(McpClient client) => _client = client;

    public static async Task<McpToolClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var serverDll = FindServerDll();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "AutoMation Windows Tools",
            Command = "dotnet",
            Arguments = [serverDll]
        });
        return new McpToolClient(await McpClient.CreateAsync(transport, cancellationToken: cancellationToken));
    }

    private static string FindServerDll()
    {
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AutoMation.McpServer", "bin", "Debug", "net8.0-windows", "AutoMation.McpServer.dll")),
            Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "AutoMation.McpServer", "bin", "Debug", "net8.0-windows", "AutoMation.McpServer.dll")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "McpServer", "AutoMation.McpServer.dll")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "AutoMation.McpServer.dll"))
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("MCP 서버 DLL을 찾을 수 없습니다. 솔루션을 빌드한 뒤 다시 실행하세요.", candidates[0]);
    }

    public async Task<IList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
        await _client.ListToolsAsync(cancellationToken: cancellationToken);

    public async Task<string> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.ToJsonString()) ?? new();
        var result = await _client.CallToolAsync(name, values, cancellationToken: cancellationToken);
        var texts = result.Content.OfType<TextContentBlock>().Select(block => NormalizeJson(block.Text)).ToArray();
        if (result.IsError == true) return JsonSerializer.Serialize(new { success = false, errorMessage = string.Join(Environment.NewLine, texts) }, DisplayJsonOptions);
        return string.Join(Environment.NewLine, texts);
    }

    private static readonly JsonSerializerOptions DisplayJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string NormalizeJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(document.RootElement, DisplayJsonOptions);
        }
        catch (JsonException) { return text; }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
