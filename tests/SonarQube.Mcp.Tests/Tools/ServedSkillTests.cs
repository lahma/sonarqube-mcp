using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

using NUnit.Framework;

using SonarQube.Mcp.Tools;

namespace SonarQube.Mcp.Tests.Tools;

// MCPEXP005: the SDK marks the Skills extension experimental (D34), and this file is its client.
#pragma warning disable MCPEXP005

/// <summary>
/// D34: the shipped skill, served over MCP through the Skills extension - read the way a host reads
/// it, by a real <see cref="McpClient"/> over the production registration, on the revision Claude
/// Code loads MCP skills over.
/// </summary>
/// <remarks>
/// The repository file stays the reference: <see cref="AgentSkillTests"/> holds it to the tool
/// inventory, and these hold what the server serves to that file, byte for byte. The served copy is
/// embedded at build time, and a test run always rebuilds, so the two cannot drift apart unseen.
/// </remarks>
public class ServedSkillTests
{
    /// <summary>The revision Claude Code loads MCP skills over, and only over.</summary>
    private const string SkillsProtocolVersion = "2026-07-28";

    /// <summary>Spelled out rather than read from <see cref="ServedSkill"/>: the address is a contract.</summary>
    private const string SkillUri = "skill://sonarqube-code-quality/SKILL.md";

    [Test]
    public async Task TheServerDeclaresTheSkillsExtensionAndResources()
    {
        await using var session = await StartAsync(serveSkills: true);

        Assert.That(session.Client.NegotiatedProtocolVersion, Is.EqualTo(SkillsProtocolVersion));
        Assert.That(session.Client.ServerCapabilities.SupportsSkills(), Is.True);
        Assert.That(session.Client.ServerCapabilities.Resources, Is.Not.Null, "The extension requires the resources capability.");
    }

    [Test]
    public async Task SkillsListReturnsExactlyTheShippedSkill()
    {
        await using var session = await StartAsync(serveSkills: true);

        var skills = await session.Client.ListSkillsAsync(cancellationToken: CancellationToken);

        Assert.That(skills, Has.Count.EqualTo(1));
        var skill = skills[0];

        Assert.That(skill.Uri, Is.EqualTo(SkillUri));
        Assert.That(ServedSkill.Uri, Is.EqualTo(SkillUri));
        Assert.That(skill.Name, Is.EqualTo(AgentSkillTests.FrontmatterValue("name")));
        Assert.That(skill.Description, Is.EqualTo(AgentSkillTests.FrontmatterValue("description")));
    }

