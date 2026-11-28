namespace SonarQube.Mcp.Tools;

/// <summary>
/// The parameter descriptions several tools share, each written once (D35).
/// </summary>
/// <remarks>
/// <para>
/// A parameter description is sent in <c>tools/list</c> once per tool that has the parameter, so a
/// sentence on <c>projectKey</c> is paid fourteen times in every session. What the shared parameters
/// mean everywhere — that a project key is the <c>id</c> in a project URL, that <c>branch</c> and
/// <c>pullRequest</c> exclude each other and omitting both reads the main branch, that a pull request
/// is the SCM number as a string — is said once, in <see cref="ServerInstructions"/>. These texts say
/// only what the model needs while it is filling in that one argument.
/// </para>
/// <para>
/// A tool whose parameter means something else keeps a text of its own: <c>getIssue</c>'s
/// <c>projectKey</c> is required with a scope, and <c>getIssueChangelog</c>'s only builds a link.
/// </para>
/// </remarks>
internal static class ParameterDescriptions
{
    /// <summary>The project key, on every tool that reads one project.</summary>
    internal const string ProjectKey = "Sonar project key; defaults to SONARQUBE_MCP_DEFAULT_PROJECT.";

    /// <summary>The branch scope.</summary>
    internal const string Branch = "Analysed branch, as listBranches names it.";

    /// <summary>The pull request scope.</summary>
    internal const string PullRequest = "Pull request, as the SCM number in a string (\"3266\").";

    /// <summary>The page of a paginated tool.</summary>
    internal const string Page = "1-based page number. Defaults to 1.";

    /// <summary>The page size of a paginated tool.</summary>
    internal const string PageSize = "Page size: 1-100 unless SONARQUBE_MCP_MAX_PAGE_SIZE raises the ceiling. Defaults to 50.";

    /// <summary>The key of one issue.</summary>
    internal const string IssueKey = "The issue key, as searchIssues reports it.";

    /// <summary>The key of one security hotspot.</summary>
    internal const string HotspotKey = "The hotspot key, as searchHotspots reports it.";

    /// <summary>The two spellings every <c>component</c> argument accepts (D21), for composing its text.</summary>
    internal const string ComponentForms = "a project-relative path (src/Widget.cs) or a component key";

    /// <summary>The file or directory an issue search or summary is narrowed to.</summary>
    internal const string IssueComponent = "File or directory to narrow to: " + ComponentForms + ".";

    // The issue filters searchIssues and summarizeIssues share. Both narrow the same set of issues
    // before listing or counting it, so the texts are the same for both.

    /// <summary>The issue-status filter.</summary>
    internal const string IssueStatuses =
        "OPEN, CONFIRMED, FALSE_POSITIVE, ACCEPTED or FIXED. Defaults to OPEN,CONFIRMED, the outstanding work.";

    /// <summary>The impact-severity filter.</summary>
    internal const string ImpactSeverities = "INFO, LOW, MEDIUM, HIGH or BLOCKER.";

    /// <summary>The software-quality filter.</summary>
    internal const string ImpactSoftwareQualities = "MAINTAINABILITY, RELIABILITY or SECURITY.";

    /// <summary>The rule filter.</summary>
    internal const string Rules = "Rule keys, spelled repository:rule (csharpsquid:S2259).";

    /// <summary>The tag filter.</summary>
    internal const string Tags = "Issue tags, for example cwe or performance.";

    /// <summary>The language filter.</summary>
    internal const string Languages = "Language keys, for example cs, java, js, py.";

    /// <summary>The assignee filter.</summary>
    internal const string Assignees = "Assignee logins; __me__ is the token's own account.";

    /// <summary>The SCM-author filter.</summary>
    internal const string Authors =
        "SCM authors: the commit identity that wrote the line, usually an email, not a SonarQube login. Needs a token.";

    /// <summary>The creation-date filter.</summary>
    internal const string CreatedAfter =
        "Only issues created on or after this date: YYYY-MM-DD or an ISO datetime. Excludes createdInLast.";

    /// <summary>The creation-window filter.</summary>
    internal const string CreatedInLast =
        "Only issues created within this window ending now: 7d, 2w, 1m or 1y. Excludes createdAfter.";

    /// <summary>The new-code filter.</summary>
    internal const string InNewCodePeriod = "Only issues on code in the new-code period, the code a quality gate judges.";

    /// <summary>The fixable-by-agent filter.</summary>
    internal const string FixableByAgent =
        "true keeps only the issues SonarQube classifies, undocumented, as fixable by an AI agent; false is the same as omitting it.";
}
