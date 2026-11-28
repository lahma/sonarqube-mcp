using System.Net;

using NUnit.Framework;

using SonarQube.Mcp.Authentication;
using SonarQube.Mcp.Http;
using SonarQube.Mcp.Tools;

namespace SonarQube.Mcp.Tests.Tools;

/// <summary>
/// Which failures of a request made after the answer may be absorbed (D38). A look at something
/// under way may lose only a failure to answer; an extra beside the answer may lose anything but the
/// credential's own refusal; the read-back after a write SonarQube performed may lose any refusal.
/// Cancellation and a missing token are never absorbed.
/// </summary>
public sealed class FollowUpFailureTests
{
    [TestCase(HttpStatusCode.InternalServerError, true, true)]
    [TestCase(HttpStatusCode.BadGateway, true, true)]
    [TestCase(HttpStatusCode.ServiceUnavailable, true, true)]
    [TestCase(HttpStatusCode.GatewayTimeout, true, true)]
    [TestCase(HttpStatusCode.TooManyRequests, true, true)]
    [TestCase(HttpStatusCode.RequestTimeout, true, true)]
    [TestCase(HttpStatusCode.Found, false, true)]
    [TestCase(HttpStatusCode.BadRequest, false, true)]
    [TestCase(HttpStatusCode.NotFound, false, true)]
    [TestCase(HttpStatusCode.Conflict, false, true)]
    [TestCase(HttpStatusCode.Unauthorized, false, false)]
    [TestCase(HttpStatusCode.Forbidden, false, false)]
    public void AnApiFailureIsTransientOnlyForWantOfAnAnswer(HttpStatusCode status, bool transient, bool extra)
    {
        var failure = new SonarApiException(status, error: null, rawBody: null, retryAttempts: 0);

        Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.EqualTo(transient));
        Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.EqualTo(extra));
        Assert.That(FollowUpFailure.IsUnreadableReadBack(failure, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(failure), Is.EqualTo($"SonarQube Cloud answered {(int) status}"));
    }

    /// <summary>A success whose body could not be parsed: an answer, but not one this server can read.</summary>
    [Test]
    public void ASuccessWhoseBodyCouldNotBeReadIsAnUnreadableExtraOnly()
    {
        var failure = new SonarApiException(HttpStatusCode.OK, error: null, rawBody: null, retryAttempts: 0);

        Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.IsUnreadableReadBack(failure, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(failure), Is.EqualTo("SonarQube Cloud's answer could not be read"));
    }

    /// <summary>The shape a request throws when <c>SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS</c> runs out (C20).</summary>
    [Test]
    public void ARequestTimeoutIsTransient()
    {
        var timeout = ReadFailures.Timeout();

        Assert.That(FollowUpFailure.IsTransient(timeout, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.IsUnreadableExtra(timeout, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.IsUnreadableReadBack(timeout, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(timeout), Is.EqualTo("SonarQube Cloud did not answer in time"));
    }

    [Test]
    public void ANetworkFailureIsTransient()
    {
        Exception[] failures = [new HttpRequestException("No such host is known."), new IOException("The connection was reset.")];

        foreach (var failure in failures)
        {
            Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.True, failure.GetType().Name);
            Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.True, failure.GetType().Name);
            Assert.That(FollowUpFailure.IsUnreadableReadBack(failure, CancellationToken.None), Is.True, failure.GetType().Name);
            Assert.That(FollowUpFailure.Describe(failure), Is.EqualTo("SonarQube Cloud could not be reached"));
        }
    }

    /// <summary>
    /// The caller's cancellation — its own request's, or <c>tasks/cancel</c> — is never absorbed, and
    /// neither is any failure that lands once the caller has cancelled: a timeout, a network failure
    /// or a 503 that raced the cancellation is the cancellation.
    /// </summary>
    [Test]
    public void TheCallersCancellationIsNeverAbsorbed()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Exception[] failures =
        [
            new OperationCanceledException(cancelled.Token),
            ReadFailures.Timeout(),
            new HttpRequestException("The connection was reset."),
            new SonarApiException(HttpStatusCode.ServiceUnavailable, error: null, rawBody: null, retryAttempts: 3),
            new SonarApiException(HttpStatusCode.NotFound, error: null, rawBody: null, retryAttempts: 0),
        ];

        foreach (var failure in failures)
        {
            Assert.That(FollowUpFailure.IsTransient(failure, cancelled.Token), Is.False, failure.Message);
            Assert.That(FollowUpFailure.IsUnreadableExtra(failure, cancelled.Token), Is.False, failure.Message);
            Assert.That(FollowUpFailure.IsUnreadableReadBack(failure, cancelled.Token), Is.False, failure.Message);
        }
    }

    /// <summary>
    /// A cancellation nobody asked for that is not a timeout either — no <see cref="TimeoutException"/>
    /// inside — is not something this server can explain, so it is not absorbed as one.
    /// </summary>
    [Test]
    public void ACancellationThatIsNotATimeoutIsNeverAbsorbed()
    {
        var cancelled = new TaskCanceledException("A task was canceled.");

        Assert.That(FollowUpFailure.IsTransient(cancelled, CancellationToken.None), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(cancelled, CancellationToken.None), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableReadBack(cancelled, CancellationToken.None), Is.False);
    }

    /// <summary>
    /// No token configured is the caller's to fix, and a bug in this server is not a failure to
    /// answer: neither is ever absorbed.
    /// </summary>
    [Test]
    public void AMissingTokenAndAnUnexpectedFailureAreNeverAbsorbed()
    {
        Exception[] failures =
        [
            new AuthenticationRequiredException("https://sonarcloud.io"),
            new InvalidOperationException("a bug"),
        ];

        foreach (var failure in failures)
        {
            Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.False, failure.GetType().Name);
            Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.False, failure.GetType().Name);
            Assert.That(FollowUpFailure.IsUnreadableReadBack(failure, CancellationToken.None), Is.False, failure.GetType().Name);
        }
    }
}

