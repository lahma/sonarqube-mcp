using System.Text.Json;

using ModelContextProtocol.Protocol;

using NUnit.Framework;

namespace SonarQube.Mcp.Tests.Tools;

/// <summary>
/// D35: the text block of a tool result is written with relaxed escaping, so a client that hands its
/// model the text block hands it <c>&amp;</c> rather than <c>\u0026</c>.
/// </summary>
/// <remarks>
/// Asserted through a real client over the production registration, because the text block is built
/// by the SDK from the serializer options the tools were registered with; a test against the options
/// alone would pass even if they stopped reaching it.
/// </remarks>
public class ResultEscapingTests
{
    /// <summary>
    /// Everything the default encoder escapes for HTML's sake, plus a dash and an accented letter: a
    /// generic type in a message, a URL's query string, a quoted name.
    /// </summary>
    private const string Message = "Return Task<Page<T>> & 'x' + \"y\" — café";

    [Test]
    public async Task TheTextBlockCarriesHtmlSensitiveAndNonAsciiCharactersVerbatim()
    {
        var result = await SearchIssuesReturningAsync(Message);
        var text = Text(result);

        Assert.That(result.IsError, Is.Not.True, text);

        // " is the one character a JSON string cannot carry bare; \" is its shortest escape.
        Assert.That(text, Contains.Substring("Return Task<Page<T>> & 'x' + \\\"y\\\" — café").Using(StringComparison.Ordinal));
        Assert.That(text, !Contains.Substring("\\u").Using(StringComparison.Ordinal));

        // Still valid JSON, and the same string once read back.
        using var parsed = JsonDocument.Parse(text);
        Assert.That(
            parsed.RootElement.GetProperty("issues")[0].GetProperty("message").GetString(),
            Is.EqualTo(Message));
    }

    /// <summary>
    /// The URLs carry their <c>&amp;</c> separators as they are: on a hundred-issue page they were a
    /// hundred <c>\u0026</c> sequences before.
    /// </summary>
    [Test]
    public async Task UrlsKeepTheirAmpersands()
    {
        var text = Text(await SearchIssuesReturningAsync("plain"));

        Assert.That(text, Contains.Substring("/project/issues?id=quartznet_quartznet&issues=K1&open=K1").Using(StringComparison.Ordinal));
    }

    private static async Task<CallToolResult> SearchIssuesReturningAsync(string message)
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson($$"""
            {
              "total": 1, "p": 1, "ps": 50,
              "paging": { "pageIndex": 1, "pageSize": 50, "total": 1 },
              "issues": [
                {
                  "key": "K1",
                  "rule": "csharpsquid:S1",
                  "component": "quartznet_quartznet:src/A.cs",
                  "project": "quartznet_quartznet",
                  "line": 3,
                  "message": {{JsonSerializer.Serialize(message, ToolTestHost.SerializerOptions)}},
                  "issueStatus": "OPEN",
                  "impacts": [{ "softwareQuality": "MAINTAINABILITY", "severity": "LOW" }]
                }
              ],
              "components": [{ "key": "quartznet_quartznet:src/A.cs", "path": "src/A.cs" }]
            }
            """);

        await using var session = await InMemorySession.StartAsync(
            ToolTestHost.CreateOptions(logLevel: "Warning"), cancellationToken, transport: handler);

        return await session.Client.CallToolAsync(
            new CallToolRequestParams { Name = "searchIssues", Arguments = new Dictionary<string, JsonElement>() },
            cancellationToken);
    }

    /// <summary>The concatenated text blocks: what a client that reads text hands its model.</summary>
    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}
