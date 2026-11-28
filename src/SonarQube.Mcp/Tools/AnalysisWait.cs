using System.Runtime.ExceptionServices;

using SonarQube.Mcp.Http;
using SonarQube.Mcp.Http.Models;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// What one look at SonarQube showed about the scope a wait is for.
/// </summary>
internal sealed record AnalysisObservation
{
    /// <summary>
    /// Whether SonarQube lists the scope at all. A branch or a pull request is listed only once an
    /// analysis of it has been processed.
    /// </summary>
    public bool ScopeFound { get; init; }

    /// <summary>The commit the scope's last processed analysis ran on.</summary>
    public string? CommitSha { get; init; }

    /// <summary>When the scanner ran that analysis — not when its results became readable.</summary>
    public DateTimeOffset? AnalysisDate { get; init; }

    /// <summary>The scope's Compute Engine tasks that are queued or running, oldest first.</summary>
    public IReadOnlyList<CeTaskDto> Pending { get; init; } = [];

    /// <summary>
    /// The project's last finished task when it belongs to this scope. <c>ce/component</c> reports
    /// only the project's latest, so a later task of another scope hides this one.
    /// </summary>
    public CeTaskDto? LastTask { get; init; }
}

/// <summary>How a wait ended: its state, what it last saw, and how long it took.</summary>
/// <param name="State">One of the <see cref="AnalysisWait"/> state constants.</param>
/// <param name="Last">The last observation.</param>
/// <param name="Waited">The time from the first read to the last, on the wait's clock.</param>
internal sealed record AnalysisWaitOutcome(string State, AnalysisObservation Last, TimeSpan Waited);

/// <summary>
/// Waits, by polling, until SonarQube has processed the analysis of one commit on one branch or pull
/// request (D36).
/// </summary>
/// <remarks>
/// <para>
/// No endpoint answers "is commit X analysed" directly. <c>ce/component</c> carries the queue and the
/// project's last finished task, with each task's scope but no commit; <c>project_branches/list</c> and
/// <c>project_pull_requests/list</c> carry each scope's analysed <c>commit.sha</c>, and a scope's
/// commit can only be the new one once the Compute Engine has processed that commit's report, because
/// that is when the analysis comes to exist. So the analysis is done when the scope's commit is the
/// one waited for, no task for the scope is queued or running, and the scope's last finished task, if
/// <c>ce/component</c> still shows it, did not fail.
/// </para>
/// <para>
/// A failed or cancelled task ends the wait as a failure only when it can be pinned on this wait: it
/// was seen queued or running during it, or it finished after the wait began. A failure from before
/// may be an earlier push's, and the commit being waited for may not have been uploaded yet.
/// </para>
/// <para>
/// The reads go through the shared client, so they are authenticated and retried like any other. A
/// look SonarQube does not answer — a server error or a <c>429</c> that outlasted the retries, a
/// timeout, the network — is one missed poll (D38): the next poll reads again, and only a wait in
/// which no look was answered at all ends, with the last such failure. A refusal is an answer, and
/// ends the wait with its error.
/// </para>
/// </remarks>
internal static class AnalysisWait
{
    /// <summary>The commit's analysis finished and its results are what the other tools now read.</summary>
    internal const string Analysed = "ANALYSED";

    /// <summary>The scope's analysis failed or was cancelled, so it still shows its previous one.</summary>
    internal const string Failed = "FAILED";

    /// <summary>A task for the scope is still queued or running.</summary>
    internal const string Analysing = "ANALYSING";

    /// <summary>The scope's analysed commit is another one, and nothing is queued for it.</summary>
    internal const string NotAnalysed = "NOT_ANALYSED";

    /// <summary>
    /// How long a task waits: thirty minutes. An agent calls the tool straight after a push, so the wait
    /// covers the CI run before the scanner uploads anything — the build and the tests — and the
    /// Compute Engine after it, which took 3-9 s in live samples. Half an hour covers a typical
    /// pipeline with room to spare; an analysis that has not appeared by then is more likely a failed
    /// pipeline or the wrong scope than a slow one, which the result says, and a client can call again.
    /// </summary>
    internal static readonly TimeSpan TaskBound = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a call that is not a task waits: 25 seconds. Well inside the 60-second request timeout
    /// MCP clients commonly apply, and inside the two minutes after which Claude Code moves a call to
    /// the background, yet long enough for the Compute Engine to process a report that was uploaded
    /// just before the call.
    /// </summary>
    internal static readonly TimeSpan SynchronousBound = TimeSpan.FromSeconds(25);

    /// <summary>The pause after the first read.</summary>
    internal static readonly TimeSpan FirstPollDelay = TimeSpan.FromSeconds(10);

    /// <summary>The longest pause between reads: each pause is a quarter longer than the last, up to this.</summary>
    internal static readonly TimeSpan MaxPollDelay = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Polls until the commit's analysis on the scope has finished, failed, or <paramref name="bound"/>
    /// has passed.
    /// </summary>
    /// <param name="client">The SonarQube client.</param>
    /// <param name="project">The project key.</param>
    /// <param name="scope">The branch or pull request; neither is the main branch.</param>
    /// <param name="commit">The SHA or SHA prefix, in lower case.</param>
    /// <param name="bound">How long to wait at most.</param>
    /// <param name="clock">The clock the pauses and the bound run on.</param>
    /// <param name="cancellationToken">The client's cancellation, or <c>tasks/cancel</c>.</param>
    internal static async Task<AnalysisWaitOutcome> WaitAsync(
        SonarApiClient client,
        string project,
        AnalysisScope scope,
        string commit,
        TimeSpan bound,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);

