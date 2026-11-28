using System.Globalization;
using System.Net;

using SonarQube.Mcp.Http;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// Tells which failures of a request made after the answer is already in hand may be absorbed
/// rather than discard that answer (D38).
/// </summary>
/// <remarks>
/// <para>
/// Three kinds of request come after the answer. A <b>look</b> follows something that is under way
/// — <c>waitForAnalysis</c>'s polls of an analysis — and only a <see cref="IsTransient">transient</see>
/// failure may be absorbed: any other refusal is SonarQube's answer about the thing followed, such as
/// the <c>404</c> of a scope that is not there, and must surface. An <b>extra</b> is a courtesy beside
/// the answer — the quality gate of a finished wait — and every failure may be absorbed but the two
/// that mean the credential itself is the problem, which the caller has to fix and
/// <see cref="ToolErrors"/> explains. A <b>read-back</b> follows a write SonarQube has already
/// performed, so every refusal may be absorbed, the credential's included: reported as an error, a
/// write that went through invites a second one.
/// </para>
/// <para>
/// Cancellation is never absorbed, and neither is a token that is missing or a failure of this server
/// itself: none of them is a <see cref="SonarApiException"/>, a timeout or a network failure. Once the
/// caller has cancelled, nothing is absorbed at all, so a failure that raced the cancellation is the
/// cancellation.
/// </para>
/// </remarks>
internal static class FollowUpFailure
{
    /// <summary>
    /// Whether the request failed for want of an answer rather than with one: a server error, a
    /// <c>408</c> or <c>429</c> that outlasted <see cref="RetryHandler"/>'s retries, a timeout
    /// (<see cref="ToolErrors.IsTimeout"/>, C20), or the network.
    /// </summary>
    /// <param name="exception">What the request threw.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    internal static bool IsTransient(Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            OperationCanceledException cancelled => ToolErrors.IsTimeout(cancelled, cancellationToken),
            _ when cancellationToken.IsCancellationRequested => false,
            SonarApiException api => (int) api.StatusCode >= 500
                || api.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
            _ => IsNetworkFailure(exception),
        };
    }

    /// <summary>
    /// Whether the request failed in the network between this server and SonarQube rather than with
    /// an answer: a host that did not resolve, a connection refused or reset, TLS, a proxy. Both types
    /// are what <see cref="RetryHandler"/> retries, so one that reaches a caller outlasted the retries
    /// — or broke while an answer's body was being read, which nothing retries. The one rule
    /// <see cref="IsTransient"/> and <see cref="ToolErrors"/>' message for it apply.
    /// </summary>
    /// <param name="exception">What the request threw.</param>
    internal static bool IsNetworkFailure(Exception exception) =>
        exception is HttpRequestException or IOException;

    /// <summary>
    /// Whether an extra the caller gets beside the answer may be given up: any transient failure, and
    /// any refusal but <c>401</c> and <c>403</c>.
    /// </summary>
    /// <param name="exception">What the request threw.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    internal static bool IsUnreadableExtra(Exception exception, CancellationToken cancellationToken) =>
        IsTransient(exception, cancellationToken)
        || (!cancellationToken.IsCancellationRequested
            && exception is SonarApiException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) });

    /// <summary>
    /// Whether the read-back after a write SonarQube has already performed may be given up: any
    /// transient failure, and any refusal, <c>401</c> and <c>403</c> included.
    /// </summary>
    /// <param name="exception">What the request threw.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    internal static bool IsUnreadableReadBack(Exception exception, CancellationToken cancellationToken) =>
        IsTransient(exception, cancellationToken)
        || (!cancellationToken.IsCancellationRequested && exception is SonarApiException);

    /// <summary>Why the request failed, in a few words, for a note or a log line.</summary>
    /// <param name="exception">What the request threw, which one of the three predicates absorbed.</param>
    internal static string Describe(Exception exception) => exception switch
    {
        SonarApiException { StatusCode: < HttpStatusCode.MultipleChoices } => "SonarQube Cloud's answer could not be read",
        SonarApiException api => string.Create(CultureInfo.InvariantCulture, $"SonarQube Cloud answered {(int) api.StatusCode}"),
        OperationCanceledException => "SonarQube Cloud did not answer in time",
        _ => "SonarQube Cloud could not be reached",
    };
}
