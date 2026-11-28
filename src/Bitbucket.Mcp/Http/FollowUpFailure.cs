using System.Globalization;
using System.Net;

namespace Bitbucket.Mcp.Http;

/// <summary>
/// Tells which failures of a request made after the answer is already in hand may be absorbed
/// rather than discard that answer (D32).
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of request come after the answer. A <b>look</b> follows something that is under way —
/// a queued merge, a running pipeline — and only a <see cref="IsTransient">transient</see>
/// failure may be absorbed: any other refusal is Bitbucket's answer about the thing followed, such
/// as the <c>400</c> a merge task gives when the merge fails, and must surface. An <b>extra</b> is a
/// courtesy beside the answer — one report's annotations, a step's test report — and every failure
/// may be absorbed but the two that mean the credential itself is the problem, which the caller has
/// to fix and <c>ToolErrors</c> explains.
/// </para>
/// <para>
/// Cancellation is never absorbed, and neither is a sign-in that is needed: neither is a
/// <see cref="BitbucketApiException"/>, a timeout or a network failure.
/// </para>
/// </remarks>
internal static class FollowUpFailure
{
    /// <summary>
    /// Whether the request failed for want of an answer rather than with one: a server error, a
    /// <c>408</c> or <c>429</c> that outlasted <see cref="RetryHandler"/>'s retries, a timeout, or
    /// the network.
    /// </summary>
    internal static bool IsTransient(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        BitbucketApiException api => (int) api.StatusCode >= 500
            || api.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        OperationCanceledException { InnerException: TimeoutException } => !cancellationToken.IsCancellationRequested,
        _ => IsNetworkFailure(exception),
    };

    /// <summary>
    /// Whether the network failed the request between this server and Bitbucket, rather than
    /// Bitbucket answering it: a name that did not resolve, a connection refused or reset, TLS, a
    /// proxy. <see cref="RetryHandler"/> retries both types, so one that reaches a caller outlasted
    /// the retries, or broke while an answer's body was arriving, which nothing retries.
    /// </summary>
    internal static bool IsNetworkFailure(Exception exception) =>
        exception is HttpRequestException or IOException;

    /// <summary>
    /// Whether an extra the caller asked for beside the answer may be given up: any transient
    /// failure, and any refusal but <c>401</c> and <c>403</c>.
    /// </summary>
    internal static bool IsUnreadableExtra(Exception exception, CancellationToken cancellationToken) =>
        IsTransient(exception, cancellationToken)
        || exception is BitbucketApiException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) };

    /// <summary>Why the request failed, in a few words, for a hint.</summary>
    internal static string Describe(Exception exception) => exception switch
    {
        BitbucketApiException { StatusCode: < HttpStatusCode.BadRequest } => "Bitbucket's answer could not be read",
        BitbucketApiException api => string.Create(CultureInfo.InvariantCulture, $"Bitbucket answered {(int) api.StatusCode}"),
        OperationCanceledException => "Bitbucket did not answer in time",
        _ => "Bitbucket could not be reached",
    };
}
