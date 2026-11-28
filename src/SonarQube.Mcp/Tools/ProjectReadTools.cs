using System.ComponentModel;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SonarQube.Mcp.Configuration;
using SonarQube.Mcp.Http;
using SonarQube.Mcp.Tools.Models;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// Finding your way around a SonarQube organization: which projects exist, what is in them, which
/// branches and pull requests have been analysed, and whether the quality gate passes.
/// </summary>
/// <remarks>
/// <para>
/// Every method is static: <see cref="SonarApiClient"/> and <see cref="SonarQubeMcpOptions"/> arrive
/// as plain parameters that the SDK binds from DI — it excludes anything
/// <c>IServiceProviderIsService</c> recognises, along with the <see cref="CancellationToken"/>, from
/// the generated schema. That avoids activating an instance per call and leaves each method directly
/// unit-testable with a stub client.
/// </para>
/// <para>
/// The class is sealed rather than <c>static</c> for one reason: C# forbids a static class as a type
/// argument (CS0718), and the registration is <c>WithTools&lt;ProjectReadTools&gt;(jsonOptions)</c> —
/// never <c>WithToolsFromAssembly()</c>, which is not AOT-safe (IL2026). The private constructor
/// keeps the type uninstantiable anyway.
/// </para>
/// <para>
/// Nothing here throws anything but <see cref="ModelContextProtocol.McpException"/>: every body runs
/// inside <see cref="ToolErrors.ExecuteAsync"/>.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class ProjectReadTools
{
    private ProjectReadTools()
    {
    }

    [McpServerTool(
        Name = "listProjects",
        Title = "List projects",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists the projects in the configured SonarQube organization, with the project key every other tool " +
        "takes as projectKey. Start here when the key is unknown: it is not the repository name, and guessing " +
        "it produces a 404. Pass query to match part of a key or name. Results are paginated — ask for page+1 " +
        "while hasMore is true.")]
    public static async Task<ProjectListResult> ListProjectsAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("Substring matched against project key and name. Omit to list every project in the organization.")]
        string? query = null,
        [Description(ParameterDescriptions.Page)]
        int? page = null,
        [Description(ParameterDescriptions.PageSize)]
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var organization = ToolDefaults.RequireOrganization(options);
        var paging = ToolDefaults.ResolvePaging(page, pageSize, options);

        var context = new ToolCallContext("listProjects");

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client
                .SearchComponentsAsync(organization, query, paging.Page, paging.PageSize, cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Projects(
                response,
                paging.Page,
                paging.PageSize,
                options.BaseUrlText,
                authenticated: options.Token is not null);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listComponents",
        Title = "List components",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists the files and directories SonarQube analysed in a project, each with its component key and its " +
        "project-relative path. Use it to turn a file you have on disk into the component key the measures and " +
        "coverage tools take, or to confirm that a file was analysed at all — a path SonarQube never saw is " +
        "the usual reason a measures call comes back with nothing. Results are paginated.")]
    public static async Task<ComponentListResult> ListComponentsAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description("Substring matched against component name and path, for example a file name.")]
        string? query = null,
        [Description("Which components to return: \"files\" (every file and test file in the project, the default), \"directories\" (the directories directly below the project), or \"all\" (every component).")]
        string? scope = null,
        [Description(ParameterDescriptions.Branch)]
        string? branch = null,
        [Description(ParameterDescriptions.PullRequest)]
        string? pullRequest = null,
        [Description(ParameterDescriptions.Page)]
        int? page = null,
        [Description(ParameterDescriptions.PageSize)]
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var selection = ToolDefaults.ResolveComponentScope(scope);
        var analysisScope = ToolDefaults.ResolveScope(branch, pullRequest);
        var paging = ToolDefaults.ResolvePaging(page, pageSize, options);

        var context = new ToolCallContext("listComponents", project);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.GetComponentsTreeAsync(
                    project,
                    selection.Strategy,
                    selection.Qualifiers,
                    query,
                    analysisScope.Branch,
                    analysisScope.PullRequest,
                    paging.Page,
                    paging.PageSize,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Components(response, paging.Page, paging.PageSize);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listBranches",
        Title = "List branches",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists the branches SonarQube has analysed for a project, with each branch's last analysis date and " +
        "issue counts, and which one is the main branch. Call it before passing branch to any other tool: a " +
        "branch that exists in git but has never been analysed is a 404 here, not an empty result. Not " +
        "paginated - SonarQube returns every analysed branch.")]
    public static async Task<BranchListResult> ListBranchesAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var context = new ToolCallContext("listBranches", project);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.ListBranchesAsync(project, cancellationToken).ConfigureAwait(false);

            return ResultMapper.Branches(response, project, options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listPullRequests",
        Title = "List pull requests",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [McpMeta(ResultBudget.MaxResultSizeChars, ResultBudget.ListPullRequests)]
    [Description(
        "Lists the pull requests SonarQube has analysed for a project, with each one's quality gate status and " +
        "new-code issue counts. Each entry's `key` is the value to pass back as pullRequest on the other " +
        "tools. This is the tool to call when reviewing a pull request: its issues and measures are about new " +
        "code only, which is what a gate judges. commitSha is the commit an entry's analysis ran on - compare it " +
        "with the checkout's git rev-parse HEAD - and analysisDate is when the scanner ran, not when its results " +
        "became readable, which getAnalysisStatus says. Not paginated - SonarQube returns every analysed pull " +
        "request.")]
    public static async Task<PullRequestListResult> ListPullRequestsAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var context = new ToolCallContext("listPullRequests", project);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.ListPullRequestsAsync(project, cancellationToken).ConfigureAwait(false);

            return ResultMapper.PullRequests(response, project, options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getQualityGateStatus",
        Title = "Get quality gate status",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads the quality gate verdict for a project, branch or pull request: OK, ERROR, or NONE when no gate " +
        "has been computed yet. failingConditions is the pre-filtered list of what is actually wrong, each with " +
        "the metric, the threshold and the measured value - that is the shortest path from \"the gate is red\" " +
        "to \"here is what to fix\". Most conditions apply to new code only (onNewCode), so a red gate on a " +
        "pull request is about the change, not about the project's history.")]
    public static async Task<QualityGateResult> GetQualityGateStatusAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description(ParameterDescriptions.Branch)]
        string? branch = null,
        [Description(ParameterDescriptions.PullRequest)]
        string? pullRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var scope = ToolDefaults.ResolveScope(branch, pullRequest);

        var context = new ToolCallContext("getQualityGateStatus", project);

        return await ToolErrors.ExecuteAsync(
                context,
                () => ReadQualityGateAsync(client, options, project, scope, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getAnalysisStatus",
        Title = "Get analysis status",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reports what SonarQube is doing with this project right now: analyses that are queued or running, " +
        "and the last one that finished, each with the branch or pull request it belongs to. It never waits: " +
        "after a push, waitForAnalysis waits for that commit. A scanner step going green only means the report " +
        "was uploaded - SonarQube processes it afterwards, and until it finishes getQualityGateStatus, " +
        "searchIssues and the measure tools all answer from the previous analysis without saying so. This is " +
        "also the only place a failed analysis and its error message are visible; a failed analysis leaves " +
        "stale numbers rather than " +
        "bad ones. A task names no commit - listPullRequests and listBranches report the one an analysis ran on - " +
        "and a finished task's analysisId names the analysis it produced. Unlike every other tool here the " +
        "answer changes between identical calls, so re-read it rather than caching it.")]
    public static async Task<AnalysisStatusResult> GetAnalysisStatusAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        var project = ToolDefaults.ResolveProject(projectKey, options);

        var context = new ToolCallContext("getAnalysisStatus", project, Component: null);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client
                .GetAnalysisTasksAsync(project, cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.AnalysisStatus(response, project, options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = ToolTasks.WaitForAnalysis,
        Title = "Wait for analysis",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Waits until SonarQube has processed the analysis of one commit on a branch or pull request, then " +
        "reports how it ended and, when it succeeded, the quality gate. Call it after a push with the pushed " +
        "commit instead of polling getAnalysisStatus. A client that runs MCP tasks gets a task and keeps " +
        "working while the server waits, up to 30 minutes; any other call stops waiting after 25 seconds, " +
        "with done=false and what it saw when the analysis has not finished - call again then. A failed " +
        "analysis ends the wait with SonarQube's error message.")]
    public static async Task<AnalysisWaitResult> WaitForAnalysisAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        TimeProvider timeProvider,
        RequestContext<CallToolRequestParams>? request,
        [Description("The commit SHA the CI analyses, as git rev-parse HEAD prints it, or at least its first 7 hex characters. Not a branch name or HEAD.")]
        string commit,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description(ParameterDescriptions.Branch)]
        string? branch = null,
        [Description(ParameterDescriptions.PullRequest)]
        string? pullRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var sha = ToolDefaults.ResolveCommit(commit);
        var project = ToolDefaults.ResolveProject(projectKey, options);
        var scope = ToolDefaults.ResolveScope(branch, pullRequest);

        // D36: a task may wait long, because the client polls it and can cancel it; a call that holds
        // the client's request open waits briefly and says what it saw.
        var bound = ToolTasks.RunsAsTask(request) ? AnalysisWait.TaskBound : AnalysisWait.SynchronousBound;

        var call = new ToolCallContext(ToolTasks.WaitForAnalysis, project);

        return await ToolErrors.ExecuteAsync(call, async () =>
        {
            var outcome = await AnalysisWait
                .WaitAsync(client, project, scope, sha, bound, timeProvider, cancellationToken)
                .ConfigureAwait(false);

            QualityGateResult? gate = null;
            string? gateUnread = null;

            if (outcome.State == AnalysisWait.Analysed)
            {
                try
                {
                    gate = await ReadQualityGateAsync(client, options, project, scope, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (FollowUpFailure.IsUnreadableExtra(failure, cancellationToken))
                {
                    // D38: the finished wait is the answer, possibly after many minutes, and the gate an
                    // extra beside it that getQualityGateStatus reads on its own.
                    gateUnread = FollowUpFailure.Describe(failure);
                }
            }

            return ResultMapper.WaitedAnalysis(outcome, sha, project, scope, gate, options.BaseUrlText, gateUnread);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a scope's quality gate: the one way both <c>getQualityGateStatus</c> and a finished
    /// <c>waitForAnalysis</c> read it.
    /// </summary>
    private static async Task<QualityGateResult> ReadQualityGateAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        string project,
        AnalysisScope scope,
        CancellationToken cancellationToken)
    {
        var gate = await client
            .GetQualityGateAsync(project, scope.Branch, scope.PullRequest, cancellationToken)
            .ConfigureAwait(false);

        return ResultMapper.QualityGate(gate, project, scope, options.BaseUrlText);
    }
}
