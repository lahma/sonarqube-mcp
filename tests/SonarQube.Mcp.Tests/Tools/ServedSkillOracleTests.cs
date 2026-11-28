using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Server;

using NUnit.Framework;

using SonarQube.Mcp.Tools;

namespace SonarQube.Mcp.Tests.Tools;

// MCPEXP005: the Skills package is experimental in the SDK, and this file reads frontmatter with it.
#pragma warning disable MCPEXP005

/// <summary>
/// D34: the hand-written Skills extension answers what the SDK's Skills package answered, request for
/// request, on protocol 2026-07-28.
/// </summary>
/// <remarks>
/// <para>
/// <c>ServedSkillOracle.json</c> was recorded from this server while it still served the skill through
/// <c>ModelContextProtocol.Extensions.Skills</c> 2.4.0 (2026-11-28), with the raw requests below sent
/// over the same in-memory pipes. It is the oracle the hand-written implementation is held to: same
/// results, same error codes. The one difference is deliberate and stated in
/// <see cref="TheHandWrittenServerAnswersWhatThePackageAnswered"/>, beside the one extension the
/// server has declared since the recording.
/// </para>
/// <para>
/// The requests are raw JSON-RPC lines rather than SDK client calls, so what is compared is what goes on
/// the wire, not what a client makes of it. What may change without the protocol changing - the server
/// version, its instructions, and the skill's own text, digest, size and frontmatter - is replaced by a
/// placeholder on both sides, after checking that it is the value the repository file gives. The other
/// tests hold those values to the file directly.
/// </para>
/// </remarks>
public class ServedSkillOracleTests
{
    private const string OracleFile = "tests/SonarQube.Mcp.Tests/Tools/ServedSkillOracle.json";

    private const string SkillUri = "skill://sonarqube-code-quality/SKILL.md";

    /// <summary>The recorded exchange: what each request asks, by the name its answer is kept under.</summary>
    private static readonly (string Name, string Method, string? Uri)[] Requests =
    [
        ("discover", "server/discover", null),
        ("skills/list", "skills/list", null),
        ("skills/get", "skills/get", SkillUri),
        ("resources/list", "resources/list", null),
        ("resources/read", "resources/read", SkillUri),
        ("skills/get unknown skill", "skills/get", "skill://unknown-skill/SKILL.md"),
        ("resources/read unknown skill", "resources/read", "skill://unknown-skill/SKILL.md"),
        ("resources/read unknown file", "resources/read", "skill://sonarqube-code-quality/references/unknown.md"),
    ];

