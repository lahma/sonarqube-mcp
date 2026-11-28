using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using NUnit.Framework;

using SonarQube.Mcp.Http;
using SonarQube.Mcp.Tests.Http;
using SonarQube.Mcp.Tools;
using SonarQube.Mcp.Tools.Models;

namespace SonarQube.Mcp.Tests.Tools;

/// <summary>
/// D36: <c>waitForAnalysis</c> waits for one commit's analysis on one scope — as a task the client
/// polls when the client runs MCP tasks, and briefly inside the call otherwise.
/// </summary>
/// <remarks>
/// <para>
/// Every wait runs on a <see cref="ManualTimeProvider"/> that moves its clock by each delay it is
/// asked for, so the thirty minutes of a task and the 25 seconds of a plain call pass without a real
/// second, and the delays asked for are themselves the poll schedule under test.
/// </para>
/// <para>
/// SonarQube is scripted per endpoint: each read of an endpoint takes the next answer in its list,
/// and the last answer repeats. That is the shape the end condition is about — the queue empties,
/// the scope's commit moves, a task fails — and a FIFO of responses would tie each test to the order
/// the wait happens to read in.
/// </para>
/// </remarks>
public class WaitForAnalysisTests
{
    private const string Project = ToolTestHost.Project;

    /// <summary>The commit an agent pushed.</summary>
    private const string Sha = "3f2a9c41d07b6e58a1c2f4e9b0d3a6c7e8f91b2d";

    /// <summary>The commit the scope was analysed at before the push.</summary>
    private const string OldSha = "9e0d1c2b3a4f5e6d7c8b9a0f1e2d3c4b5a6f7e8d";

    /// <summary>What the script answers with in place of a response, for a read that timed out.</summary>
    private const string TimedOut = "<the request timed out>";

    /// <summary>What the script answers with in place of a response, for one whose body stalls after its headers.</summary>
    private const string Stalled = "<the body stalls>";

    /// <summary>When every wait in this class starts: <see cref="ManualTimeProvider"/>'s epoch.</summary>
    private const string BeforeTheWait = "2026-08-11T11:00:00+0000";

    /// <summary>Five seconds into the wait.</summary>
    private const string DuringTheWait = "2026-08-11T12:00:05+0000";

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    // ---------------------------------------------------------------------------------------
    // The end condition
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The common case once the analysis is in: the scope's commit is the pushed one and nothing is
    /// queued, so the wait ends at the first look — with the gate, read the way getQualityGateStatus
    /// reads it.
    /// </summary>
    [Test]
    public async Task AnAnalysedCommitEndsTheWaitAtOnceWithTheQualityGate()
    {
        using var handler = Sonar(
            tasks: [Tasks(current: Task("AX1", "SUCCESS", branch: "main", analysisId: "analysis-1", warnings: 2))],
            scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        var result = await WaitAsync(client, clock, Sha);

        Assert.That(result.Done, Is.True);
        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.Zero);
        Assert.That(result.CommitSha, Is.EqualTo(Sha));
        Assert.That(result.LastTask?.AnalysisId, Is.EqualTo("analysis-1"));
        Assert.That(result.QualityGate?.Status, Is.EqualTo("OK"));
        Assert.That(result.Note, Contains.Substring("2 scanner warning(s)").Using(StringComparison.Ordinal));
        Assert.That(clock.Delays, Is.Empty);

        Assert.That(
            handler.Requests.Select(request => RequestUrl.Path(request.Uri)),
            Is.EqualTo<string[]>(["/api/ce/component", "/api/project_branches/list", "/api/measures/component"]));
    }

