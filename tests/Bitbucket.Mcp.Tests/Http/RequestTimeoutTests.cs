using System.Net.Http.Headers;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Tools;
using Bitbucket.Mcp.Tools;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;

namespace Bitbucket.Mcp.Tests.Http;

/// <summary>
/// The request timeout bounds what Bitbucket is slow at, and nothing the user is slow at.
/// </summary>
/// <remarks>
/// A sign-in a tool call starts (D29) runs inside the handler chain, while the client waits for the
/// credential — and in the client a user reads the prompt, opens the link and grants access, which
/// can take longer than any sensible bound on an HTTP request. That wait is bounded by
/// <c>BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS</c> and the call's own cancellation; the request timeout
/// starts only once there is a request to send. The tests use a timeout of a fraction of a second,
/// so that "longer than the timeout" costs real time measured in milliseconds.
/// </remarks>
public sealed class RequestTimeoutTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(200);

    [Test]
    public async Task ASignInLongerThanTheRequestTimeoutStillCompletesTheCall()
    {
        using var transport = new StubHttpMessageHandler();
        transport.EnqueueJson(ToolFixtures.PullRequestDetail);

        var signIn = new SlowSignIn(ShortTimeout * 4);

        using var client = new BitbucketApiClient(
            signIn,
            NullLoggerFactory.Instance,
            transport,
            requestTimeout: ShortTimeout);

        var pullRequest = await client.GetPullRequestAsync("acme", "widgets", 42, Token);

        Assert.That(pullRequest.Id, Is.EqualTo(42));
        Assert.That(Expect.Single(transport.Requests).Headers["Authorization"], Is.EqualTo("Bearer signed-in"));
    }

    /// <summary>
    /// Bitbucket accepts the connection and never answers. The call ends at the timeout, with the
    /// error that says Bitbucket was too slow and what to ask for instead — not as a cancellation
    /// the caller never asked for.
    /// </summary>
    [Test]
    public async Task AnAttemptBitbucketDoesNotAnswerStillEndsInTheTimeoutError()
    {
        using var transport = new UnansweredTransport();

        using var client = new BitbucketApiClient(
            new StubCredentialProvider(),
            NullLoggerFactory.Instance,
            transport,
            requestTimeout: ShortTimeout);

        var failure = await Expect.ThrowsAsync<McpException>(async () =>
            await PullRequestReadTools.GetPullRequestAsync(client, ToolTestHost.CreateOptions(), "widgets", 42, "acme", Token));

        Assert.That(failure.Message, Does.StartWith("Bitbucket did not answer in time (the request timed out)."));
        Assert.That(failure.InnerException, Is.InstanceOf<TaskCanceledException>());
        Assert.That(failure.InnerException!.InnerException, Is.InstanceOf<TimeoutException>());

        // A timeout is not retried: the budget is spent, and a second wait would only double it.
        Assert.That(transport.Attempts, Is.EqualTo(1));
    }

    /// <summary>
    /// The timeout of a plain <see cref="HttpClient"/> — the token endpoint's — is a timeout too,
    /// although the runtime stamps it with a cancelled token of its own, which on its own reads as
    /// the caller cancelling. Driven through a real client, so the shape asserted on is the
    /// runtime's and not a copy of it.
    /// </summary>
    [Test]
    public async Task AnHttpClientsOwnTimeoutIsTheTimeoutErrorAndNotACancellation()
    {
        using var http = new HttpClient(new UnansweredTransport()) { Timeout = ShortTimeout };

        var failure = await Expect.ThrowsAsync<McpException>(async () =>
            await ToolErrors.ExecuteAsync(
                new ToolCallContext("getPullRequest", "acme", "widgets", 42),
                () => http.GetAsync(new Uri("https://api.bitbucket.org/2.0/user"), Token)));

        Assert.That(failure.Message, Does.StartWith("Bitbucket did not answer in time (the request timed out)."));
    }

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    /// <summary>A credential that takes a while to arrive, like a sign-in the user is working through.</summary>
    private sealed class SlowSignIn(TimeSpan duration) : ICredentialProvider
    {
        public async ValueTask<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(duration, cancellationToken);

            return new("Bearer", "signed-in");
        }

        public ValueTask InvalidateAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public string Describe() => "a slow sign-in";
    }

    /// <summary>A Bitbucket that takes the request and never answers it.</summary>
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
