using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// Which tool calls may run as MCP tasks (D36), and how a tool learns that it is running as one.
/// </summary>
/// <remarks>
/// <para>
/// The tasks extension (<c>io.modelcontextprotocol/tasks</c>) answers a <c>tools/call</c> with a task
/// the client polls through <c>tasks/get</c>, instead of holding the request open. It does so only
/// when the call's execution mode is not synchronous <em>and</em> the client declared the extension
/// on a protocol revision that has it (2026-07-28 or later); that second half is the SDK's decision,
/// and this server never repeats it.
/// </para>
/// <para>
/// The SDK's default makes every tool task-capable. Here only <c>waitForAnalysis</c> is: every other
/// tool answers in one round trip, and as a task it would cost the client a store write and a poll to
/// learn what one response would have said.
/// </para>
/// </remarks>
internal static class ToolTasks
{
    /// <summary>The one tool that may run as a task.</summary>
    internal const string WaitForAnalysis = "waitForAnalysis";

    /// <summary>
    /// How often a client is told to poll <c>tasks/get</c>: Claude Code's own default. A poll is
    /// answered from memory and costs no SonarQube request and no model turn, so the only thing a
    /// longer interval would buy is a later answer.
    /// </summary>
    internal const long PollIntervalMs = 2_000;

    /// <summary>
    /// How long a task is kept: the longest wait plus as long again for the client to collect the
    /// result. Without a limit the store would keep every task until the process exits, and a stdio
    /// server can live for days.
    /// </summary>
    internal static readonly TimeSpan TimeToLive = AnalysisWait.TaskBound + AnalysisWait.TaskBound;

    /// <summary>
    /// The <see cref="MessageContext.Items"/> key under which <see cref="SelectExecutionMode"/> leaves
    /// the context a call arrived with.
    /// </summary>
    private const string ArrivedWithKey = "sonarqube-mcp/tasks/arrived-with";

    /// <summary>The store the tasks extension keeps its tasks in.</summary>
    internal static InMemoryMcpTaskStore CreateStore() => new()
    {
        DefaultPollIntervalMs = PollIntervalMs,
        DefaultTimeToLive = TimeToLive,
    };

    /// <summary>
    /// The tasks extension's per-call choice: <see cref="McpTaskExecutionMode.Optional"/> for
    /// <c>waitForAnalysis</c>, synchronous for everything else — and for a <c>waitForAnalysis</c> call
    /// D33's argument check refuses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The argument check is an ordinary call-tool filter, and for a task those run in the background
    /// once the task exists, so a misspelled argument would reach the caller only at its first poll.
    /// Kept synchronous, the refusal is the call's own answer. (The SDK's way to run a filter before
    /// the task is made is experimental, MCPEXP002; this selector is not.)
    /// </para>
    /// <para>
    /// It also records the context the call arrived with, which is how <see cref="RunsAsTask"/>
    /// answers later. The selector runs inside the extension's filter, before it decides, on the
    /// context the request came in on.
    /// </para>
    /// </remarks>
    internal static McpTaskExecutionMode SelectExecutionMode(RequestContext<CallToolRequestParams> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.Equals(context.Params?.Name, WaitForAnalysis, StringComparison.Ordinal)
            || ToolArgumentNames.Refusal(context) is not null)
        {
            return McpTaskExecutionMode.Synchronous;
        }

        context.Items[ArrivedWithKey] = context;
        return McpTaskExecutionMode.Optional;
    }

    /// <summary>
    /// Whether the tool call this context belongs to runs as a task, with a client polling for its
    /// result, rather than inside the client's open request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SDK exposes no flag for it, and copying its rule (protocol revision plus client opt-in)
    /// would fork a decision the extension makes. What it does expose is the consequence: a task runs
    /// on a context of its own — its own DI scope, and a server facade that routes requests to the
    /// client through the task — while a synchronous call runs on the context it arrived with. So the
    /// call is a task exactly when the context the tool sees is not the one
    /// <see cref="SelectExecutionMode"/> recorded.
    /// </para>
    /// <para>
    /// Every way this can be wrong errs towards "synchronous", which only shortens a wait. No context
    /// (a direct call from a test) and no recorded context (a tool the selector never saw) both answer
    /// <see langword="false"/>.
    /// </para>
    /// </remarks>
    internal static bool RunsAsTask(RequestContext<CallToolRequestParams>? context) =>
        context is not null
        && context.Items.TryGetValue(ArrivedWithKey, out var arrivedWith)
        && arrivedWith is not null
        && !ReferenceEquals(arrivedWith, context);

    /// <summary>
    /// The call-tool filter that ends a task whose call throws, with a tool error, instead of leaving it
    /// <c>working</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ModelContextProtocol.Extensions.Tasks 2.4.0 records most failures of a task's call as a completed
    /// result with <c>isError</c>, but it catches an <see cref="McpProtocolException"/> and records
    /// nothing: the task stays <c>working</c> until its time-to-live, and the client polls it for an
    /// hour. Synchronously that exception is the call's JSON-RPC error, which is right, so this filter
    /// changes nothing outside a task. Inside one it answers any exception but a cancellation — which
    /// is how <c>tasks/cancel</c> ends a task — with the error a client can read.
    /// </para>
    /// <para>
    /// No call of this server throws one, by rule: a tool throws <see cref="McpException"/> through
    /// <c>ToolErrors</c>, never <see cref="McpProtocolException"/>, and a wrongly typed argument fails in
    /// the SDK's binding with an exception the extension does record. The filter is the safety net
    /// behind the rule, and costs nothing on the path that does not fail.
    /// </para>
    /// </remarks>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> EndFailedTasks(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            try
            {
                return await next(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && RunsAsTask(context))
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content =
                    [
                        new TextContentBlock
                        {
                            Text = context.Params?.Name + " failed while it ran as a task: " + exception.Message,
                        },
                    ],
                };
            }
        };
}
