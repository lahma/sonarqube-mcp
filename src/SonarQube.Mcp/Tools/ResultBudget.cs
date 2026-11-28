namespace SonarQube.Mcp.Tools;

/// <summary>
/// The result budget (D35): how large a tool result may grow before a client stops showing it to
/// the model inline, and the bound the tools that can outgrow that declare.
/// </summary>
/// <remarks>
/// <para>
/// Claude Code writes a successful text result longer than <see cref="InlineLimit"/> characters to a
/// file and hands the model the path instead, unless the tool's <c>tools/list</c> entry raises its
/// own threshold with <c>_meta["anthropic/maxResultSizeChars"]</c>, up to 500,000. This server's
/// results are single-line JSON, so a model reading such a file sees one line that no reader shows
/// whole: a result past the limit is as good as lost.
/// </para>
/// <para>
/// So every read tool stays under the limit, with margin, at its default arguments. At its default
/// ceiling (100 rows, 15 metrics, the 2,000-line coverage window) a tool either stays under it as
/// well or declares the bound below, computed from the result's shape: rows, times an allowance of
/// one and a half times the largest row measured live on 2026-11-28, plus <see cref="Envelope"/>.
/// The measurement is the larger of the text block and the serialised <c>structuredContent</c>,
/// because Claude Code hands the model the second. A user who raises
/// <c>SONARQUBE_MCP_MAX_PAGE_SIZE</c> or <c>SONARQUBE_MCP_MAX_SOURCE_LINES</c> past the defaults
/// can raise a result past its bound, and then gets the file.
/// </para>
/// </remarks>
internal static class ResultBudget
{
    /// <summary>The <c>_meta</c> key Claude Code reads a tool's own inline threshold from.</summary>
    internal const string MaxResultSizeChars = "anthropic/maxResultSizeChars";

    /// <summary>Claude Code's inline threshold for a tool that declares none.</summary>
    internal const int InlineLimit = 50_000;

    /// <summary>
    /// The paging envelope, a note and a <c>missingMetrics</c> list of fifteen keys: what a result
    /// carries beside its rows.
    /// </summary>
    internal const int Envelope = 1_000;

    /// <summary>
    /// searchIssues at 100 issues: the largest of 300 rows measured on 2026-11-28 was 829 characters,
    /// and 100 of them made 71,581.
    /// </summary>
    internal const int SearchIssues = (100 * 1_250) + Envelope;

    /// <summary>
    /// listComponentMeasures at 100 components and 15 metrics: the largest row was 620 characters (a
    /// Java path, measured twice in the row), and 100 of them made 54,607.
    /// </summary>
    internal const int ListComponentMeasures = (100 * 950) + Envelope;

    /// <summary>
    /// listPullRequests has no paging: SonarQube lists every pull request it still keeps, so the size
    /// follows the project's activity. The bound holds 150 rows, about twice the 78 quartznet kept on
    /// 2026-11-28, whose largest row was 561 characters.
    /// </summary>
    internal const int ListPullRequests = (150 * 850) + Envelope;

    /// <summary>
    /// getFileCoverage over the 2,000-line window with <c>onlyUncovered=false</c>, at its largest:
    /// every line covered and branching, an entry of at most 67 characters (with hit counts under a
    /// million), and three line lists — partially covered, new, duplicated — of at most five
    /// characters a line. A real file is far smaller: 1,111 lines of Java measured 7,288.
    /// </summary>
    internal const int GetFileCoverage = (2_000 * 67) + (3 * 2_000 * 5) + Envelope;
}
