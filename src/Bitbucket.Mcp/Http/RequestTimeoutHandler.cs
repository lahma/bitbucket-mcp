using System.Globalization;

namespace Bitbucket.Mcp.Http;

/// <summary>
/// Bounds one exchange with Bitbucket — every attempt <see cref="RetryHandler"/> makes and every
/// wait between them, up to the response headers — and reports running out of time as a timeout.
/// </summary>
/// <remarks>
/// <para>
/// It is why <see cref="BitbucketApiClient"/>'s <see cref="HttpClient.Timeout"/> is infinite. That
/// timeout covers the whole handler chain, and <see cref="AuthenticationHandler"/> at its top is
/// where a credential is acquired: a refresh, or the browser sign-in a tool call starts, which
/// <c>BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS</c> bounds and in which a user reads the prompt, opens the
/// link and grants access (D29). Below <see cref="AuthenticationHandler"/>, the bound covers what
/// Bitbucket is slow at and nothing the user is slow at. Each send the handler above makes — the
/// first, the resend after a 401, each redirect hop — gets the whole budget.
/// </para>
/// <para>
/// Above <see cref="RetryHandler"/> rather than below it, so the budget is per exchange and not per
/// attempt: retries and their backoff spend it, and the longest a call waits on Bitbucket stays the
/// one budget instead of growing with every retry.
/// </para>
/// <para>
/// It runs on the system clock, not on an injected <see cref="TimeProvider"/>. The fake clocks the
/// retry tests use fire every timer at once so that no backoff is paid, which would also time out
/// every request; the timeout is tested with real milliseconds instead.
/// </para>
/// <para>
/// Running out is reported the way <see cref="HttpClient"/> reports its own timeout: a
/// <see cref="TaskCanceledException"/> around a <see cref="TimeoutException"/>, which is what tells
/// the tool layer that nobody cancelled the call, Bitbucket just did not answer.
/// </para>
/// </remarks>
internal sealed class RequestTimeoutHandler : DelegatingHandler
{
    private readonly TimeSpan _timeout;

    /// <param name="timeout">The budget of one exchange.</param>
    internal RequestTimeoutHandler(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        _timeout = timeout;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);

        try
        {
            return await base.SendAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var message = string.Create(
                CultureInfo.InvariantCulture,
                $"Bitbucket did not answer within the request timeout of {_timeout.TotalSeconds} seconds.");

            throw new TaskCanceledException(message, new TimeoutException(message, ex));
        }
    }
}
