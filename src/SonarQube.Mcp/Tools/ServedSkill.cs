using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// The shipped Agent Skill, served over MCP through the Skills extension (D34): <c>skills/list</c>
/// and <c>skills/get</c> describe it, and <c>resources/read</c> serves it.
/// </summary>
/// <remarks>
/// <para>
/// The file is <c>.claude/skills/sonarqube-code-quality/SKILL.md</c>, embedded from where it lives
/// (the project file links it), so the repository still holds exactly one copy. The binary serves the
/// bytes it was built with, so the playbook it serves is always the one written for its own tools,
/// and the manifest's digest and size are computed from exactly those bytes.
/// </para>
/// <para>
/// Written against the core SDK's handlers rather than the SDK's Skills package, which this server
/// used first: one fixed file needs two JSON answers and one read, while the package's resource
/// primitives root the SDK's function-based resource binding - 2.3 MB of the Native AOT binary, on
/// for every user whether or not the skill is served (*Package budget changes*, 2026-11-28). The
/// package stays in the tests, where its client and verifier check this server, and
/// <c>ServedSkillOracleTests</c> holds it to the answers the package gave.
/// </para>
/// </remarks>
internal static class ServedSkill
{
    /// <summary>The skill's frontmatter <c>name</c>, which is also its directory's name.</summary>
    internal const string Name = "sonarqube-code-quality";

    /// <summary>Where a host reads <c>SKILL.md</c>, and what its approval of the skill binds to.</summary>
    internal const string Uri = "skill://" + Name + "/SKILL.md";

    /// <summary>The extension's identifier in the server's capabilities.</summary>
    internal const string ExtensionId = "io.modelcontextprotocol/skills";

    private const string MimeType = "text/markdown";

    /// <summary>The manifest resource name the project file gives the embedded file.</summary>
    private const string ResourceName = Name + "/SKILL.md";

    /// <summary>Declares the Skills extension and the resources capability, and serves the skill.</summary>
    internal static IMcpServerBuilder WithServedSkill(this IMcpServerBuilder builder)
    {
        var bytes = ReadEmbeddedFile();
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);

