using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Extensions.Skills;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// The shipped Agent Skill, served over MCP through the Skills extension (D34): <c>skills/list</c>
/// and <c>skills/get</c> describe it, and <c>resources/read</c> serves it.
/// </summary>
/// <remarks>
/// <para>
/// The file is <c>.claude/skills/sonarqube-code-quality/SKILL.md</c>, embedded from where it lives
/// (the project file links it), so the repository still holds exactly one copy. The binary serves the
/// bytes it was built with, so the playbook it serves is always the one written for its own tools.
/// </para>
/// <para>
/// The file goes to the SDK as raw bytes rather than through <c>McpServerSkillFile.FromText</c>: the
/// manifest's digest and size are computed from exactly what is served, and with bytes that is the
/// repository file itself, not a re-encoding of it.
/// </para>
/// </remarks>
internal static class ServedSkill
{
    /// <summary>The skill's frontmatter <c>name</c>, which is also its directory's name.</summary>
    internal const string Name = "sonarqube-code-quality";

    /// <summary>Where a host reads <c>SKILL.md</c>, and what its approval of the skill binds to.</summary>
    internal const string Uri = "skill://" + Name + "/" + FileName;

    /// <summary>The manifest resource name the project file gives the embedded file.</summary>
    private const string ResourceName = Name + "/" + FileName;

    /// <summary>The skill's one file, at its root - the name the Agent Skills format requires.</summary>
    private const string FileName = "SKILL.md";

    // MCPEXP005: the SDK marks the Skills extension experimental. Suppressed around its one call site
    // rather than for the project, so that any other experimental API still fails the build.
#pragma warning disable MCPEXP005

    /// <summary>Declares the Skills extension and the resources capability, and serves the skill.</summary>
    internal static IMcpServerBuilder WithServedSkill(this IMcpServerBuilder builder) =>
        builder.WithSkillPackages(
        [
            McpServerSkillPackage.Create(
                [
                    new McpServerSkillFile
                    {
                        Path = FileName,
                        Content = ReadEmbeddedFile(),
                        MimeType = "text/markdown",
                    },
                ],
                new McpServerSkillPackageCreateOptions { Uri = Uri }),
        ]);

#pragma warning restore MCPEXP005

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
