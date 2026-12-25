using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Ltx.Tests;

/// <summary>The answer of a tool.</summary>
internal sealed record Answer(bool IsError, string Text);

/// <summary>An MCP client, as Claude Code or the desktop app would be.</summary>
internal static class McpHelper
{
    public static async Task<McpClient> Connect(
        HttpClient http, string key, string header = "Authorization", string prefix = "Bearer ")
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri("https://localhost/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { [header] = prefix + key },
            },
            http,
            ownsHttpClient: false);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>A client without cookies and without the Origin header, as Anthropic's servers are.</summary>
    public static HttpClient Plain(this TestApp app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    });

    public static async Task<Answer> Call(
        this McpClient client, string tool, params (string Name, object Value)[] arguments)
    {
        var result = await client.CallToolAsync(
            tool, arguments.ToDictionary(one => one.Name, one => (object?)one.Value));
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        return new Answer(result.IsError == true, text);
    }
}