/// <summary>
/// The ways a follow-up read fails in the tool tests (D38), as a stub transport produces them
/// below the real retry pipeline.
/// </summary>
public enum ReadFailure
{
    /// <summary>503, after <c>RetryHandler</c>'s retries.</summary>
    ServiceUnavailable,

    /// <summary>429 with no <c>Retry-After</c>, after <c>RetryHandler</c>'s retries.</summary>
    RateLimited,

    /// <summary><c>SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS</c> ran out (C20).</summary>
    TimedOut,

    /// <summary>The host could not be reached, after <c>RetryHandler</c>'s retries.</summary>
    Unreachable,

    /// <summary>404.</summary>
    NotFound,

    /// <summary>401 with a token configured: the token was rejected.</summary>
    Unauthorized,

    /// <summary>403.</summary>
    Forbidden,
}

/// <summary>Produces a <see cref="ReadFailure"/> at the stub transport.</summary>
internal static class ReadFailures
{
    /// <summary>
    /// How many requests the failure costs. <c>RetryHandler</c> resends a 503, a 429 and a network
    /// failure until it runs out of attempts, so a stub has to answer every attempt the same way.
    /// </summary>
    internal static int Attempts(ReadFailure failure) =>
        failure is ReadFailure.ServiceUnavailable or ReadFailure.RateLimited or ReadFailure.Unreachable
            ? RetryHandler.MaxAttempts
            : 1;

    /// <summary>The words <c>FollowUpFailure.Describe</c> gives the failure, which the notes quote.</summary>
    internal static string Reason(ReadFailure failure) => failure switch
    {
        ReadFailure.ServiceUnavailable => "SonarQube Cloud answered 503",
        ReadFailure.RateLimited => "SonarQube Cloud answered 429",
        ReadFailure.TimedOut => "SonarQube Cloud did not answer in time",
        ReadFailure.Unreachable => "SonarQube Cloud could not be reached",
        ReadFailure.NotFound => "SonarQube Cloud answered 404",
        ReadFailure.Unauthorized => "SonarQube Cloud answered 401",
        ReadFailure.Forbidden => "SonarQube Cloud answered 403",
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    /// <summary>Answers one request — one attempt — the way the failure does.</summary>
    internal static HttpResponseMessage Answer(ReadFailure failure) => failure switch
    {
        ReadFailure.ServiceUnavailable => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.ServiceUnavailable, "<html><body>Service Unavailable</body></html>", "text/html"),
        ReadFailure.RateLimited => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.TooManyRequests, """{"errors":[{"msg":"Too many requests"}]}"""),
        ReadFailure.TimedOut => throw Timeout(),
        ReadFailure.Unreachable => throw new HttpRequestException("No such host is known. (sonarcloud.io:443)"),
        ReadFailure.NotFound => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.NotFound, """{"errors":[{"msg":"Component key 'quartznet_quartznet' not found"}]}"""),
        ReadFailure.Unauthorized => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        ReadFailure.Forbidden => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.Forbidden, """{"errors":[{"msg":"Insufficient privileges"}]}"""),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    /// <summary>What <see cref="HttpClient"/> throws when its timeout fires.</summary>
    internal static TaskCanceledException Timeout() => new(
        "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
        new TimeoutException("The operation was canceled."));

    /// <summary>
    /// A responder that cancels <paramref name="cancellation"/> and fails the request as
    /// <see cref="HttpClient"/> does when the caller's token is cancelled mid-request.
    /// </summary>
    internal static Func<HttpRequestMessage, HttpResponseMessage> Cancelling(CancellationTokenSource cancellation) =>
        _ =>
        {
            cancellation.Cancel();
            throw new TaskCanceledException("A task was canceled.", null, cancellation.Token);
        };
}
