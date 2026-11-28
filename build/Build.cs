using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

using Fallout.Common;
using Fallout.Common.CI;
using Fallout.Common.CI.GitHubActions;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Fallout.Common.Tools.DotNet;
using Fallout.Common.Utilities.Collections;
using Fallout.Components;
using Fallout.Solutions;

using Serilog;

using static Fallout.Common.Tools.DotNet.DotNetTasks;

using Project = Fallout.Solutions.Project;

/// <summary>
/// The Fallout orchestrator for sonarqube-mcp.
/// </summary>
/// <remarks>
/// Restore and Compile come from the Fallout.Components interfaces. Three targets are hand-written:
/// <c>Test</c>, because the suite runs on Microsoft.Testing.Platform and Fallout's <c>ITest</c>
/// speaks VSTest only, and the two things specific to shipping a Native AOT MCP server -
/// <c>PublishAot</c> (publish + archive per RID) and <c>SmokeTest</c> (a real stdio JSON-RPC
/// handshake against the published binary).
/// </remarks>
[ShutdownDotNetAfterServerBuild]
partial class Build : FalloutBuild,
    IHasSolution,
    IHasConfiguration,
    IHasArtifacts,
    IHasChangelog,
    IHasGitRepository,
    IRestore,
    ICompile,
    ICreateGitHubRelease
{
    public static int Main() => Execute<Build>(x => x.Test);

    /// <summary>The binary's product name; also the MCP <c>serverInfo.name</c> asserted by SmokeTest.</summary>
    const string ProductName = "sonarqube-mcp";

    /// <summary>
    /// The tool names <c>tools/list</c> must return, verbatim and complete. Grouped read-then-write
    /// to match the tool classes; the comparison sorts both sides, so the order here is only for
    /// readers.
    /// </summary>
    /// <remarks>
    /// Adding a tool means editing this array, AGENTS.md's tool table, ToolInventoryTests and
    /// SKILL.md - and a write tool additionally belongs in <see cref="WriteToolNames"/>, which is
    /// what the read-only leg of <see cref="SmokeTest"/> asserts the absence of.
    /// </remarks>
    static readonly string[] ExpectedToolNames =
    [
        "listProjects",
        "listComponents",
        "listBranches",
        "listPullRequests",
        "getQualityGateStatus",
        "getAnalysisStatus",
        "waitForAnalysis",
        "searchIssues",
        "summarizeIssues",
        "getIssue",
        "getIssueChangelog",
        "getRule",
        "searchHotspots",
        "getHotspot",
        "getComponentMeasures",
        "listComponentMeasures",
        "getMeasuresHistory",
        "listMetrics",
        "getFileCoverage",
        "getDuplications",
        "transitionIssue",
        "assignIssue",
        "addIssueComment",
        "setHotspotStatus",
        "bulkUpdateIssues",
    ];

    /// <summary>
    /// The tools SONARQUBE_MCP_READ_ONLY removes. They are removed by <em>not registering</em> the
    /// write tool class, so the proof is that they are absent from tools/list - not that calling one
    /// fails.
    /// </summary>
    static readonly string[] WriteToolNames =
    [
        "transitionIssue",
        "assignIssue",
        "addIssueComment",
        "setHotspotStatus",
        "bulkUpdateIssues",
    ];

    /// <summary>
    /// R3: the newest glibc a Linux binary may need - and so the oldest Linux it starts on (glibc 2.34:
    /// Ubuntu 22.04, Debian 12, RHEL 9). Read off the v1.1.1 release binaries, both architectures.
    /// </summary>
    /// <remarks>
    /// The floor follows the image the binary is built on, not anything in this repository, so
    /// <see cref="AssertGlibcFloor"/> fails a publish that needs more. Raise it only on purpose, together
    /// with README.md's requirement.
    /// </remarks>
    static readonly Version MaxGlibc = new(2, 34);

    /// <summary>How long SmokeTest waits for both JSON-RPC responses before giving up.</summary>
    static readonly TimeSpan SmokeTestTimeout = TimeSpan.FromSeconds(30);

    [Parameter("Runtime identifier to publish for - defaults to the host RID")]
    readonly string Runtime = RuntimeInformation.RuntimeIdentifier;

    [Solution] readonly Solution Solution;
    Solution IHasSolution.Solution => Solution;

    public AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    AbsolutePath SourceDirectory => RootDirectory / "src";
    AbsolutePath TestsDirectory => RootDirectory / "tests";
    // Spelled out rather than derived from ProductName: on Linux the path is case-sensitive.
    AbsolutePath ServerProject => SourceDirectory / "SonarQube.Mcp" / "SonarQube.Mcp.csproj";
    AbsolutePath TestProject => TestsDirectory / "SonarQube.Mcp.Tests" / "SonarQube.Mcp.Tests.csproj";
    AbsolutePath ChangelogPath => RootDirectory / "CHANGELOG.md";
    AbsolutePath PublishDirectory => ArtifactsDirectory / "publish" / Runtime;
    AbsolutePath StagingDirectory => ArtifactsDirectory / "staging" / Runtime;
    AbsolutePath ArchivesDirectory => ArtifactsDirectory / "archives";
    AbsolutePath ReleaseNotesFile => ArtifactsDirectory / "release-notes.md";

    bool IsWindowsRuntime => Runtime.StartsWith("win", StringComparison.OrdinalIgnoreCase);
    bool IsLinuxRuntime => Runtime.StartsWith("linux", StringComparison.OrdinalIgnoreCase);
    string ExecutableName => IsWindowsRuntime ? ProductName + ".exe" : ProductName;
    string ArchiveExtension => IsWindowsRuntime ? ".zip" : ".tar.gz";
    AbsolutePath PublishedExecutable => PublishDirectory / ExecutableName;
    AbsolutePath ArchiveFile => ArchivesDirectory / $"{ProductName}-{Version}-{Runtime}{ArchiveExtension}";

    /// <summary>The version parsed out of CHANGELOG.md - the single version authority.</summary>
    string Version { get; set; }

    ReleaseNotes LatestReleaseNotes { get; set; }

    /// <summary>True when this build is running for a <c>v*</c> tag - i.e. it is a release build.</summary>
    /// <remarks>
    /// Fallout's own repositories derive this from <c>GitRepository.Tags</c> because there the tag
    /// <em>is</em> the version. Here CHANGELOG.md is the version authority and the tag only has to
    /// agree with it, so on GitHub Actions the ref the run was triggered for is the authoritative
    /// answer: <c>GITHUB_REF_NAME</c> is the tag name on a tag push, and it is what
    /// <see cref="AssertReleaseTagMatchesChangelogVersion"/> compares against anyway. Off CI it
    /// falls back to a v* tag pointing at HEAD, so the gate can be exercised locally.
    /// </remarks>
    bool IsTaggedBuild => VersionTag != null;

    /// <summary>The <c>v*</c> tag this build is running for, or <c>null</c> if it is not a tag build.</summary>
    string VersionTag
    {
        get
        {
            if (GitHubActions.Instance == null)
            {
                return ((IHasGitRepository)this).GitRepository?.Tags.FirstOrDefault(IsVersionTag);
            }

            // GITHUB_REF_TYPE distinguishes a tag push from a branch push, but it is only consulted
            // when it is actually set, so the gate stays exercisable with GITHUB_REF_NAME alone.
            var refType = Environment.GetEnvironmentVariable("GITHUB_REF_TYPE");
            var refName = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

            return refType is null or "tag" && IsVersionTag(refName) ? refName : null;
        }
    }

    /// <summary>A version tag is <c>v</c> followed by a digit - so a <c>vnext</c> branch is not one.</summary>
    static bool IsVersionTag(string value) =>
        value?.StartsWith('v') == true && value.Length > 1 && char.IsAsciiDigit(value[1]);

    /// <summary>
    /// Rewrites <c>.fallout/build.schema.json</c> with LF when Fallout has just written it with CRLF.
    /// </summary>
    /// <remarks>
    /// Fallout's internal <c>HandleShellCompletionAttribute</c> regenerates the schema on every local
    /// build, from <c>SchemaUtility.GetJsonString</c>, whose <c>WriteIndented</c> serializer options set
    /// no <c>NewLine</c> and so break lines with CRLF on Windows. The checkout is LF
    /// (<c>.gitattributes</c>), so without this every local Windows build left the file modified in
    /// <c>git status</c> by line endings alone. <c>OnBuildCreated</c> is the earliest hook after that
    /// write: the extension runs at priority 75 and <c>EventInvoker</c>, which calls this method, at the
    /// lowest priority of all, in the same <c>IOnBuildCreated</c> pass, and before <c>--help</c> or
    /// <c>--plan</c> can end the build. A server build is left alone, and so is a file that is already
    /// LF. The workflow files have their own fix, <see cref="LfGitHubActionsAttribute"/>. Remove this
    /// once <c>SchemaUtility</c> sets <c>NewLine = "\n"</c> on its serializer options upstream.
    /// </remarks>
    protected override void OnBuildCreated()
    {
        base.OnBuildCreated();

        var schema = RootDirectory / ".fallout" / "build.schema.json";
        if (IsServerBuild || !schema.FileExists())
        {
            return;
        }

        var text = File.ReadAllText(schema);
        if (text.Contains("\r\n", StringComparison.Ordinal))
        {
            File.WriteAllText(schema, text.Replace("\r\n", "\n", StringComparison.Ordinal));
        }
    }

    protected override void OnBuildInitialized()
    {
        base.OnBuildInitialized();

        // CHANGELOG.md is the version authority (never mutated by the build). Its first line must
        // parse as a version header - a "# Changelog" title would abort here.
        var changelog = new ReleaseNotesParser().Parse(File.ReadAllText(ChangelogPath));
        LatestReleaseNotes = changelog.FirstOrDefault()
            .NotNull($"{ChangelogPath} contains no parsable release section");

        Version = LatestReleaseNotes.SemVersion.ToString();
        Log.Information("Version from {Changelog}: {Version}", ChangelogPath, Version);
    }

    Target Clean => _ => _
        .Description("Deletes all build output and the artifacts directory")
        .Before<IRestore>()
        .Executes(() =>
        {
            SourceDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            TestsDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            ArtifactsDirectory.CreateOrCleanDirectory();
        });

    Configure<DotNetBuildSettings> ICompile.CompileSettings => _ => _
        .SetProperty("Version", Version);

    /// <summary>Runs the NUnit suite on Microsoft.Testing.Platform (D11).</summary>
    /// <remarks>
    /// Hand-written rather than Fallout's <c>ITest</c>, which drives VSTest only
    /// (Fallout-build/Fallout#674): it passes the project positionally and adds <c>--logger trx</c>,
    /// and <c>dotnet test</c> in MTP mode (<c>global.json</c>'s <c>test.runner</c>) rejects both.
    /// <c>--no-build</c> reuses what Compile built, so the configuration has to be Compile's. A
    /// failing test exits 2 and a run that finds no test at all exits 8; either fails the target. The
    /// platform's telemetry extension arrives with the NUnit adapter; it is switched off for the run.
    /// </remarks>
    Target Test => _ => _
        .Description("Runs the NUnit suite on Microsoft.Testing.Platform")
        .DependsOn<ICompile>(x => x.Compile)
        .Executes(() =>
        {
            var configuration = ((IHasConfiguration)this).Configuration;
            Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");
            DotNet($"test --project {TestProject} --configuration {configuration} --no-build --no-progress");
        });

    Target PublishAot => _ => _
        .Description("Publishes a Native AOT binary for --runtime and archives it into artifacts/archives")
        .Produces(ArchivesDirectory / "*.zip")
        .Produces(ArchivesDirectory / "*.tar.gz")
        .Executes(() =>
        {
            // Deliberately independent of Compile: the AOT publish is a self-contained, per-RID
            // Release publish (D9 - the RID only ever reaches the SDK through -r).
            PublishDirectory.CreateOrCleanDirectory();

            DotNetPublish(_ => _
                .SetProject(ServerProject)
                .SetConfiguration(Configuration.Release)
                .SetRuntime(Runtime)
                .SetSelfContained(true)
                .SetOutput(PublishDirectory)
                .SetProperty("Version", Version));

            Assert.True(PublishedExecutable.FileExists(),
                $"Native AOT publish did not produce '{PublishedExecutable}'");

            var glibc = IsLinuxRuntime ? AssertGlibcFloor(PublishedExecutable) : null;

            // Archive exactly the three files a user needs, not the whole publish directory.
            StagingDirectory.CreateOrCleanDirectory();
            PublishedExecutable.CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "LICENSE").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "README.md").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);

            ArchivesDirectory.CreateDirectory();
            ArchiveFile.DeleteFile();

            if (IsWindowsRuntime)
            {
                StagingDirectory.ZipTo(ArchiveFile, fileMode: FileMode.Create);
            }
            else
            {
                // R2: NOT CompressionExtensions.TarGZipTo. It goes through SharpZipLib's
                // TarEntry.CreateEntryFromFile, which hard-codes every entry's mode to 0700 instead of
                // reading it off disk - the binary would come out of the archive unreadable by anyone
                // but the extracting user, and LICENSE/README.md would come out executable. The tar CLI
                // copies the real mode (0755 for a published AOT binary), and both the GitHub runners
                // and Git Bash on Windows ship it. Files are named explicitly so the archive is flat.
                ProcessTasks
                    .StartProcess("tar",
                        $"-czf {ArchiveFile} -C {StagingDirectory} {ExecutableName} LICENSE README.md")
                    .AssertWaitForExit()
                    .AssertZeroExitCode();
            }

            Log.Information("Created {Archive}", ArchiveFile);
            ReportSummary(_ => _
                .AddPair("Runtime", Runtime)
                .AddPair("Archive", ArchiveFile.Name)
                .AddPairWhenValueNotNull("Needs glibc", glibc));
        });

    /// <summary>
    /// R3: fails when a Linux binary needs a newer glibc than <see cref="MaxGlibc"/>, and returns the
    /// version it does need.
    /// </summary>
    string AssertGlibcFloor(AbsolutePath executable)
    {
        var needed = GlibcRequirements.Read(executable);
        if (needed.Count == 0)
        {
            Log.Information("{Executable} names no glibc version", executable);
            return null;
        }

        var highest = needed[^1];
        Assert.True(highest <= MaxGlibc,
            $"'{executable}' needs GLIBC_{highest}, newer than the recorded floor GLIBC_{MaxGlibc}, so it " +
            "would no longer start on every Linux README.md promises. The build image has most likely moved: build " +
            "on the older one, or raise MaxGlibc in build/Build.cs and the README's requirement on purpose.");

        Log.Information("{Executable} needs glibc {Highest} or newer (floor {Floor})",
            executable, highest, MaxGlibc);
        return highest.ToString();
    }

    Target SmokeTest => _ => _
        .Description("Runs real stdio JSON-RPC exchanges against the published AOT binary, on both protocol revisions")
        .DependsOn(PublishAot)
        .Executes(() =>
        {
            var answers = AssertServerAnswers(PublishedServer);

            ReportSummary(_ => _
                .AddPair("Tools", answers.Tools.ToString())
                .AddPair("Read-only tools", answers.ReadOnlyTools.ToString())
                .AddPair("tools/list bytes", $"{answers.ToolsListBytes} on {InitializeRevision}, " +
                                             $"{answers.PerRequestToolsListBytes} on {PerRequestRevision}"));
        });

    /// <summary>How to start one server under test: a native binary, or <c>dotnet</c> with a framework-dependent dll.</summary>
    sealed record ServerUnderTest(string FileName, string Arguments, string WorkingDirectory);

    /// <summary>What the exchanges with one server found: tool counts, and the size of tools/list on each revision.</summary>
    sealed record ServerAnswers(int Tools, int ReadOnlyTools, int ToolsListBytes, int PerRequestToolsListBytes);

    /// <summary>One JSON-RPC response, with the size of the line it arrived on.</summary>
    sealed record Answer(JsonElement Json, int Bytes);

    ServerUnderTest PublishedServer => new(PublishedExecutable, string.Empty, PublishDirectory);

    /// <summary>The revision of the two initialize legs: the handshake every client before 2026-07-28 performs.</summary>
    const string InitializeRevision = "2025-06-18";

    /// <summary>The revision with no initialize, and the only one Claude Code loads MCP skills over (D34).</summary>
    const string PerRequestRevision = "2026-07-28";

    /// <summary>The skill the binary serves over MCP (D34), by name and by the address a host reads it at.</summary>
    const string ServedSkillName = "sonarqube-code-quality";
    const string ServedSkillUri = "skill://" + ServedSkillName + "/SKILL.md";

    /// <summary>The repository's one copy of the served skill, which the binary embeds at build time.</summary>
    AbsolutePath ServedSkillFile => RootDirectory / ".claude" / "skills" / ServedSkillName / "SKILL.md";

    /// <summary>
    /// The three exchanges every shipped binary must pass: the two initialize legs, and one on the
    /// 2026-07-28 revision.
    /// </summary>
    ServerAnswers AssertServerAnswers(ServerUnderTest server)
    {
        // Leg 1: a clean environment. No token is configured, which proves the handshake completes
        // without credentials.
        var (fullNames, toolsListBytes) = Handshake(server, environment: null, ExpectedToolNames);

        // Leg 2: the same handshake with the read-only flag set. This is the end-to-end proof that the
        // flag removes the write tools from *registration* rather than rejecting them at call time - a
        // runtime check would still list them here.
        var readOnlyExpected = ExpectedToolNames.Except(WriteToolNames, StringComparer.Ordinal).ToArray();
        var (readOnlyNames, _) = Handshake(
            server,
            new Dictionary<string, string> { ["SONARQUBE_MCP_READ_ONLY"] = "1" },
            readOnlyExpected);

        foreach (var write in WriteToolNames)
        {
            Assert.True(!readOnlyNames.Contains(write, StringComparer.Ordinal),
                $"tools/list under SONARQUBE_MCP_READ_ONLY=1 still returned the write tool '{write}'");
        }

        // Leg 3: the 2026-07-28 revision, which has no initialize, in the same clean environment as
        // leg 1 - so the skill is served, as it is by default (D34).
        var perRequestToolsListBytes = Discover(server);

        return new ServerAnswers(fullNames.Length, readOnlyNames.Length, toolsListBytes, perRequestToolsListBytes);
    }

    /// <summary>
    /// Drives one initialize handshake and asserts the inventory it answers with, returning the names
    /// for any further assertion the caller wants to make, and the size of the tools/list response.
    /// </summary>
    (string[] Names, int ToolsListBytes) Handshake(ServerUnderTest server, IReadOnlyDictionary<string, string> environment, string[] expectedToolNames)
    {
        var responses = RunExchange(server, environment, InitializeRequests);

        var serverName = Result(responses, InitializeId)
            .GetProperty("serverInfo").GetProperty("name").GetString();
        Assert.True(serverName == ProductName,
            $"initialize returned serverInfo.name '{serverName}', expected '{ProductName}'");

        var toolNames = AssertToolNames(Result(responses, ToolsListId), expectedToolNames, InitializeRevision);
        AssertArgumentRefusal(Result(responses, ArgumentCheckId));

        Log.Information("Handshake OK on {Revision}: {Server} exposed {Count} tool(s){Mode}; tools/list was {Bytes} bytes",
            InitializeRevision,
            serverName,
            toolNames.Length,
            environment == null ? string.Empty : " with " + string.Join(", ", environment.Select(x => $"{x.Key}={x.Value}")),
            responses[ToolsListId].Bytes);

        return (toolNames, responses[ToolsListId].Bytes);
    }

    /// <summary>
    /// Drives the 2026-07-28 exchange - server/discover, tools/list, the same mis-cased tools/call and
    /// skills/list - and returns the size of the tools/list response.
    /// </summary>
    /// <remarks>
    /// On this revision there is no initialize: every request carries the protocol version, the
    /// client's capabilities and its identity in <c>_meta</c>, and server/discover is how a client
    /// learns what the server offers. It is the only revision Claude Code loads MCP skills over, so it
    /// is where the served skill (D34) is proven: the extension declared, the skill listed, and its
    /// manifest describing the repository's file byte for byte - which also proves the file survived
    /// into the native binary as the embedded resource the server reads. It is also the only revision
    /// with MCP tasks, so it is where the tasks extension <c>waitForAnalysis</c> runs under (D36) must
    /// be declared.
    /// </remarks>
    int Discover(ServerUnderTest server)
    {
        var responses = RunExchange(server, environment: null, PerRequestRequests);

        // The 2026-07-28 revision carries the server's identity in the result's _meta, not its body.
        var discover = Result(responses, InitializeId);
        var serverName = discover.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo")
            .GetProperty("name").GetString();
        Assert.True(serverName == ProductName,
            $"server/discover returned serverInfo.name '{serverName}', expected '{ProductName}'");

        var versions = discover.GetProperty("supportedVersions").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.True(versions.Contains(PerRequestRevision, StringComparer.Ordinal),
            $"server/discover supports [{string.Join(", ", versions)}], expected {PerRequestRevision} among them");

        var capabilities = discover.GetProperty("capabilities");
        Assert.True(
            capabilities.TryGetProperty("extensions", out var extensions) &&
            extensions.TryGetProperty("io.modelcontextprotocol/skills", out _),
            $"server/discover declared no io.modelcontextprotocol/skills extension: {capabilities}");
        Assert.True(extensions.TryGetProperty("io.modelcontextprotocol/tasks", out _),
            $"server/discover declared no io.modelcontextprotocol/tasks extension, which waitForAnalysis runs as a task under (D36): {capabilities}");
        Assert.True(capabilities.TryGetProperty("resources", out _),
            $"server/discover declared no resources capability, which the skills extension requires: {capabilities}");

        var toolNames = AssertToolNames(Result(responses, ToolsListId), ExpectedToolNames, PerRequestRevision);
        AssertArgumentRefusal(Result(responses, ArgumentCheckId));

        var skills = Result(responses, SkillsListId).GetProperty("skills").EnumerateArray().ToArray();
        Assert.True(skills.Length == 1, $"skills/list returned {skills.Length} skill(s), expected exactly {ServedSkillName}");

        var skill = skills[0];
        var uri = skill.GetProperty("uri").GetString();
        var name = skill.GetProperty("frontmatter").GetProperty("name").GetString();
        Assert.True(uri == ServedSkillUri && name == ServedSkillName,
            $"skills/list returned '{name}' at '{uri}', expected '{ServedSkillName}' at '{ServedSkillUri}'");

        var bytes = File.ReadAllBytes(ServedSkillFile);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        var files = skill.GetProperty("resources").EnumerateArray().ToArray();
        Assert.True(
            files.Length == 1 &&
            files[0].GetProperty("digest").GetString() == digest &&
            files[0].GetProperty("size").GetInt64() == bytes.Length,
            $"skills/list's manifest {skill.GetProperty("resources")} does not describe {ServedSkillFile} " +
            $"({bytes.Length} bytes, {digest}); the binary serves a different file than the repository holds");

        Log.Information("Discover OK on {Revision}: {Server} exposed {Count} tool(s) and the skill {Skill}; tools/list was {Bytes} bytes",
            PerRequestRevision, serverName, toolNames.Length, name, responses[ToolsListId].Bytes);

        return responses[ToolsListId].Bytes;
    }

    /// <summary>Asserts a tools/list result names exactly the expected tools, and returns them sorted.</summary>
    static string[] AssertToolNames(JsonElement result, string[] expectedToolNames, string revision)
    {
        var toolsElement = result.GetProperty("tools");
        Assert.True(toolsElement.ValueKind == JsonValueKind.Array,
            $"tools/list on {revision} returned a '{toolsElement.ValueKind}' for 'tools', expected an array");

        var toolNames = toolsElement.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        var expected = expectedToolNames.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        Assert.True(toolNames.SequenceEqual(expected, StringComparer.Ordinal),
            $"tools/list on {revision} returned [{string.Join(", ", toolNames)}], expected [{string.Join(", ", expected)}]");

        return toolNames;
    }

    /// <summary>
    /// D33 on the binary itself: a mis-cased argument is answered with the right spelling, as a tool
    /// error, instead of the SDK's unexplained "An error occurred invoking 'getRule'." It is refused
    /// before the tool runs, so this needs neither a token nor the network.
    /// </summary>
    static void AssertArgumentRefusal(JsonElement result)
    {
        var refusal = result.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.True(
            result.GetProperty("isError").GetBoolean() &&
            refusal?.Contains("'RuleKey' is spelled 'ruleKey'", StringComparison.Ordinal) == true,
            $"tools/call getRule with a mis-cased RuleKey answered '{refusal}', expected the argument-name refusal (D33)");
    }

    /// <summary>The <c>result</c> of one response, failing with the server's error when it answered one instead.</summary>
    static JsonElement Result(IReadOnlyDictionary<int, Answer> responses, int id)
    {
        var response = responses[id].Json;

        Assert.True(!response.TryGetProperty("error", out var error),
            $"Request {id} was answered with an error: {error}");

        return response.GetProperty("result");
    }

    // The ids the requests below use. server/discover takes initialize's id, because each exchange
    // opens with exactly one of the two.
    const int InitializeId = 1;
    const int ToolsListId = 2;
    const int ArgumentCheckId = 3;
    const int SkillsListId = 4;

    /// <summary>
    /// The initialize handshake, tools/list and the D33 call, on <see cref="InitializeRevision"/>.
    /// </summary>
    /// <remarks>
    /// The literal ids must stay in sync with the constants above; the JSON is written out verbatim
    /// rather than interpolated so it reads exactly as it goes on the wire.
    /// </remarks>
    static readonly string[] InitializeRequests =
    [
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}""",
        """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
        """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
        """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"getRule","arguments":{"RuleKey":"csharpsquid:S2259"}}}""",
    ];

    /// <summary>
    /// server/discover, tools/list, the D33 call and skills/list, on <see cref="PerRequestRevision"/>.
    /// </summary>
    /// <remarks>
    /// Every request carries the revision's three <c>_meta</c> keys; without the client capabilities
    /// the server answers -32602. The same literal-JSON rule as <see cref="InitializeRequests"/>.
    /// </remarks>
    static readonly string[] PerRequestRequests =
    [
        """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"getRule","arguments":{"RuleKey":"csharpsquid:S2259"},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":4,"method":"skills/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
    ];

    /// <summary>
    /// Spawns the server, writes <paramref name="requests"/> to its stdin and returns the responses
    /// keyed by JSON-RPC id, once every request that has an id is answered.
    /// </summary>
    /// <remarks>
    /// stdin is deliberately held open until every response has been read: the stdio transport
    /// tears down as soon as stdin hits EOF and drops whatever is still in flight, so closing
    /// stdin first loses responses. Responses are matched by id because the order is not
    /// guaranteed.
    /// </remarks>
    /// <param name="environment">
    /// Extra environment variables for the server process, layered on top of this process's own -
    /// which is how the read-only leg differs from the first one. Null inherits the environment
    /// unchanged.
    /// </param>
    IReadOnlyDictionary<int, Answer> RunExchange(ServerUnderTest server, IReadOnlyDictionary<string, string> environment, string[] requests)
    {
        // The ids to wait for: every request but a notification.
        var awaited = new List<int>();
        foreach (var request in requests)
        {
            using var document = JsonDocument.Parse(request);
            if (document.RootElement.TryGetProperty("id", out var id))
            {
                awaited.Add(id.GetInt32());
            }
        }

        var startInfo = new ProcessStartInfo
                        {
                            FileName = server.FileName,
                            Arguments = server.Arguments,
                            WorkingDirectory = server.WorkingDirectory,
                            UseShellExecute = false,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        };

        // ProcessStartInfo.Environment starts as a copy of this process's block, so assigning here
        // overrides one variable and leaves PATH and the rest intact. The skill switch is cleared
        // first, under both of its names (D34): the legs assert the default, which an ambient value
        // left over from a plugin-launched shell would otherwise decide.
        startInfo.Environment.Remove("SONARQUBE_MCP_SKILLS");
        startInfo.Environment.Remove("CLAUDE_PLUGIN_OPTION_SONARQUBE_MCP_SKILLS");

        foreach (var variable in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        var responses = new Dictionary<int, Answer>();
        var diagnostics = new List<string>();
        Exception readerFailure = null;

        using var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                return;
            }

            lock (diagnostics)
            {
                diagnostics.Add(e.Data);
            }
        };

        Log.Information("Starting {Executable} {Arguments}", server.FileName, server.Arguments);
        process.Start();
        process.BeginErrorReadLine();

        var reader = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value))
                    {
                        lock (responses)
                        {
                            responses[value] = new Answer(document.RootElement.Clone(), Encoding.UTF8.GetByteCount(line));
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                readerFailure = exception;
            }
        }) { IsBackground = true };
        reader.Start();

        try
        {
            foreach (var request in requests)
            {
                process.StandardInput.WriteLine(request);
                process.StandardInput.Flush();
            }

            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (responses)
                {
                    if (awaited.All(responses.ContainsKey))
                    {
                        break;
                    }
                }

                if (readerFailure != null)
                {
                    throw new InvalidOperationException(
                        $"Reading the server's stdout failed.{FormatDiagnostics(diagnostics)}", readerFailure);
                }

                if (process.HasExited && stopwatch.Elapsed > TimeSpan.FromSeconds(1))
                {
                    throw new InvalidOperationException(
                        $"The server exited with code {process.ExitCode} before answering." +
                        FormatDiagnostics(diagnostics));
                }

                Assert.True(stopwatch.Elapsed < SmokeTestTimeout,
                    $"Timed out after {SmokeTestTimeout.TotalSeconds:0} s waiting for responses to requests " +
                    $"{string.Join(", ", awaited)}.{FormatDiagnostics(diagnostics)}");

                Thread.Sleep(millisecondsTimeout: 25);
            }

            lock (responses)
            {
                return new Dictionary<int, Answer>(responses);
            }
        }
        finally
        {
            // Only now: EOF on stdin is the server's shutdown signal.
            TryCloseInput(process);

            if (!process.WaitForExit(milliseconds: 5000))
            {
                Log.Warning("Server did not exit after stdin was closed; killing it");
                process.Kill(entireProcessTree: true);
            }

            reader.Join(TimeSpan.FromSeconds(5));
        }
    }

    static void TryCloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The server may already have gone away.
        }
    }

    static string FormatDiagnostics(List<string> diagnostics)
    {
        lock (diagnostics)
        {
            return diagnostics.Count == 0
                ? string.Empty
                : Environment.NewLine + "Server stderr:" + Environment.NewLine + string.Join(Environment.NewLine, diagnostics);
        }
    }

    string ICreateGitHubRelease.Name => $"v{Version}";

    /// <summary>A version with a pre-release suffix (1.0.0-rc.1, 0.0.1-test) never gets marked "Latest".</summary>
    bool ICreateGitHubRelease.Prerelease => Version.Contains('-');

    IEnumerable<AbsolutePath> ICreateGitHubRelease.AssetFiles => ArchivesDirectory.GlobFiles("*.zip", "*.tar.gz");

    /// <summary>
    /// The release body is read from here rather than from CHANGELOG.md directly.
    /// </summary>
    /// <remarks>
    /// <c>ICreateGitHubRelease</c> builds the body with <c>ChangelogTasks.ExtractChangelogSectionNotes</c>,
    /// which only recognises <c>## </c> headings and stops a section at the first line that is not a
    /// bullet. Our changelog uses <c>#</c> headings (the format <c>ReleaseNotesParser</c> - the version
    /// authority - expects) and wraps its bullets over several lines, so pointed at CHANGELOG.md that
    /// helper finds nothing and the release ships with an empty body. <see cref="WriteReleaseNotes"/>
    /// rewrites the top section into the shape it does understand.
    /// </remarks>
    string IHasChangelog.ChangelogFile => ReleaseNotesFile;

    // Both actions run before the inherited release logic: actions are appended in call order.
    Target ICreateGitHubRelease.CreateGitHubRelease => _ => _
        .Executes(AssertReleaseTagMatchesChangelogVersion)
        .Executes(WriteReleaseNotes)
        .Inherit<ICreateGitHubRelease>();

    /// <summary>
    /// Rewrites the newest CHANGELOG.md section into <see cref="ReleaseNotesFile"/> as a
    /// <c>## version</c> heading followed by one single-line bullet per entry, which is the only
    /// shape <c>ExtractChangelogSectionNotes</c> reads back in full.
    /// </summary>
    void WriteReleaseNotes()
    {
        var bullets = new List<string>();

        foreach (var line in LatestReleaseNotes.Notes)
        {
            // A "- " line opens a new entry; every other line is the continuation of a wrapped one.
            // The leading prose paragraph has no bullet to continue, so it becomes an entry itself.
            if (line.StartsWith("- ", StringComparison.Ordinal) || bullets.Count == 0)
            {
                bullets.Add(line.StartsWith("- ", StringComparison.Ordinal) ? line[2..] : line);
            }
            else
            {
                bullets[^1] += " " + line;
            }
        }

        var lines = new List<string> { $"## {Version}" };
        lines.AddRange(bullets.Select(x => $"- {x}"));

        ReleaseNotesFile.Parent.CreateDirectory();
        ReleaseNotesFile.WriteAllLines(lines.ToArray());

        Log.Information("Wrote {Count} release note(s) to {File}", bullets.Count, ReleaseNotesFile);
    }

    /// <summary>
    /// In CI the git tag is what people see; CHANGELOG.md is what the build believes. If the two
    /// disagree the release would be named after one and contain the other, so fail loudly.
    /// </summary>
    void AssertReleaseTagMatchesChangelogVersion()
    {
        if (GitHubActions.Instance == null)
        {
            Log.Warning("Not running in GitHub Actions - skipping the release tag check");
            return;
        }

        var expected = $"v{Version}";
        var actual = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

        Assert.True(actual == expected,
            $"Refusing to publish: the workflow ran for ref '{actual}' but CHANGELOG.md says the version " +
            $"is {Version} (tag '{expected}'). Tag the commit that carries the matching CHANGELOG entry.");
    }
}