        // What skills/list and skills/get both answer with: the frontmatter as JSON, and a manifest of
        // the one file with the digest and size a host checks the bytes it reads against.
        var frontmatter = ReadFrontmatter(text);
        var entry = new JsonObject
        {
            ["uri"] = Uri,
            ["frontmatter"] = frontmatter,
            ["resources"] = new JsonArray(new JsonObject
            {
                ["uri"] = Uri,
                ["digest"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)),
                ["size"] = bytes.Length,
            }),
        };

        builder.Services.Configure<McpServerOptions>(options =>
        {
            // No listChanged: the list is one fixed file, which never changes.
            options.Capabilities ??= new ServerCapabilities();
            options.Capabilities.Resources ??= new ResourcesCapability();
            (options.Capabilities.Extensions ??= new Dictionary<string, object>())[ExtensionId] = new JsonObject();

            // MCPEXP002: the SDK marks handlers for methods it does not know experimental. Suppressed at
            // its one use rather than for the project, so any other experimental API still fails the build.
#pragma warning disable MCPEXP002
            options.RequestHandlers ??= [];
            options.RequestHandlers.Add(new McpServerRequestHandler
            {
                Method = "skills/list",
                Handler = (_, _) => Complete(new JsonObject { ["skills"] = new JsonArray(entry.DeepClone()) }),
            });
            options.RequestHandlers.Add(new McpServerRequestHandler
            {
                Method = "skills/get",
                Handler = (request, _) => request.Params?["uri"]?.GetValue<string>() is var uri && uri == Uri
                    ? Complete(new JsonObject { ["skill"] = entry.DeepClone() })
                    : throw Unknown("skill", uri),
            });
#pragma warning restore MCPEXP002
        });

        // The core SDK's plain handlers, never McpServerResource.Create: that is the function-based
        // binding whose URI-template matching and parameter conversion cost the binary 2.3 MB.
        return builder
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult
            {
                Resources = [new Resource { Uri = Uri, Name = Name, Description = (string?)frontmatter["description"], MimeType = MimeType }],
            }))
            .WithReadResourceHandler((request, _) => request.Params?.Uri == Uri
                ? ValueTask.FromResult(new ReadResourceResult { Contents = [new TextResourceContents { Uri = Uri, MimeType = MimeType, Text = text }] })
                : throw Unknown("resource", request.Params?.Uri));
    }

    /// <summary>
    /// Reads the frontmatter into the JSON object an entry carries, field for field as a host parses it.
    /// </summary>
    /// <remarks>
    /// Only what this one file uses: <c>key: value</c> lines with plain scalars, and <c>key: &gt;-</c>
    /// followed by lines indented by exactly two spaces, folded with single spaces. Anything else is
    /// refused rather than guessed at, so an edit to the file that needs a real YAML reader fails every
    /// test that starts the server; <c>ServedSkillTests</c> also holds the result to the Skills
    /// package's own reader.
    /// </remarks>
    internal static JsonObject ReadFrontmatter(string text)
    {
        var lines = text.Split('\n');
        var end = Array.IndexOf(lines, "---", 1);

        if (lines[0] != "---" || end < 0)
        {
            throw new InvalidOperationException("SKILL.md does not start with a '---' frontmatter block.");
        }

        var frontmatter = new JsonObject();

        for (var index = 1; index < end; index++)
        {
            var line = lines[index];
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            var key = colon > 0 ? line[..colon] : "";
            var value = colon > 0 ? line[(colon + 2)..] : "";

            if (key.Length == 0 || !key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
                || value.Length == 0 || value.Contains(" #", StringComparison.Ordinal) || value.EndsWith(' ')
                || ("\"'[{&*!|>%@`".Contains(value[0], StringComparison.Ordinal) && value != ">-"))
            {
                throw Outside(index, line);
            }

            if (value == ">-")
            {
                var folded = new List<string>();

                for (; index + 1 < end && lines[index + 1].StartsWith(' '); index++)
                {
                    var next = lines[index + 1];

                    // Exactly two spaces: a more-indented line is one YAML keeps on a line of its own.
                    if (!next.StartsWith("  ", StringComparison.Ordinal) || next.Length < 3 || next[2] == ' ' || next.EndsWith(' '))
                    {
                        throw Outside(index + 1, next);
                    }

                    folded.Add(next[2..]);
                }

                if (folded.Count == 0)
                {
                    throw Outside(index, line);
                }

                value = string.Join(' ', folded);
            }

            frontmatter[key] = value;
        }

        return frontmatter;
    }

    private static InvalidOperationException Outside(int index, string line) =>
        new($"SKILL.md frontmatter line {index + 1} is outside the YAML ServedSkill reads: '{line}'.");

    /// <summary>
    /// List and get results say they are complete, and that they are not to be cached: the values the
    /// Skills package answers with, which <c>ServedSkillOracleTests</c> pins.
    /// </summary>
    private static ValueTask<JsonNode?> Complete(JsonObject result)
    {
        result["resultType"] = "complete";
        result["ttlMs"] = 0;
        result["cacheScope"] = "private";

        return ValueTask.FromResult<JsonNode?>(result);
    }

    /// <summary>The extension's answer to a URI the server does not serve: -32602, invalid params.</summary>
    private static McpProtocolException Unknown(string what, string? uri) =>
        new($"Unknown {what} '{uri}'; this server serves {Uri}.", McpErrorCode.InvalidParams);

    private static byte[] ReadEmbeddedFile()
    {
        using var stream = typeof(ServedSkill).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"The embedded resource '{ResourceName}' is missing; the project file embeds it from .claude/skills/.");
        using var buffer = new MemoryStream();

        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
