using ModelContextProtocol;

using NUnit.Framework;

using SonarQube.Mcp.Tests.Tools;
using SonarQube.Mcp.Tools;

namespace SonarQube.Mcp.Tests.Http;

/// <summary>
/// A request SonarQube does not answer within <c>SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS</c> is a timeout
/// the caller can act on, and only the caller's own cancellation is a cancellation.
/// </summary>
/// <remarks>
/// <see cref="HttpClient"/> reports its timeout as a <see cref="TaskCanceledException"/> — on .NET 10
/// stamped with a cancelled token of its own — around a <see cref="TimeoutException"/>. Before the
/// funnel looked for the latter, a slow SonarQube reached the client as a cancellation of a call it
/// was still waiting on. These tests drive a real <see cref="HttpClient"/> against a transport that
/// never answers, so the shape asserted on is the runtime's and not a copy of it, with timeouts of a
/// fraction of a second where the API allows it.
/// </remarks>
public sealed class RequestTimeoutTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(200);

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    [Test]
    public async Task AnHttpClientsOwnTimeoutIsTheTimeoutErrorAndNotACancellation()
    {
        using var transport = new UnansweredTransport();
        using var http = new HttpClient(transport) { Timeout = ShortTimeout };

        var failure = await Assert.ThrowsAsync<McpException>(() =>
            ToolErrors.ExecuteAsync(
                new ToolCallContext("getAnalysisStatus", ToolTestHost.Project),
                () => http.GetAsync(new Uri("https://sonarcloud.io/api/ce/component"), Token),
                Token));

        Assert.That(failure!.Message, Does.StartWith("SonarQube Cloud did not answer within").Using(StringComparison.Ordinal));
        Assert.That(failure.Message, Contains.Substring("SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS").Using(StringComparison.Ordinal));
        Assert.That(failure.Message, Contains.Substring("nobody cancelled it").Using(StringComparison.Ordinal));
        Assert.That(failure.InnerException, Is.InstanceOf<TaskCanceledException>());
        Assert.That(failure.InnerException!.InnerException, Is.InstanceOf<TimeoutException>());
    }

    /// <summary>
    /// The whole path a tool call takes: the client's handler chain under the configured timeout, the
    /// tool body, the funnel. One attempt and no retry — the budget is spent, and a second wait would
    /// only double it. The smallest timeout the setting can name is a second, so this one costs one.
    /// </summary>
    [Test]
    public async Task AToolCallSonarQubeDoesNotAnswerEndsInTheTimeoutError()
    {
        using var transport = new UnansweredTransport();
        using var client = TestClient.Create(
            transport,
            options: ToolTestHost.CreateOptions() with { HttpTimeoutSeconds = 1 });

        var failure = await Assert.ThrowsAsync<McpException>(() =>
            ProjectReadTools.GetAnalysisStatusAsync(client, ToolTestHost.CreateOptions(), cancellationToken: Token));

        Assert.That(failure!.Message, Does.StartWith("SonarQube Cloud did not answer within").Using(StringComparison.Ordinal));
        Assert.That(transport.Attempts, Is.EqualTo(1));
    }

    /// <summary>The caller's own cancellation is still the SDK's cancellation path, not an error result.</summary>
    [Test]
    public async Task ACallerCancellationIsStillACancellation()
    {
        using var transport = new UnansweredTransport();
        using var http = new HttpClient(transport) { Timeout = TimeSpan.FromMinutes(1) };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancellation.CancelAfter(ShortTimeout);

        var thrown = await Assert.CatchAsync<OperationCanceledException>(() =>
            ToolErrors.ExecuteAsync(
                new ToolCallContext("getAnalysisStatus", ToolTestHost.Project),
                () => http.GetAsync(new Uri("https://sonarcloud.io/api/ce/component"), cancellation.Token),
                cancellation.Token));

        Assert.That(thrown, Is.Not.InstanceOf<McpException>());
        Assert.That(thrown!.InnerException, Is.Not.InstanceOf<TimeoutException>());
    }

    /// <summary>
    /// A timeout that raced the caller's own cancellation is the cancellation: the caller has gone, and
    /// telling it to retry would be advice nobody reads.
    /// </summary>
    [Test]
    public void ATimeoutIsACancellationOnceTheCallersTokenIsCancelled()
    {
        var timeout = new TaskCanceledException("timed out", new TimeoutException());

        Assert.That(ToolErrors.IsTimeout(timeout, CancellationToken.None), Is.True);
        Assert.That(ToolErrors.IsTimeout(timeout, new CancellationToken(canceled: true)), Is.False);
        Assert.That(ToolErrors.IsTimeout(new OperationCanceledException(), CancellationToken.None), Is.False);
    }

    /// <summary>A SonarQube that takes the request and never answers it.</summary>
    private sealed class UnansweredTransport : HttpMessageHandler
    {
        private int _attempts;

        internal int Attempts => Volatile.Read(ref _attempts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            throw new InvalidOperationException("An infinite wait ended without being cancelled.");
        }
    }
}