    [Test]
    public async Task TheHandWrittenServerAnswersWhatThePackageAnswered()
    {
        var oracle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot.FullPath, OracleFile), CancellationToken))!.AsObject();
        var answers = await ExchangeAsync();

        Assert.That(answers.Select(answer => answer.Key), Is.EqualTo(Requests.Select(request => request.Name)));

        // Every answer is compared, so a failure lists all the differences at once.
        using var scope = Assert.EnterMultipleScope();

        foreach (var (name, actual) in answers)
        {
            var expected = oracle[name]!.DeepClone();

            if (name == "discover")
            {
                // The one deliberate difference: the package declared resources.listChanged, but the
                // resource list is one fixed file that never changes, so the hand-written server
                // declares the capability with no options at all.
                expected["capabilities"]!["resources"] = new JsonObject();

                // Not a difference from the package but an addition after the recording: the tasks
                // extension waitForAnalysis runs under (D36), declared beside the skills one.
                expected["capabilities"]!["extensions"]!["io.modelcontextprotocol/tasks"] = new JsonObject();
            }

            if (expected["error"] is { } error)
            {
                // An error is the code; its message is each implementation's own prose.
                Assert.That(actual["error"]?["code"]?.GetValue<int>(), Is.EqualTo(error["code"]!.GetValue<int>()), $"{name}: {actual.ToJsonString()}");
                Assert.That(actual["error"]?["message"]?.GetValue<string>(), Is.Not.Empty, name);
            }
            else
            {
                Assert.That(JsonNode.DeepEquals(actual, expected), Is.True, $"{name}:{Environment.NewLine}expected {expected.ToJsonString()}{Environment.NewLine}actual   {actual.ToJsonString()}");
            }
        }
    }

    /// <summary>
    /// Sends every request in <see cref="Requests"/> and returns each answer's <c>result</c>, or the whole
    /// response when it is an error, normalised.
    /// </summary>
    internal static async Task<List<KeyValuePair<string, JsonNode>>> ExchangeAsync()
    {
        var file = await File.ReadAllBytesAsync(AgentSkillTests.SkillFile(), CancellationToken);
        var package = McpServerSkillPackage.Create([new McpServerSkillFile { Path = "SKILL.md", Content = file }]);
        var known = new Known(
            Encoding.UTF8.GetString(file),
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file)),
            file.Length,
            package.Skill.ProtocolSkill!.Frontmatter!);

        await using var session = await RawSession.StartAsync(ToolTestHost.CreateOptions(logLevel: "Warning"));

        var answers = new List<KeyValuePair<string, JsonNode>>();
        var id = 0;

        foreach (var (name, method, uri) in Requests)
        {
            // Every request on 2026-07-28 carries the revision, the client's capabilities and its
            // identity in _meta; there is no initialize to have said them once.
            var parameters = new JsonObject
            {
                ["_meta"] = new JsonObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "oracle", ["version"] = "1.0.0" },
                },
            };

            if (uri is not null)
            {
                parameters["uri"] = uri;
            }

            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method, ["params"] = parameters };
            var response = await session.SendAsync(request.ToJsonString(), id);

            answers.Add(new(name, Normalize(response["result"] ?? response, known)));
        }

        return answers;
    }

    /// <summary>The values the repository file and the build decide, which the oracle keeps as placeholders.</summary>
    private sealed record Known(string Text, string Digest, int Size, JsonObject Frontmatter);

    private static JsonNode Normalize(JsonNode node, Known known)
    {
        var copy = node.DeepClone();
        Replace(copy, parentKey: null, known);
        return copy;
    }

    private static void Replace(JsonNode node, string? parentKey, Known known)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not null)
                {
                    Replace(item, parentKey, known);
                }
            }

            return;
        }

        if (node is not JsonObject obj)
        {
            return;
        }

        foreach (var (key, value) in obj.ToList())
        {
            if (value is null)
            {
                continue;
            }

            if (key == "frontmatter" && JsonNode.DeepEquals(value, known.Frontmatter))
            {
                obj[key] = "{frontmatter}";
            }
            else if (key == "version" && parentKey == "io.modelcontextprotocol/serverInfo"
                && value is JsonValue version && version.TryGetValue<string>(out var v) && v == ServerVersion.Value)
            {
                obj[key] = "{version}";
            }
            else if (key == "size" && value is JsonValue size && size.TryGetValue<long>(out var bytes) && bytes == known.Size)
            {
                obj[key] = "{size}";
            }
            else if (value is JsonValue text && text.TryGetValue<string>(out var s)
                && (s == known.Text || s == known.Digest || s == ServerInstructions.Text || s == (string?)known.Frontmatter["description"]))
            {
                obj[key] = s == known.Text ? "{text}"
                    : s == known.Digest ? "{digest}"
                    : s == ServerInstructions.Text ? "{instructions}"
                    : "{description}";
            }
            else
            {
                Replace(value, key, known);
            }
        }
    }

    private static CancellationToken CancellationToken => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// The production server (<see cref="McpServerSetup.AddServer"/>) on two in-memory pipes, spoken to in
    /// raw JSON-RPC lines, one request at a time.
    /// </summary>
    private sealed class RawSession : IAsyncDisposable
    {
        private readonly Pipe _toServer;
        private readonly Pipe _toClient;
        private readonly ServiceProvider _provider;
        private readonly CancellationTokenSource _stop;
        private readonly Task _server;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;

        private RawSession(Pipe toServer, Pipe toClient, ServiceProvider provider, CancellationTokenSource stop, Task server)
        {
            _toServer = toServer;
            _toClient = toClient;
            _provider = provider;
            _stop = stop;
            _server = server;
            _writer = new StreamWriter(toServer.Writer.AsStream(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true, NewLine = "\n" };
            _reader = new StreamReader(toClient.Reader.AsStream(), Encoding.UTF8);
        }

        internal static Task<RawSession> StartAsync(Configuration.SonarQubeMcpOptions options)
        {
            var toServer = new Pipe();
            var toClient = new Pipe();

            var services = new ServiceCollection();
            McpServerSetup.AddServer(services, options)
                .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());

            var provider = services.BuildServiceProvider();
            var stop = new CancellationTokenSource();
            var server = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);

            return Task.FromResult(new RawSession(toServer, toClient, provider, stop, server));
        }

        /// <summary>Writes one request and returns the response with its id, skipping anything else.</summary>
        internal async Task<JsonObject> SendAsync(string request, int id)
        {
            await _writer.WriteLineAsync(request);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            while (await _reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Length > 0 && JsonNode.Parse(line) is JsonObject message && message["id"]?.GetValue<int>() == id)
                {
                    return message;
                }
            }

            throw new InvalidOperationException($"The server closed its output before answering request {id}.");
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();

            try
            {
                await _server;
            }
            catch (OperationCanceledException)
            {
                // The cancellation above is how the server is stopped.
            }

            await _toServer.Writer.CompleteAsync();
            await _toClient.Writer.CompleteAsync();
            _writer.Dispose();
            _reader.Dispose();
            await _provider.DisposeAsync();
            _stop.Dispose();
        }
    }
}
