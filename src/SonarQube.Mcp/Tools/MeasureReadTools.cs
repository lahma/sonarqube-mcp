using System.ComponentModel;

using ModelContextProtocol.Server;

using SonarQube.Mcp.Configuration;
using SonarQube.Mcp.Http;
using SonarQube.Mcp.Tools.Models;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// The numbers: measures for a component, measures across a subtree, their history, the metric
/// catalogue, per-line coverage, and where a file's duplicated code is repeated.
/// </summary>
/// <remarks>
/// <para>
/// Every method is static, with the client and the options bound from DI and excluded from the
/// generated schema. The class is sealed rather than <c>static</c> so it can be a type argument to
/// <c>WithTools&lt;T&gt;</c>; the private constructor keeps it uninstantiable.
/// </para>
/// <para>
/// Three traps are handled here rather than left to the caller: a metric with no data is omitted
/// from the response rather than returned as zero, new-code values never appear under <c>value</c>,
/// and a <c>*_rating</c> arrives as <c>"1.0"</c> when it means <c>A</c>. All three are corrected in
/// the mapper, and the tool descriptions say so.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class MeasureReadTools
{
    /// <summary>
    /// <c>periods</c> is what carries new-code values. The plural matters: <c>period</c> is a 400.
    /// </summary>
    private static readonly string[] MeasureAdditionalFields = ["periods"];

    private MeasureReadTools()
    {
    }

    [McpServerTool(
        Name = "getComponentMeasures",
        Title = "Get measures",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads named metrics for one project, directory or file — coverage, duplication, lines of code, " +
        "ratings, issue counts. Two things to read carefully: missingMetrics lists what came back with no data " +
        "at all, and absent is NOT zero (a missing coverage means coverage is not measured, not that it is 0%); " +
        "and newCodeValue is the value within the new-code period (newCodePeriod on a branch; a pull request's " +
        "new code is its diff), which is where every new_* metric's number lives. Rating metrics are returned " +
        "as their letter A-E, not as the 1.0-5.0 the API sends. Call listMetrics to find metric keys.")]
    public static async Task<MeasuresResult> GetComponentMeasuresAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("Metric keys to read, for example [\"coverage\",\"duplicated_lines_density\",\"sqale_rating\"]. At most 25. Call listMetrics to find them.")]
        string[] metricKeys,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description("File or directory to measure: " + ParameterDescriptions.ComponentForms + ". Omit for the whole project.")]
        string? component = null,
        [Description(ParameterDescriptions.Branch)]
        string? branch = null,
        [Description(ParameterDescriptions.PullRequest)]
        string? pullRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var componentKey = ToolDefaults.ResolveComponent(component, project);
        var metrics = ToolDefaults.RequireMetricKeys(metricKeys, ToolDefaults.MaxComponentMetricKeys);
        var scope = ToolDefaults.ResolveScope(branch, pullRequest);

        var context = new ToolCallContext("getComponentMeasures", project, componentKey, PullRequest: scope.PullRequest);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.GetComponentMeasuresAsync(
                    componentKey,
                    metrics,
                    MeasureAdditionalFields,
                    scope.Branch,
                    scope.PullRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Measures(response, metrics, project, scope, options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listComponentMeasures",
        Title = "List measures by component",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [McpMeta(ResultBudget.MaxResultSizeChars, ResultBudget.ListComponentMeasures)]
    [Description(
        "Reads metrics for every component under a project or directory, one row per file — this is how to " +
        "answer \"which files are worst?\". Pass sortByMetric with the metric to rank by. ascending=false " +
        "(the default) puts the LARGEST values first, which is the worst end for uncovered_lines, complexity " +
        "or duplicated_lines_density and the BEST end for coverage — rank by coverage with ascending=true. " +
        "Components with no value for the sort metric are excluded rather than ranked first, so an empty page " +
        "means nothing under this scope measures it. At most 15 metricKeys here, which is the API's own limit. " +
        "Each row's values and newCodeValues map a metric key to its value; a metric in neither was not " +
        "measured on that component. Results are paginated.")]
    public static async Task<ComponentMeasuresResult> ListComponentMeasuresAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("Metric keys to read for each component, for example [\"ncloc\",\"coverage\"]. At most 15 - the API rejects more. Call listMetrics to find them.")]
        string[] metricKeys,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description("Subtree to walk: a project-relative directory (src/Core) or a component key. Omit for the whole project.")]
        string? component = null,
        [Description("Which components to return: \"files\" (every file and test file, the default), \"directories\" (the directories directly below the component), or \"all\".")]
        string? scope = null,
        [Description("A metric key to rank by, for example \"coverage\" or \"complexity\". Components with no value for it are excluded rather than ranked first.")]
        string? sortByMetric = null,
        [Description("Sort ascending. Defaults to false, which puts the largest values first: the worst end for uncovered_lines, complexity, ncloc and duplicated_lines_density, and the best end for coverage and every other higher-is-better metric. Pass true when ranking by coverage.")]
        bool ascending = false,
        [Description("Substring matched against component name and path.")]
        string? query = null,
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
        var componentKey = ToolDefaults.ResolveComponent(component, project);
        var metrics = ToolDefaults.RequireMetricKeys(metricKeys, ToolDefaults.MaxTreeMetricKeys);
        var selection = ToolDefaults.ResolveComponentScope(scope);
        var analysisScope = ToolDefaults.ResolveScope(branch, pullRequest);
        var paging = ToolDefaults.ResolvePaging(page, pageSize, options);

        // Normalised once and handed to both halves of the call, so the two cannot disagree: the
        // client sends the three sort parameters only when this is non-blank, and the mapper has to
        // know whether metricSortFilter=withMeasuresOnly was in play before it can read an empty
        // page as a statement about one metric rather than about all of them.
        var rankBy = string.IsNullOrWhiteSpace(sortByMetric) ? null : sortByMetric.Trim();

        var context = new ToolCallContext(
            "listComponentMeasures", project, componentKey, PullRequest: analysisScope.PullRequest);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.GetComponentTreeMeasuresAsync(
                    componentKey,
                    metrics,
                    selection.Strategy,
                    selection.Qualifiers,
                    query,
                    rankBy,
                    ascending,
                    MeasureAdditionalFields,
                    analysisScope.Branch,
                    analysisScope.PullRequest,
                    paging.Page,
                    paging.PageSize,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.TreeMeasures(response, metrics, rankBy, analysisScope, paging.Page, paging.PageSize);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getMeasuresHistory",
        Title = "Get measures history",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads how metrics changed over a project's analysis history — one time series per metric, oldest " +
        "first. Use it to answer whether something is getting better or worse rather than what it is now. A " +
        "point with no value is an analysis where the metric had no data, which is a gap and not a zero. " +
        "totalCount counts analyses, not measures, because the paging is over the analysis history that every " +
        "metric shares.")]
    public static async Task<MeasuresHistoryResult> GetMeasuresHistoryAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("Metric keys to chart, for example [\"coverage\",\"ncloc\"]. Call listMetrics to find them.")]
        string[] metrics,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description("File or directory to chart: " + ParameterDescriptions.ComponentForms + ". Omit for the whole project.")]
        string? component = null,
        [Description("Only analyses on or after this date: YYYY-MM-DD or a full ISO datetime.")]
        string? from = null,
        [Description("Only analyses on or before this date: YYYY-MM-DD or a full ISO datetime.")]
        string? to = null,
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
        var componentKey = ToolDefaults.ResolveComponent(component, project);

        // The API parameter really is `metrics` here, not `metricKeys`, so the tool's parameter is
        // spelled the same way and the error message has to name that spelling.
        var metricKeys = ToolDefaults.RequireMetricKeys(
            metrics, ToolDefaults.MaxComponentMetricKeys, parameterName: "metrics");

        var scope = ToolDefaults.ResolveScope(branch, pullRequest);
        var paging = ToolDefaults.ResolvePaging(page, pageSize, options);

        var context = new ToolCallContext("getMeasuresHistory", project, componentKey, PullRequest: scope.PullRequest);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.SearchMeasuresHistoryAsync(
                    componentKey,
                    metricKeys,
                    from,
                    to,
                    scope.Branch,
                    scope.PullRequest,
                    paging.Page,
                    paging.PageSize,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.History(response, componentKey, paging.Page, paging.PageSize);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listMetrics",
        Title = "List metrics",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists the metric keys this SonarQube instance knows, with what each one measures and whether higher is " +
        "better. Call it before the measures tools rather than guessing a key: a key that does not exist is not " +
        "an error, it is a silently missing measure. Filter with query (matched against key, name and " +
        "description) or domain. Metrics whose values are multi-kilobyte per-line blobs are left out unless " +
        "includeDataMetrics is set, and the note says how many. Not paginated — one call returns the catalogue.")]
    public static async Task<MetricListResult> ListMetricsAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("Substring matched against metric key, name and description, for example \"coverage\" or \"duplication\".")]
        string? query = null,
        [Description("Only metrics in this domain, for example \"Coverage\", \"Issues\", \"Duplications\", \"Size\", \"Maintainability\".")]
        string? domain = null,
        [Description("Include DATA and DISTRIB metrics, whose values are large per-line blobs. Defaults to false.")]
        bool includeDataMetrics = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        var context = new ToolCallContext("listMetrics");

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            // One call for the whole catalogue: it is about 150 definitions, and fetching it whole is
            // what lets the filter be a substring match rather than the API's non-existent `q`.
            var response = await client
                .SearchMetricsAsync(page: null, pageSize: SonarApiClient.MaxPageSize, cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Metrics(response, query, domain, includeDataMetrics);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getFileCoverage",
        Title = "Get file coverage",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [McpMeta(ResultBudget.MaxResultSizeChars, ResultBudget.GetFileCoverage)]
    [Description(
        "Reads one file's per-line coverage: which lines tests never executed, which ran with only some of " +
        "their branches taken, which are inside the new-code period and which are duplicated. This is the one " +
        "thing SonarQube knows that a checkout does not, and it turns \"coverage is too low\" into a list of " +
        "lines to write tests for. The source text is never returned — read the file from disk. The line " +
        "lists carry the answer; lines adds what they cannot, the branch counts of branching lines and, with " +
        "onlyUncovered=false, the hit count of every covered line. An empty result with no coverage data at " +
        "all is reported in the note rather than read as full coverage.")]
    public static async Task<FileCoverageResult> GetFileCoverageAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("File to read: " + ParameterDescriptions.ComponentForms + ".")]
        string component,
        [Description(ParameterDescriptions.ProjectKey)]
        string? projectKey = null,
        [Description("First line to read, 1-based. Defaults to 1.")]
        int? from = null,
        [Description("Last line to read, inclusive. Defaults to from plus the server's line cap (SONARQUBE_MCP_MAX_SOURCE_LINES, 2000 lines).")]
        int? to = null,
        [Description("Defaults to true, which keeps lines to the uncovered and partially covered lines; false adds every covered line with its hit count.")]
        bool onlyUncovered = true,
        [Description(ParameterDescriptions.Branch)]
        string? branch = null,
        [Description(ParameterDescriptions.PullRequest)]
        string? pullRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var project = ToolDefaults.ResolveProject(projectKey, options);
        var componentKey = ToolDefaults.ResolveComponent(component, project);
        var range = ToolDefaults.ResolveLineRange(from, to, options);
        var scope = ToolDefaults.ResolveScope(branch, pullRequest);

        var context = new ToolCallContext("getFileCoverage", project, componentKey, PullRequest: scope.PullRequest);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.GetSourceLinesAsync(
                    componentKey,
                    range.From,
                    range.To,
                    scope.Branch,
                    scope.PullRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Coverage(
                response,
                componentKey,
                project,
                range.From,
                range.To,
                onlyUncovered,
                scope,
                options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getDuplications",
        Title = "Get duplications",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads where one file's duplicated code is repeated, which getFileCoverage's duplicatedLines does not " +
        "say: what to factor out when a duplicated-lines gate condition fails. Each duplication is code " +
        "SonarQube found more than once: blocks are this file's line ranges (from-to, inclusive; two or more " +
        "when the file repeats itself), copies the same code in other files, by path. Read both sides from " +
        "disk. An empty list means SonarQube found no duplication in this file. On a pull request only the " +
        "files it changed have duplication data, and any other file is a 404. At most 100 copies are listed; " +
        "moreCopies counts the rest.")]
    public static async Task<DuplicationsResult> GetDuplicationsAsync(
        SonarApiClient client,
        SonarQubeMcpOptions options,
        [Description("File to read: " + ParameterDescriptions.ComponentForms + ".")]
        string component,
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
        var componentKey = ToolDefaults.ResolveComponent(component, project);
        var scope = ToolDefaults.ResolveScope(branch, pullRequest);

        var context = new ToolCallContext("getDuplications", project, componentKey, PullRequest: scope.PullRequest);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var response = await client.GetDuplicationsAsync(
                    componentKey,
                    scope.Branch,
                    scope.PullRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Duplications(response, componentKey, project, scope, options.BaseUrlText);
        }, cancellationToken).ConfigureAwait(false);
    }
}
