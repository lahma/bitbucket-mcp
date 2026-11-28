using System.Net;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Http;

namespace Bitbucket.Mcp.Tests.Http;

/// <summary>
/// Which failures of a request made after the answer may be absorbed (D32). A look at something
/// under way may lose only a failure to answer; an extra beside the answer may lose anything but
/// the credential's own refusal. Cancellation and a needed sign-in are never absorbed.
/// </summary>
public sealed class FollowUpFailureTests
{
    [TestCase(HttpStatusCode.InternalServerError, true, true)]
    [TestCase(HttpStatusCode.ServiceUnavailable, true, true)]
    [TestCase(HttpStatusCode.TooManyRequests, true, true)]
    [TestCase(HttpStatusCode.RequestTimeout, true, true)]
    [TestCase(HttpStatusCode.BadRequest, false, true)]
    [TestCase(HttpStatusCode.NotFound, false, true)]
    [TestCase(HttpStatusCode.Conflict, false, true)]
    [TestCase(HttpStatusCode.Unauthorized, false, false)]
    [TestCase(HttpStatusCode.Forbidden, false, false)]
    public void AnApiFailureIsTransientOnlyForWantOfAnAnswer(HttpStatusCode status, bool transient, bool extra)
    {
        var failure = new BitbucketApiException(status, error: null, rawBody: null, retryAttempts: 0);

        Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.EqualTo(transient));
        Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.EqualTo(extra));
        Assert.That(FollowUpFailure.Describe(failure), Is.EqualTo($"Bitbucket answered {(int) status}"));
    }

    [Test]
    public void ASuccessWhoseBodyCouldNotBeReadIsAnUnreadableExtraOnly()
    {
        var failure = new BitbucketApiException(HttpStatusCode.OK, error: null, rawBody: null, retryAttempts: 0);

        Assert.That(FollowUpFailure.IsTransient(failure, CancellationToken.None), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(failure, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(failure), Is.EqualTo("Bitbucket's answer could not be read"));
    }

    /// <summary>The shape <c>RequestTimeoutHandler</c> and <c>HttpClient</c> both throw.</summary>
    [Test]
    public void ARequestTimeoutIsTransient()
    {
        var timeout = new TaskCanceledException("timed out", new TimeoutException("timed out"));

        Assert.That(FollowUpFailure.IsTransient(timeout, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.IsUnreadableExtra(timeout, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(timeout), Is.EqualTo("Bitbucket did not answer in time"));
    }

    [Test]
    public void ANetworkFailureIsTransient()
    {
        var reset = new HttpRequestException("The connection was reset.");

        Assert.That(FollowUpFailure.IsTransient(reset, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.Describe(reset), Is.EqualTo("Bitbucket could not be reached"));
    }

    /// <summary>An answer whose body broke while it was arriving got no answer either.</summary>
    [Test]
    public void ABodyThatBrokeIsTransient()
    {
        var broken = new IOException("The response ended prematurely.");

        Assert.That(FollowUpFailure.IsNetworkFailure(broken), Is.True);
        Assert.That(FollowUpFailure.IsTransient(broken, CancellationToken.None), Is.True);
        Assert.That(FollowUpFailure.IsUnreadableExtra(broken, CancellationToken.None), Is.True);
    }

    [Test]
    public void TheCallersCancellationIsNeverAbsorbed()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var byCaller = new OperationCanceledException(cancelled.Token);

        // A timeout that lands after the caller cancelled is the cancellation, not a timeout.
        var timeoutAfterCancel = new TaskCanceledException("timed out", new TimeoutException("timed out"));

        Assert.That(FollowUpFailure.IsTransient(byCaller, cancelled.Token), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(byCaller, cancelled.Token), Is.False);
        Assert.That(FollowUpFailure.IsTransient(timeoutAfterCancel, cancelled.Token), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(timeoutAfterCancel, cancelled.Token), Is.False);
    }

    [Test]
    public void ANeededSignInIsNeverAbsorbed()
    {
        var signIn = new AuthenticationRequiredException(AuthenticationRequiredReason.NoCachedToken);

        Assert.That(FollowUpFailure.IsTransient(signIn, CancellationToken.None), Is.False);
        Assert.That(FollowUpFailure.IsUnreadableExtra(signIn, CancellationToken.None), Is.False);
    }
}