    /// <summary>
    /// The manifest a host verifies against, computed here from the repository file rather than taken
    /// from the SDK: one file, the SKILL.md itself, with that file's digest and size.
    /// </summary>
    [Test]
    public async Task TheManifestDescribesTheRepositoryFile()
    {
        await using var session = await StartAsync(serveSkills: true);

        var skills = await session.Client.ListSkillsAsync(cancellationToken: CancellationToken);
        var bytes = await File.ReadAllBytesAsync(AgentSkillTests.SkillFile(), CancellationToken);

        Assert.That(skills, Has.Count.EqualTo(1));
        Assert.That(skills[0].Resources.IsDynamic, Is.False);

        var entries = skills[0].Resources.Entries!;

        Assert.That(entries, Has.Count.EqualTo(1));
        Assert.That(entries[0].Uri, Is.EqualTo(SkillUri));
        Assert.That(entries[0].Size, Is.EqualTo(bytes.Length));
        Assert.That(entries[0].Digest, Is.EqualTo("sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }

    [Test]
    public async Task ResourcesReadServesTheRepositoryFileByteForByte()
    {
        await using var session = await StartAsync(serveSkills: true);

        var result = await session.Client.ReadResourceAsync(SkillUri, cancellationToken: CancellationToken);

        Assert.That(result.Contents, Has.Count.EqualTo(1));
        var contents = result.Contents[0];

        Assert.That(contents, Is.InstanceOf<TextResourceContents>());
        Assert.That(contents.Uri, Is.EqualTo(SkillUri));
        Assert.That(contents.MimeType, Is.EqualTo("text/markdown"));
        Assert.That(
            Encoding.UTF8.GetBytes(((TextResourceContents)contents).Text),
            Is.EqualTo(await File.ReadAllBytesAsync(AgentSkillTests.SkillFile(), CancellationToken)));
    }

    /// <summary>
    /// What a host checks before the skill reaches a model: the manifest's digest and size against the
    /// bytes read, for the entry <c>skills/list</c> returns and for the one <c>skills/get</c> answers
    /// to a host that has only the URI.
    /// </summary>
    [Test]
    public async Task TheServedSkillPassesTheHostsVerification()
    {
        await using var session = await StartAsync(serveSkills: true);

        var listed = await session.Client.ListSkillsAsync(cancellationToken: CancellationToken);
        var fetched = await session.Client.GetSkillAsync(SkillUri, cancellationToken: CancellationToken);
        var read = await session.Client.ReadResourceAsync(SkillUri, cancellationToken: CancellationToken);

        Assert.That(listed, Has.Count.EqualTo(1));
        Assert.DoesNotThrow(() => SkillVerifier.Verify(listed[0], SkillUri, read));
        Assert.DoesNotThrow(() => SkillVerifier.Verify(fetched, SkillUri, read));

        // The SDK's own verifying read, which throws on any mismatch.
        Assert.That(
            await session.Client.ReadSkillResourceAsync(listed[0], SkillUri, cancellationToken: CancellationToken),
            Is.Not.Null);
    }

    /// <summary>
    /// <c>SONARQUBE_MCP_SKILLS=off</c>, which the Claude Code plugin sets: the server then declares
    /// nothing but its tools, so a client that has the plugin skill does not list it twice.
    /// </summary>
    [Test]
    public async Task WithServingOffNeitherTheExtensionNorResourcesIsDeclared()
    {
        await using var session = await StartAsync(serveSkills: false);

        var capabilities = session.Client.ServerCapabilities;

        Assert.That(capabilities.SupportsSkills(), Is.False);
        Assert.That(capabilities.Extensions?.ContainsKey(SkillsProtocol.ExtensionId) ?? false, Is.False);
        Assert.That(capabilities.Resources, Is.Null);
        Assert.That(capabilities.Tools, Is.Not.Null);
        Assert.That(
            await session.Client.ListToolsAsync(cancellationToken: CancellationToken),
            Has.Count.EqualTo(ToolTestHost.Tools.Count));
        // Sent raw: the client's own ListSkillsAsync refuses before sending to a server that declares
        // no extension, and the point here is that the server would not answer.
        var refusal = await Assert.ThrowsAsync<McpProtocolException>(async () => await session.Client.SendRequestAsync(
            new JsonRpcRequest { Method = SkillsProtocol.MethodSkillsList },
            CancellationToken));

        Assert.That(refusal?.ErrorCode, Is.EqualTo(McpErrorCode.MethodNotFound));
    }

    /// <summary>
    /// A host re-reads SKILL.md and compares its frontmatter with the entry's, field for field. The
    /// server's reader handles only what the file uses, so it is held to the Skills package's own.
    /// </summary>
    [Test]
    public async Task TheServedFrontmatterIsTheOneTheSkillsPackageReads()
    {
        var bytes = await File.ReadAllBytesAsync(AgentSkillTests.SkillFile(), CancellationToken);
        var package = McpServerSkillPackage.Create([new McpServerSkillFile { Path = "SKILL.md", Content = bytes }]);

        Assert.That(
            JsonNode.DeepEquals(ServedSkill.ReadFrontmatter(Encoding.UTF8.GetString(bytes)), package.Skill.ProtocolSkill!.Frontmatter),
            Is.True);
    }

    /// <summary>
    /// The reader refuses every form it does not read, rather than reading it differently from YAML: an
    /// edit that needs a real YAML reader fails here and at every server start, never silently.
    /// </summary>
    [TestCase("---\nname: \"quoted\"\n---\n", Description = "a quoted scalar")]
    [TestCase("---\nname: x # comment\n---\n", Description = "a comment")]
    [TestCase("---\ndescription: >-\n  one\n    more indented\n---\n", Description = "a more-indented line, which YAML keeps apart")]
    [TestCase("---\ndescription: >-\n\n---\n", Description = "an empty folded block")]
    [TestCase("---\r\nname: x\r\n---\r\n", Description = "CRLF line endings")]
    [TestCase("---\nName: x\n---\n", Description = "a key that is not a plain lowercase name")]
    [TestCase("---\nname: x\n", Description = "no closing delimiter")]
    public void TheFrontmatterReaderRefusesWhatItDoesNotRead(string text) =>
        Assert.Throws<InvalidOperationException>(() => ServedSkill.ReadFrontmatter(text));

    private static CancellationToken CancellationToken => TestContext.CurrentContext.CancellationToken;

    /// <summary>Nothing here reaches SonarQube; the server is the production one, offline.</summary>
    private static Task<InMemorySession> StartAsync(bool serveSkills) =>
        InMemorySession.StartAsync(
            ToolTestHost.CreateOptions(logLevel: "Warning", serveSkills: serveSkills),
            CancellationToken,
            new McpClientOptions { ProtocolVersion = SkillsProtocolVersion });
}