    /// <summary>
    /// git's abbreviated SHA is what an agent most often has to hand. It matches as a prefix, in
    /// either case, and the result reports it in lower case.
    /// </summary>
    [Test]
    public async Task AnAbbreviatedCommitMatchesAsAPrefixInEitherCase()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha[..7].ToUpperInvariant());

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.Commit, Is.EqualTo(Sha[..7]));
    }

    /// <summary>
    /// The wait ends when both halves hold at once: the queue has emptied of the scope's task and the
    /// scope's commit is the pushed one. Until then it polls, 10 s first and a quarter longer each
    /// time.
    /// </summary>
    [Test]
    public async Task ThePullRequestWaitEndsWhenItsTaskHasLeftTheQueueAndItsCommitHasMoved()
    {
        using var handler = Sonar(
            tasks:
            [
                Tasks(queue: [Task("AX2", "PENDING", pullRequest: "42")]),
                Tasks(queue: [Task("AX2", "IN_PROGRESS", pullRequest: "42")]),
                Tasks(current: Task("AX2", "SUCCESS", pullRequest: "42", analysisId: "analysis-2")),
            ],
            scope: [PullRequests(OldSha), PullRequests(OldSha), PullRequests(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        var result = await WaitAsync(client, clock, Sha, pullRequest: "42");

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.PullRequest, Is.EqualTo("42"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(23));
        Assert.That(clock.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12.5) }));
        Assert.That(
            handler.Requests.Count(request => RequestUrl.Path(request.Uri) == "/api/project_pull_requests/list"),
            Is.EqualTo(3));
    }

    /// <summary>
    /// The commit can already be the pushed one while a task for the scope is still in the queue — a
    /// re-run of the same commit. That analysis would change what the tools read, so the wait goes
    /// on until it has finished.
    /// </summary>
    [Test]
    public async Task AMatchingCommitDoesNotEndTheWaitWhileATaskForTheScopeIsQueued()
    {
        using var handler = Sonar(
            tasks: [Tasks(queue: [Task("AX3", "IN_PROGRESS", branch: "main")]), Tasks()],
            scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(10));
    }

    /// <summary>
    /// C19: a main-branch task names the main branch, like any other branch task; the published
    /// example names neither. Both belong to the main branch, and another branch's task does not.
    /// </summary>
    [TestCase("main", true)]
    [TestCase(null, true)]
    [TestCase("feature/x", false)]
    public async Task OnTheMainBranchATaskIsTheMainBranchsWhetherItNamesItOrNot(string? branch, bool blocks)
    {
        using var handler = Sonar(
            tasks: [Tasks(queue: [Task("AX4", "IN_PROGRESS", branch: branch)])],
            scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Outcome, Is.EqualTo(blocks ? "ANALYSING" : "ANALYSED"));
        Assert.That(result.PendingTasks, Is.EqualTo(blocks ? 1 : 0));
    }

    /// <summary>
    /// A task seen queued during the wait that then fails ends it at once, as a failure with
    /// SonarQube's reason - the only place that reason is visible - and with no gate, which would be
    /// the previous analysis's.
    /// </summary>
    [Test]
    public async Task ATaskThatFailsDuringTheWaitEndsItWithSonarQubesReason()
    {
        using var handler = Sonar(
            tasks:
            [
                Tasks(queue: [Task("AX5", "IN_PROGRESS", branch: "feature/x")]),
                Tasks(current: Task("AX5", "FAILED", branch: "feature/x", errorMessage: "Unsupported language level")),
            ],
            scope: [Branches(OldSha, ("feature/x", OldSha))]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha, branch: "feature/x");

        Assert.That(result.Done, Is.True);
        Assert.That(result.Outcome, Is.EqualTo("FAILED"));
        Assert.That(result.LastTask?.Status, Is.EqualTo("FAILED"));
        Assert.That(result.LastTask?.ErrorMessage, Is.EqualTo("Unsupported language level"));
        Assert.That(result.QualityGate, Is.Null);
        Assert.That(result.Note, Contains.Substring("SonarQube reported: Unsupported language level").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("commit " + OldSha).Using(StringComparison.Ordinal));
        Assert.That(handler.Requests.Select(request => RequestUrl.Path(request.Uri)), Has.None.EqualTo("/api/measures/component"));
    }

    /// <summary>A task the wait never saw queued counts as its failure once it finished after the wait began.</summary>
    [Test]
    public async Task ATaskThatFinishedFailingAfterTheWaitBeganEndsIt()
    {
        using var handler = Sonar(
            tasks: [Tasks(current: Task("AX6", "CANCELED", branch: "main", executedAt: DuringTheWait))],
            scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Outcome, Is.EqualTo("FAILED"));
        Assert.That(result.Note, Contains.Substring("was cancelled").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A failure from before the wait may be an earlier push's while this commit's report is still on
    /// its way, so it does not end the wait - but the result names it, because it may be this one's.
    /// </summary>
    [Test]
    public async Task AFailureFromBeforeTheWaitDoesNotEndItButIsNamed()
    {
        using var handler = Sonar(
            tasks: [Tasks(current: Task("AX7", "FAILED", branch: "main", executedAt: BeforeTheWait, errorMessage: "Out of memory"))],
            scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Done, Is.False);
        Assert.That(result.Outcome, Is.EqualTo("NOT_ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(25));
        Assert.That(result.Note, Contains.Substring("FAILED before this wait began (Out of memory)").Using(StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // The bounded wait
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A commit that never shows up: after 25 s a plain call returns what it last saw - the scope's
    /// commit and an empty queue - and says the two reasons it can mean, with the call to make next.
    /// </summary>
    [Test]
    public async Task ACommitThatNeverAppearsReturnsWhatTheWaitLastSawAfterTwentyFiveSeconds()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler);
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        var result = await WaitAsync(client, clock, Sha);

        Assert.That(result.Done, Is.False);
        Assert.That(result.Outcome, Is.EqualTo("NOT_ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(25));
        Assert.That(result.CommitSha, Is.EqualTo(OldSha));
        Assert.That(result.PendingTasks, Is.Zero);
        Assert.That(result.QualityGate, Is.Null);

        // The last pause is cut to the bound, and the wait reads once more at the bound itself.
        Assert.That(
            clock.Delays,
            Is.EqualTo(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12.5), TimeSpan.FromSeconds(2.5) }));
        Assert.That(handler.Requests.Count(request => RequestUrl.Path(request.Uri) == "/api/ce/component"), Is.EqualTo(4));

        Assert.That(result.Note, Contains.Substring("was last analysed at commit " + OldSha).Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("has not uploaded").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("listPullRequests and listBranches").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("Call waitForAnalysis again").Using(StringComparison.Ordinal));
    }

    /// <summary>A pull request SonarQube does not list yet has no commit to report, and the note says so.</summary>
    [Test]
    public async Task AScopeSonarQubeDoesNotListYetIsReportedAsHavingNoAnalysis()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: ["""{"pullRequests":[]}"""]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha, pullRequest: "42");

        Assert.That(result.Outcome, Is.EqualTo("NOT_ANALYSED"));
        Assert.That(result.CommitSha, Is.Null);
        Assert.That(result.Note, Does.StartWith("SonarQube has no processed analysis of pull request 42").Using(StringComparison.Ordinal));
    }

    /// <summary>An analysis still running at the bound is reported as running, with the hint to call again.</summary>
    [Test]
    public async Task AnAnalysisStillRunningAtTheBoundIsReportedAsRunning()
    {
        using var handler = Sonar(
            tasks: [Tasks(queue: [Task("AX8", "IN_PROGRESS", pullRequest: "42")])],
            scope: [PullRequests(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha, pullRequest: "42");

        Assert.That(result.Done, Is.False);
        Assert.That(result.Outcome, Is.EqualTo("ANALYSING"));
        Assert.That(result.PendingTasks, Is.EqualTo(1));
        Assert.That(result.Note, Contains.Substring("is still running after 25 s").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// The task's bound: thirty minutes, polled at most every 15 s. Driven through the wait itself,
    /// which is what a task runs; that a task is given this bound is proven over the protocol below.
    /// </summary>
    [Test]
    public async Task ATaskWaitsThirtyMinutesPollingAtMostEveryFifteenSeconds()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler);
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        var outcome = await AnalysisWait.WaitAsync(
            client, Project, default, Sha, AnalysisWait.TaskBound, clock, Token);

        Assert.That(outcome.State, Is.EqualTo("NOT_ANALYSED"));
        Assert.That(outcome.Waited, Is.EqualTo(TimeSpan.FromMinutes(30)));
        Assert.That(clock.Delays, Has.All.LessThanOrEqualTo(TimeSpan.FromSeconds(15)));
        Assert.That(clock.Delays.Skip(2).Take(clock.Delays.Count - 3), Has.All.EqualTo(TimeSpan.FromSeconds(15)));
    }

    // ---------------------------------------------------------------------------------------
    // Refusals, cancellation and timeouts
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// What a model reaches for instead of a SHA - HEAD, a branch name, a short or a malformed value -
    /// is refused before any request, because it would match nothing for the whole wait.
    /// </summary>
    [TestCase("HEAD")]
    [TestCase("main")]
    [TestCase("3f2a9c")]
    [TestCase("3f2a9c41d07b6e58a1c2f4e9b0d3a6c7e8f91b2g")]
    [TestCase("")]
    public async Task ACommitThatIsNotAShaIsRefusedBeforeAnyRequest(string commit)
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), commit));

        Assert.That(exception!.Message, Contains.Substring("git rev-parse HEAD").Using(StringComparison.Ordinal));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task BranchAndPullRequestTogetherAreRefusedBeforeAnyRequest()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        _ = await Assert.ThrowsAsync<McpException>(() =>
            WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha, branch: "main", pullRequest: "42"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// The client's cancellation - a cancelled request, or tasks/cancel, which reaches the tool as the
    /// same token - ends the wait as a cancellation, not as an error result.
    /// </summary>
    [Test]
    public async Task CancellationEndsTheWaitAsACancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(OldSha)]);
        handler.Fallback = Cancelling(handler.Fallback!, cancellation, afterRequests: 2);
        using var client = ToolTestHost.CreateClient(handler);

        _ = await Assert.CatchAsync<OperationCanceledException>(() =>
            ProjectReadTools.WaitForAnalysisAsync(
                client,
                ToolTestHost.CreateOptions(),
                new ManualTimeProvider(advanceOnDelay: true),
                request: null,
                Sha,
                cancellationToken: cancellation.Token));

        // Cancelled after the first poll's two reads: the pause before the second poll is where it ends.
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// A read SonarQube does not answer within the request timeout is one missed poll. The next poll
    /// reads again and the wait ends normally, rather than in an error or as a cancellation nobody
    /// asked for.
    /// </summary>
    [Test]
    public async Task OneTimedOutPollIsSurvived()
    {
        using var handler = Sonar(tasks: [TimedOut, Tasks()], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(10));
    }

    /// <summary>A wait in which SonarQube answered no read at all has only the timeout to report.</summary>
    [Test]
    public async Task AWaitInWhichNoReadWasAnsweredEndsInTheTimeoutError()
    {
        using var handler = Sonar(tasks: [TimedOut], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha));

        Assert.That(exception!.Message, Contains.Substring("SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS").Using(StringComparison.Ordinal));
        Assert.That(handler.Requests.Count(request => RequestUrl.Path(request.Uri) == "/api/ce/component"), Is.EqualTo(4));
    }

    // ---------------------------------------------------------------------------------------
    // D38: a look that goes unanswered, and one that is refused
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// D38: the analysis goes on whether or not one look at it was answered. A look SonarQube did not
    /// answer - a server error or a 429 that outlasted the retries, a timeout, the network - is one
    /// missed poll, logged, and the next poll reads again on the usual schedule.
    /// </summary>
    [TestCase(ReadFailure.ServiceUnavailable)]
    [TestCase(ReadFailure.RateLimited)]
    [TestCase(ReadFailure.TimedOut)]
    [TestCase(ReadFailure.Unreachable)]
    public async Task OneUnansweredLookIsOneMissedPoll(ReadFailure failure)
    {
        using var handler = Sonar(tasks: [.. Failing(failure), Tasks()], scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());
        var clock = new ManualTimeProvider(advanceOnDelay: true);
        var log = new RecordingLoggerFactory();

        AnalysisWaitResult result;

        try
        {
            ToolErrors.UseLoggerFactory(log);
            result = await WaitAsync(client, clock, Sha);
        }
        finally
        {
            ToolErrors.UseLoggerFactory(NullLoggerFactory.Instance);
        }

        Assert.That(result.Done, Is.True);
        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(10));
        Assert.That(result.QualityGate?.Status, Is.EqualTo("OK"));
        Assert.That(clock.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(10) }));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(ReadFailures.Attempts(failure) + 1));

        Assert.That(log.Messages, Has.Exactly(1).Items);
        Assert.That(log.Messages[0], Does.StartWith("Warning: ").Using(StringComparison.Ordinal));
        Assert.That(log.Messages[0], Contains.Substring(ReadFailures.Reason(failure)).Using(StringComparison.Ordinal));
        Assert.That(log.Messages[0], Contains.Substring("reading again on the next poll").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// C22: a poll whose answer stalls after its headers is a read SonarQube did not answer in time,
    /// and so one missed poll, rather than a wait that hangs until the client or the task's
    /// time-to-live gives up. The bound is the request timeout, a second here.
    /// </summary>
    [Test]
    public async Task APollWhoseBodyStallsIsOneMissedPoll()
    {
        using var handler = Sonar(tasks: [Stalled, Tasks()], scope: [Branches(Sha)]);
        using var client = TestClient.Create(handler, options: ToolTestHost.CreateOptions() with { HttpTimeoutSeconds = 1 });
        var clock = new ManualTimeProvider(advanceOnDelay: true);
        var log = new RecordingLoggerFactory();

        AnalysisWaitResult result;

        try
        {
            ToolErrors.UseLoggerFactory(log);
            result = await WaitAsync(client, clock, Sha).WaitAsync(TimeSpan.FromSeconds(20), Token);
        }
        finally
        {
            ToolErrors.UseLoggerFactory(NullLoggerFactory.Instance);
        }

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(10));
        Assert.That(clock.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(10) }));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(2));
        Assert.That(log.Messages, Has.Exactly(1).Items);
        Assert.That(log.Messages[0], Contains.Substring(ReadFailures.Reason(ReadFailure.TimedOut)).Using(StringComparison.Ordinal));
    }

    /// <summary>A look is two reads, and the second going unanswered is as much a missed poll as the first.</summary>
    [Test]
    public async Task ALookWhoseScopeReadGoesUnansweredIsOneMissedPollToo()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [.. Failing(ReadFailure.ServiceUnavailable), Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(10));
        Assert.That(Reads(handler, "/api/project_branches/list"), Is.EqualTo(RetryHandler.MaxAttempts + 1));
    }

    /// <summary>
    /// A missed poll keeps what the wait last saw. A wait that read the scope once and then read
    /// nothing more returns that look at the bound, rather than an error that would throw away the
    /// commit and the queue it did see.
    /// </summary>
    [Test]
    public async Task AWaitWhoseLaterLooksGoUnansweredReturnsTheLastLookItRead()
    {
        using var handler = Sonar(
            tasks: [Tasks(queue: [Task("AX9", "IN_PROGRESS", branch: "main")]), .. Failing(ReadFailure.ServiceUnavailable)],
            scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Done, Is.False);
        Assert.That(result.Outcome, Is.EqualTo("ANALYSING"));
        Assert.That(result.WaitedSeconds, Is.EqualTo(25));
        Assert.That(result.CommitSha, Is.EqualTo(OldSha));
        Assert.That(result.PendingTasks, Is.EqualTo(1));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(1 + (3 * RetryHandler.MaxAttempts)));
    }

    /// <summary>
    /// A wait in which no look was answered has only its last failure to report, as one in which every
    /// read timed out has only the timeout.
    /// </summary>
    [TestCase(ReadFailure.ServiceUnavailable, typeof(SonarApiException))]
    [TestCase(ReadFailure.RateLimited, typeof(SonarApiException))]
    [TestCase(ReadFailure.Unreachable, typeof(HttpRequestException))]
    public async Task AWaitInWhichNoLookWasAnsweredEndsWithTheLastFailure(ReadFailure failure, Type thrown)
    {
        using var handler = Sonar(tasks: Failing(failure), scope: [Branches(Sha)]);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha));

        Assert.That(exception!.InnerException, Is.InstanceOf(thrown));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(4 * ReadFailures.Attempts(failure)));
    }

    /// <summary>
    /// D38: a refusal is SonarQube's answer about the scope, not a look that went unanswered. A 404 -
    /// the project or the scope is not there - or the token's 401 or 403 ends the wait with its error
    /// at once, even after looks that were answered, and no further poll is made.
    /// </summary>
    [TestCase(ReadFailure.NotFound, HttpStatusCode.NotFound)]
    [TestCase(ReadFailure.Unauthorized, HttpStatusCode.Unauthorized)]
    [TestCase(ReadFailure.Forbidden, HttpStatusCode.Forbidden)]
    public async Task ARefusedLookEndsTheWaitWithTheRefusal(ReadFailure failure, HttpStatusCode status)
    {
        using var handler = Sonar(
            tasks: [Tasks(queue: [Task("AX9", "IN_PROGRESS", branch: "main")]), .. Failing(failure), Tasks()],
            scope: [Branches(OldSha)]);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        var exception = await Assert.ThrowsAsync<McpException>(() => WaitAsync(client, clock, Sha));

        Assert.That(exception!.InnerException, Is.InstanceOf<SonarApiException>());
        Assert.That(((SonarApiException) exception.InnerException!).StatusCode, Is.EqualTo(status));
        Assert.That(clock.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(10) }));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(2));
    }

    /// <summary>
    /// The caller's cancellation arriving as a look's own failure - the request cancelled mid-flight -
    /// is a cancellation, never a missed poll. It lands on the look made at the bound, where a missed
    /// poll would end the wait with what it last saw instead of with the cancellation.
    /// </summary>
    [Test]
    public async Task CancellationDuringALookEndsTheWaitAsACancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var handler = Sonar(tasks: [Tasks(queue: [Task("AX9", "IN_PROGRESS", branch: "main")])], scope: [Branches(OldSha)]);
        handler.Fallback = CancellingAt(handler.Fallback!, cancellation, "/api/ce/component", occurrence: 4);
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());
        var clock = new ManualTimeProvider(advanceOnDelay: true);

        _ = await Assert.CatchAsync<OperationCanceledException>(() =>
            ProjectReadTools.WaitForAnalysisAsync(
                client,
                ToolTestHost.CreateOptions(),
                clock,
                request: null,
                Sha,
                cancellationToken: cancellation.Token));

        Assert.That(
            clock.Delays,
            Is.EqualTo(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12.5), TimeSpan.FromSeconds(2.5) }));
        Assert.That(Reads(handler, "/api/ce/component"), Is.EqualTo(4));
    }

    // ---------------------------------------------------------------------------------------
    // D38: the gate read after a finished wait
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// D38: the finished wait is the answer, and the gate an extra beside it. A gate read that fails -
    /// for want of an answer, or with a refusal that is not the token's - keeps the outcome, the
    /// commit and the task, leaves the gate out, and points at getQualityGateStatus instead of calling
    /// the gate NONE.
    /// </summary>
    [TestCase(ReadFailure.ServiceUnavailable)]
    [TestCase(ReadFailure.RateLimited)]
    [TestCase(ReadFailure.TimedOut)]
    [TestCase(ReadFailure.Unreachable)]
    [TestCase(ReadFailure.NotFound)]
    public async Task AFinishedWaitWhoseGateCannotBeReadKeepsItsOutcome(ReadFailure failure)
    {
        using var handler = Sonar(
            tasks: [Tasks(current: Task("AX1", "SUCCESS", branch: "main", analysisId: "analysis-1"))],
            scope: [Branches(Sha)],
            gate: Failing(failure));
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        var result = await WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha);

        Assert.That(result.Done, Is.True);
        Assert.That(result.Outcome, Is.EqualTo("ANALYSED"));
        Assert.That(result.CommitSha, Is.EqualTo(Sha));
        Assert.That(result.LastTask?.AnalysisId, Is.EqualTo("analysis-1"));
        Assert.That(result.QualityGate, Is.Null);
        Assert.That(result.Note, Contains.Substring("SonarQube has finished analysing " + Sha).Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring(ReadFailures.Reason(failure)).Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("getQualityGateStatus").Using(StringComparison.Ordinal));
        Assert.That(result.Note!.Contains("The gate is", StringComparison.Ordinal), Is.False);
        Assert.That(Reads(handler, "/api/measures/component"), Is.EqualTo(ReadFailures.Attempts(failure)));
    }

    /// <summary>
    /// A gate the token may not read is the token's problem, which the caller has to fix and the error
    /// explains: a 401 or a 403 on the gate still ends the call with it.
    /// </summary>
    [TestCase(ReadFailure.Unauthorized, HttpStatusCode.Unauthorized)]
    [TestCase(ReadFailure.Forbidden, HttpStatusCode.Forbidden)]
    public async Task AGateTheTokenMayNotReadEndsTheCallWithTheRefusal(ReadFailure failure, HttpStatusCode status)
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)], gate: Failing(failure));
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            WaitAsync(client, new ManualTimeProvider(advanceOnDelay: true), Sha));

        Assert.That(((SonarApiException) exception!.InnerException!).StatusCode, Is.EqualTo(status));
    }

    /// <summary>The caller's cancellation during the gate read is a cancellation, not a missing gate.</summary>
    [Test]
    public async Task CancellationDuringTheGateReadIsACancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        handler.Fallback = CancellingAt(handler.Fallback!, cancellation, "/api/measures/component");
        using var client = ToolTestHost.CreateClient(handler, new ManualTimeProvider());

        _ = await Assert.CatchAsync<OperationCanceledException>(() =>
            ProjectReadTools.WaitForAnalysisAsync(
                client,
                ToolTestHost.CreateOptions(),
                new ManualTimeProvider(advanceOnDelay: true),
                request: null,
                Sha,
                cancellationToken: cancellation.Token));

        Assert.That(Reads(handler, "/api/measures/component"), Is.EqualTo(1));
    }

    // ---------------------------------------------------------------------------------------
    // Over the protocol: a task for a client that runs them, a plain answer for any other
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A 2026-07-28 client that declares the tasks extension gets waitForAnalysis as a task, and the
    /// task completes with the tool's result.
    /// </summary>
    [Test]
    public async Task ATasksClientGetsATaskThatCompletesWithTheResult()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        var created = await session.Client.CallToolAsTaskAsync(Call(), Token);

        Assert.That(created.IsTask, Is.True);
        Assert.That(created.TaskCreated!.PollIntervalMs, Is.EqualTo(ToolTasks.PollIntervalMs));

        var result = await session.Client.CallToolWithPollingAsync(Call(), cancellationToken: Token);

        Assert.That(result.IsError, Is.Not.True);
        Assert.That(Structured(result).GetProperty("outcome").GetString(), Is.EqualTo("ANALYSED"));
    }

    /// <summary>
    /// The proof that a task waits long and an inline call briefly: the same commit that never
    /// appears ends a task's wait after thirty minutes and a plain call's after 25 seconds.
    /// </summary>
    [Test]
    public async Task ATaskWaitsThirtyMinutesAndAPlainCallTwentyFiveSeconds()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(OldSha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        var asTask = await session.Client.CallToolWithPollingAsync(Call(), cancellationToken: Token);
        var inline = await session.Client.CallToolAsync(Call(), cancellationToken: Token);

        Assert.That(Structured(asTask).GetProperty("waitedSeconds").GetInt32(), Is.EqualTo(1800));
        Assert.That(Structured(inline).GetProperty("waitedSeconds").GetInt32(), Is.EqualTo(25));
        Assert.That(Structured(inline).GetProperty("done").GetBoolean(), Is.False);
    }

    /// <summary>
    /// A client on the initialize handshake has no tasks extension: even asking for a task, it gets
    /// the plain, bounded result - which is why the tool is listed for every client.
    /// </summary>
    [Test]
    public async Task AClientOnTheInitializeHandshakeGetsAPlainResult()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), "2025-11-25");

        var answer = await session.Client.CallToolAsTaskAsync(Call(), Token);

        Assert.That(answer.IsTask, Is.False);
        Assert.That(answer.Result!.IsError, Is.Not.True);
        Assert.That(Structured(answer.Result).GetProperty("outcome").GetString(), Is.EqualTo("ANALYSED"));
    }

    /// <summary>
    /// Only waitForAnalysis may become a task: every other tool answers in one round trip, and as a task
    /// it would only cost the client a poll.
    /// </summary>
    [Test]
    public async Task ATasksClientCallingAnyOtherToolGetsAPlainResult()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        var answer = await session.Client.CallToolAsTaskAsync(
            new CallToolRequestParams { Name = "getAnalysisStatus" }, Token);

        Assert.That(answer.IsTask, Is.False);
        Assert.That(answer.Result!.IsError, Is.Not.True);
    }

    /// <summary>
    /// D33's refusal is answered at once, not as a task whose first poll would bring it: the selector
    /// keeps a call the argument check refuses synchronous.
    /// </summary>
    [Test]
    public async Task ACallTheArgumentCheckRefusesIsNeverMadeATask()
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        var answer = await session.Client.CallToolAsTaskAsync(Call(("Commit", Sha)), Token);

        Assert.That(answer.IsTask, Is.False);
        Assert.That(answer.Result!.IsError, Is.True);
        Assert.That(Text(answer.Result), Contains.Substring("'Commit' is spelled 'commit'").Using(StringComparison.Ordinal));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// A wrongly typed argument fails in the SDK's own binding, inside the task. However it fails, the
    /// task must end — completed with a tool error, or failed — and never be left working for a client
    /// to poll until its time-to-live runs out.
    /// </summary>
    [TestCase("""{"commit":123}""")]
    [TestCase("""{"commit":"3f2a9c41d07b6e58a1c2f4e9b0d3a6c7e8f91b2d","pullRequest":{}}""")]
    [TestCase("""{"commit":"3f2a9c41d07b6e58a1c2f4e9b0d3a6c7e8f91b2d","projectKey":[1]}""")]
    public async Task AWronglyTypedArgumentEndsTheTaskRatherThanLeavingItWorking(string arguments)
    {
        using var handler = Sonar(tasks: [Tasks()], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        using var parsed = JsonDocument.Parse(arguments);
        var call = new CallToolRequestParams
        {
            Name = "waitForAnalysis",
            Arguments = parsed.RootElement.EnumerateObject().ToDictionary(
                property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal),
        };

        var error = await ErrorTheTaskEndsWithAsync(session, call);

        await TestContext.Out.WriteLineAsync($"{arguments}: {error}");
    }

    /// <summary>
    /// The exception the extension swallows, end to end: an <see cref="McpProtocolException"/> from
    /// inside the call. Nothing in this server throws one - the stub does, from the first read, as the
    /// only way to put one inside a task - and without <see cref="ToolTasks.EndFailedTasks"/> this task
    /// stays working until its time-to-live.
    /// </summary>
    [Test]
    public async Task AProtocolExceptionInsideTheTaskEndsItAsAToolError()
    {
        using var handler = Sonar(tasks: [ProtocolFailure], scope: [Branches(Sha)]);
        await using var session = await StartAsync(handler, new ManualTimeProvider(advanceOnDelay: true), PerRequestRevision);

        var error = await ErrorTheTaskEndsWithAsync(session, Call());

        Assert.That(error, Contains.Substring("failed while it ran as a task: the server refused").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// The exception the tasks extension swallows: an <see cref="McpProtocolException"/> thrown inside a
    /// task, which 2.4.0 catches and records nothing for, leaving the task working until its
    /// time-to-live. Inside a task the filter ends the call with a tool error; synchronously the same
    /// exception is still the call's protocol error, and a cancellation is a cancellation either way.
    /// </summary>
    [Test]
    public async Task InsideATaskAnExceptionTheExtensionWouldSwallowEndsTheCallAsAToolError()
    {
        await using var server = McpServer.Create(
            new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());

        var message = new JsonRpcRequest { Method = RequestMethods.ToolsCall, Id = new RequestId(1) };
        var call = new CallToolRequestParams { Name = "waitForAnalysis" };

        // The context the call arrives on, which the selector sees, and the one the extension runs the
        // task on: a context of its own over the same request.
        var arrived = new RequestContext<CallToolRequestParams>(server, message, call);
        Assert.That(ToolTasks.SelectExecutionMode(arrived), Is.EqualTo(McpTaskExecutionMode.Optional));
        var inTask = new RequestContext<CallToolRequestParams>(server, message, call);

        var filtered = ToolTasks.EndFailedTasks((_, _) =>
            throw new McpProtocolException("binding failed", McpErrorCode.InvalidParams));

        var result = await filtered(inTask, Token);

        Assert.That(result.IsError, Is.True);
        Assert.That(Text(result), Contains.Substring("binding failed").Using(StringComparison.Ordinal));
        _ = await Assert.ThrowsAsync<McpProtocolException>(async () => await filtered(arrived, Token));

        var cancelled = ToolTasks.EndFailedTasks((_, _) => throw new OperationCanceledException());
        _ = await Assert.CatchAsync<OperationCanceledException>(async () => await cancelled(inTask, Token));
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    private const string PerRequestRevision = "2026-07-28";

    /// <summary>What the script answers with in place of a response, to throw an <see cref="McpProtocolException"/>.</summary>
    private const string ProtocolFailure = "<the server refused>";

    /// <summary>
    /// Calls the tool as a task that is expected to fail, polls it until it ends, and returns the text
    /// of the tool error it ended with. A task still working after ten seconds of real time - the task
    /// runs on the server's own threads, and a failure takes milliseconds - fails the test.
    /// </summary>
    private static async Task<string> ErrorTheTaskEndsWithAsync(InMemorySession session, CallToolRequestParams call)
    {
        var answer = await session.Client.CallToolAsTaskAsync(call, Token);

        Assert.That(answer.IsTask, Is.True);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        GetTaskResult state;

        do
        {
            state = await session.Client.GetTaskAsync(answer.TaskCreated!.TaskId, Token);

            if (state is not WorkingTaskResult)
            {
                break;
            }

            await System.Threading.Tasks.Task.Delay(50, Token);
        }
        while (DateTimeOffset.UtcNow < deadline);

        Assert.That(state, Is.InstanceOf<CompletedTaskResult>(), "The task did not end as a completed task.");

        var result = (CallToolResult?) ((CompletedTaskResult) state).Result.Deserialize(
            McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult)));

        Assert.That(result?.IsError, Is.True);
        return Text(result!);
    }

    private static Task<AnalysisWaitResult> WaitAsync(
        SonarApiClient client,
        TimeProvider clock,
        string commit,
        string? branch = null,
        string? pullRequest = null) =>
        ProjectReadTools.WaitForAnalysisAsync(
            client,
            ToolTestHost.CreateOptions(),
            clock,
            request: null,
            commit,
            branch: branch,
            pullRequest: pullRequest,
            cancellationToken: Token);

    private static Task<InMemorySession> StartAsync(HttpMessageHandler transport, TimeProvider clock, string protocolVersion) =>
        InMemorySession.StartAsync(
            ToolTestHost.CreateOptions(logLevel: "Warning"),
            Token,
            new McpClientOptions { ProtocolVersion = protocolVersion },
            transport,
            clock);

    private static CallToolRequestParams Call() => Call(("commit", Sha));

    private static CallToolRequestParams Call(params (string Name, string Value)[] arguments) => new()
    {
        Name = "waitForAnalysis",
        Arguments = arguments.ToDictionary(
            argument => argument.Name,
            argument => JsonSerializer.SerializeToElement(argument.Value, ToolTestHost.SerializerOptions),
            StringComparer.Ordinal),
    };

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.That(result.StructuredContent, Is.Not.Null, Text(result));
        return result.StructuredContent!.Value;
    }

    /// <summary>
    /// SonarQube, scripted per endpoint: each read takes the next answer in its endpoint's list, and
    /// the last answer repeats. <see cref="TimedOut"/> in place of an answer throws what
    /// <see cref="HttpClient"/> throws when its timeout fires, <see cref="Stalled"/> answers with headers
    /// and a body that stalls after its first bytes, and <see cref="Failing"/>'s answers fail
    /// the read the way a <see cref="ReadFailure"/> does. The quality gate is the pull request
    /// fixture's unless <paramref name="gate"/> scripts it.
    /// </summary>
    private static StubHttpMessageHandler Sonar(string[] tasks, string[] scope, string[]? gate = null)
    {
        var handler = new StubHttpMessageHandler();
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        var counting = new Lock();

        handler.Fallback = request =>
        {
            var path = RequestUrl.Path(request.RequestUri);
            string[] answers = path switch
            {
                "/api/ce/component" => tasks,
                "/api/project_branches/list" or "/api/project_pull_requests/list" => scope,
                "/api/measures/component" => gate ?? [SonarFixtures.Read("measures-component-quality-gate-pr.json")],
                _ => throw new InvalidOperationException("waitForAnalysis read an endpoint it has no business reading: " + path),
            };

            int index;
            lock (counting)
            {
                index = reads.GetValueOrDefault(path);
                reads[path] = index + 1;
            }

            var answer = answers[Math.Min(index, answers.Length - 1)];

            if (answer.StartsWith(FailurePrefix, StringComparison.Ordinal))
            {
                return ReadFailures.Answer(Enum.Parse<ReadFailure>(answer[FailurePrefix.Length..^1]));
            }

            return answer switch
            {
                TimedOut => throw ReadFailures.Timeout(),
                Stalled => new StallingBody().Respond(HttpStatusCode.OK),
                ProtocolFailure => throw new McpProtocolException("the server refused", McpErrorCode.InternalError),
                _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, answer),
            };
        };

        return handler;
    }

    /// <summary>What the script answers with in place of a response, to fail a read as a <see cref="ReadFailure"/>.</summary>
    private const string FailurePrefix = "<fails: ";

    /// <summary>
    /// The script's answers for one read that fails as <paramref name="failure"/>: one per request it
    /// costs, because <c>RetryHandler</c> resends some failures before the read gives up.
    /// </summary>
    private static string[] Failing(ReadFailure failure) =>
        [.. Enumerable.Repeat(FailurePrefix + failure + ">", ReadFailures.Attempts(failure))];

    /// <summary>
    /// Answers as <paramref name="inner"/> does until the <paramref name="occurrence"/>th request for
    /// <paramref name="path"/>, which cancels <paramref name="cancellation"/> and fails as
    /// <see cref="HttpClient"/> does when the caller cancels mid-request.
    /// </summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> CancellingAt(
        Func<HttpRequestMessage, HttpResponseMessage> inner,
        CancellationTokenSource cancellation,
        string path,
        int occurrence = 1)
    {
        var seen = 0;
        var cancel = ReadFailures.Cancelling(cancellation);

        return request =>
            RequestUrl.Path(request.RequestUri) == path && Interlocked.Increment(ref seen) == occurrence
                ? cancel(request)
                : inner(request);
    }

    /// <summary>The number of requests the wait sent to <paramref name="path"/>.</summary>
    private static int Reads(StubHttpMessageHandler handler, string path) =>
        handler.Requests.Count(request => RequestUrl.Path(request.Uri) == path);

    /// <summary>
    /// Records what <see cref="ToolErrors"/> logs, so a missed poll can be seen to be logged rather than
    /// silently dropped.
    /// </summary>
    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly List<string> _messages = [];

        internal IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(RecordingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner._messages)
                {
                    owner._messages.Add(logLevel + ": " + formatter(state, exception));
                }
            }
        }
    }

    /// <summary>Answers as <paramref name="inner"/> does, cancelling once <paramref name="afterRequests"/> have been answered.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Cancelling(
        Func<HttpRequestMessage, HttpResponseMessage> inner,
        CancellationTokenSource cancellation,
        int afterRequests)
    {
        var answered = 0;

        return request =>
        {
            var response = inner(request);

            if (Interlocked.Increment(ref answered) == afterRequests)
            {
                cancellation.Cancel();
            }

            return response;
        };
    }

    /// <summary>A <c>ce/component</c> answer.</summary>
    private static string Tasks(string[]? queue = null, string? current = null)
    {
        var answer = new JsonObject { ["queue"] = new JsonArray([.. (queue ?? []).Select(task => JsonNode.Parse(task))]) };

        if (current is not null)
        {
            answer["current"] = JsonNode.Parse(current);
        }

        return answer.ToJsonString();
    }

    /// <summary>One Compute Engine task, as SonarQube Cloud spells it.</summary>
    private static string Task(
        string id,
        string status,
        string? branch = null,
        string? pullRequest = null,
        string? analysisId = null,
        string? executedAt = null,
        string? errorMessage = null,
        int warnings = 0)
    {
        var task = new JsonObject
        {
            ["id"] = id,
            ["type"] = "REPORT",
            ["componentKey"] = Project,
            ["status"] = status,
            ["submittedAt"] = BeforeTheWait,
            ["warningCount"] = warnings,
        };

        if (branch is not null)
        {
            task["branch"] = branch;
            task["branchType"] = "LONG";
        }

        if (pullRequest is not null)
        {
            task["pullRequest"] = pullRequest;
        }

        if (analysisId is not null)
        {
            task["analysisId"] = analysisId;
        }

        if (executedAt is not null)
        {
            task["executedAt"] = executedAt;
        }

        if (errorMessage is not null)
        {
            task["errorMessage"] = errorMessage;
        }

        return task.ToJsonString();
    }

    /// <summary>A <c>project_branches/list</c> answer: <c>main</c> at <paramref name="mainSha"/>, and any others.</summary>
    private static string Branches(string mainSha, params (string Name, string Sha)[] others)
    {
        var branches = new JsonArray { Branch("main", isMain: true, mainSha) };

        foreach (var (name, sha) in others)
        {
            branches.Add(Branch(name, isMain: false, sha));
        }

        return new JsonObject { ["branches"] = branches }.ToJsonString();

        static JsonObject Branch(string name, bool isMain, string sha) => new()
        {
            ["name"] = name,
            ["isMain"] = isMain,
            ["type"] = isMain ? "LONG" : "SHORT",
            ["analysisDate"] = BeforeTheWait,
            ["commit"] = new JsonObject { ["sha"] = sha },
        };
    }

    /// <summary>A <c>project_pull_requests/list</c> answer holding pull request 42 at <paramref name="sha"/>.</summary>
    private static string PullRequests(string sha) =>
        new JsonObject
        {
            ["pullRequests"] = new JsonArray
            {
                new JsonObject
                {
                    ["key"] = "42",
                    ["title"] = "Fix the widget",
                    ["branch"] = "feature/widget",
                    ["base"] = "main",
                    ["analysisDate"] = BeforeTheWait,
                    ["commit"] = new JsonObject { ["sha"] = sha },
                },
            },
        }.ToJsonString();
}