        var started = clock.GetUtcNow();
        var seenPending = new HashSet<string>(StringComparer.Ordinal);
        var delay = FirstPollDelay;

        AnalysisObservation? last = null;
        Exception? lastFailure = null;

        while (true)
        {
            try
            {
                last = await ObserveAsync(client, project, scope, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (FollowUpFailure.IsTransient(failure, cancellationToken))
            {
                // D38: the analysis goes on whether or not one look at it was answered, so the look
                // counts and the next one is made as scheduled, judged on what the wait last saw. Any
                // other refusal is SonarQube's answer about the scope and ends the wait.
                ToolErrors.LogMissedPoll(new ToolCallContext(ToolTasks.WaitForAnalysis, project), failure);
                lastFailure = failure;
            }

            var waited = clock.GetUtcNow() - started;
            var state = last is null ? null : Judge(last, commit, started, seenPending);

            if (state is Analysed or Failed || waited >= bound)
            {
                if (last is null)
                {
                    // A wait in which SonarQube answered no look at all has nothing to report but its
                    // last failure.
                    ExceptionDispatchInfo.Throw(lastFailure!);
                }

                return new AnalysisWaitOutcome(state!, last, waited);
            }

            var remaining = bound - waited;
            await Task.Delay(delay < remaining ? delay : remaining, clock, cancellationToken).ConfigureAwait(false);

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks + (delay.Ticks / 4), MaxPollDelay.Ticks));
        }
    }

    /// <summary>
    /// Decides what one observation means. Also records the scope's pending tasks, so that one which
    /// later fails is known to have failed during this wait.
    /// </summary>
    internal static string Judge(
        AnalysisObservation look,
        string commit,
        DateTimeOffset started,
        HashSet<string> seenPending)
    {
        ArgumentNullException.ThrowIfNull(look);
        ArgumentNullException.ThrowIfNull(seenPending);

        foreach (var task in look.Pending)
        {
            if (task.Id is { } id)
            {
                seenPending.Add(id);
            }
        }

        if (look.Pending.Count > 0)
        {
            return Analysing;
        }

        if (look.LastTask is { } lastTask
            && IsUnsuccessful(lastTask)
            && ((lastTask.Id is { } lastId && seenPending.Contains(lastId))
                || (lastTask.ExecutedAt ?? lastTask.FinishedAt) >= started))
        {
            return Failed;
        }

        return look.CommitSha is { } sha && sha.StartsWith(commit, StringComparison.OrdinalIgnoreCase)
            ? Analysed
            : NotAnalysed;
    }

    /// <summary>Whether a finished task left no analysis behind.</summary>
    internal static bool IsUnsuccessful(CeTaskDto task) =>
        task.Status is "FAILED" or "CANCELED";

    /// <summary>Reads the queue, then the scope's analysed commit.</summary>
    private static async Task<AnalysisObservation> ObserveAsync(
        SonarApiClient client,
        string project,
        AnalysisScope scope,
        CancellationToken cancellationToken)
    {
        var tasks = await client.GetAnalysisTasksAsync(project, cancellationToken).ConfigureAwait(false);

        bool found;
        string? commitSha;
        DateTimeOffset? analysisDate;
        Func<CeTaskDto, bool> belongs;

        if (scope.PullRequest is { } pullRequest)
        {
            var list = await client.ListPullRequestsAsync(project, cancellationToken).ConfigureAwait(false);
            var entry = list.PullRequests?.FirstOrDefault(x => string.Equals(x.Key, pullRequest, StringComparison.Ordinal));

            found = entry is not null;
            commitSha = entry?.Commit?.Sha;
            analysisDate = entry?.AnalysisDate;
            belongs = task => string.Equals(task.PullRequest, pullRequest, StringComparison.Ordinal);
        }
        else
        {
            var list = await client.ListBranchesAsync(project, cancellationToken).ConfigureAwait(false);
            var entry = scope.Branch is { } named
                ? list.Branches?.FirstOrDefault(x => string.Equals(x.Name, named, StringComparison.Ordinal))
                : list.Branches?.FirstOrDefault(x => x.IsMain == true);

            found = entry is not null;
            commitSha = entry?.Commit?.Sha;
            analysisDate = entry?.AnalysisDate;

            // C19: a main-branch task names the main branch, as every other branch task names its own;
            // the endpoint's published example names neither, so a task with no scope at all is read
            // as the main branch's too.
            var name = entry?.Name ?? scope.Branch;
            var main = scope.Branch is null || entry?.IsMain == true;
            belongs = task => task.PullRequest is null
                && (string.Equals(task.Branch, name, StringComparison.Ordinal) || (main && task.Branch is null));
        }

        return new AnalysisObservation
        {
            ScopeFound = found,
            CommitSha = commitSha,
            AnalysisDate = analysisDate,
            Pending = (tasks.Queue ?? []).Where(belongs).ToArray(),
            LastTask = tasks.Current is { } current && belongs(current) ? current : null,
        };
    }
}
