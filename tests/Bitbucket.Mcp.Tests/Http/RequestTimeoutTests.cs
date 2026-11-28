using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Authentication;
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
/// starts only once there is a request to send, and ends only once the response body has arrived:
/// every request is sent with <c>ResponseHeadersRead</c>, so a bound that ended at the headers would
/// leave a body that stops arriving to wait on the caller alone. The tests use a timeout of a
/// fraction of a second, so that "longer than the timeout" costs real time measured in milliseconds,
/// and a caller that gives up only after ten seconds, so that a body nothing bounds fails the test
/// rather than hanging it.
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
    /// Bitbucket sends the headers and the start of the body, then nothing more. The call ends at the
    /// request timeout with the timeout error, not when the caller gives up.
    /// </summary>
    [Test]
    public async Task ABodyThatStopsArrivingEndsInTheTimeoutError()
    {
        using var transport = new StubHttpMessageHandler();
        transport.Enqueue(_ => Stalling(HttpStatusCode.OK, """{"id": 42, "title": "Add """));

        using var client = new BitbucketApiClient(
            new StubCredentialProvider(),
            NullLoggerFactory.Instance,
            transport,
            requestTimeout: ShortTimeout);

        using var caller = CallerGivingUpLate();

        var failure = await Expect.ThrowsAsync<McpException>(async () =>
            await PullRequestReadTools.GetPullRequestAsync(client, ToolTestHost.CreateOptions(), "widgets", 42, "acme", caller.Token));

        Assert.That(failure.Message, Does.StartWith("Bitbucket did not answer in time (the request timed out)."));
        Assert.That(failure.InnerException, Is.InstanceOf<TaskCanceledException>());
        Assert.That(failure.InnerException!.InnerException, Is.InstanceOf<TimeoutException>());
        Assert.That(failure.InnerException.Message, Does.Contain("did not finish its answer within the request timeout"));
    }

    /// <summary>
    /// The same for a log, which is streamed into the reducer rather than parsed: the stall comes
    /// in the middle of a ranged tail.
    /// </summary>
    [Test]
    public async Task ALogThatStopsArrivingEndsInTheTimeoutError()
    {
        using var transport = new StubHttpMessageHandler();
        transport.Enqueue(_ =>
        {
            var response = Stalling(HttpStatusCode.PartialContent, "partial line\n+ dotnet test\n");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(900, 999, 1000);

            return response;
        });

        using var client = new BitbucketApiClient(
            new StubCredentialProvider(),
            NullLoggerFactory.Instance,
            transport,
            requestTimeout: ShortTimeout);

        using var caller = CallerGivingUpLate();

        var failure = await Expect.ThrowsAsync<McpException>(async () =>
            await PipelineReadTools.GetPipelineStepLogAsync(
                client,
                ToolTestHost.CreateOptions(),
                "widgets",
                "8173",
                "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
                "acme",
                cancellationToken: caller.Token));

        Assert.That(failure.Message, Does.StartWith("Bitbucket did not answer in time (the request timed out)."));
        Assert.That(failure.InnerException!.InnerException, Is.InstanceOf<TimeoutException>());
    }

    /// <summary>
    /// A failure whose body stops arriving is still reported by its status, which says what went
    /// wrong; the body is only its detail.
    /// </summary>
    [Test]
    public async Task AFailureWhoseBodyStopsArrivingIsStillReportedByItsStatus()
    {
        using var transport = new StubHttpMessageHandler();
        transport.Enqueue(_ => Stalling(HttpStatusCode.NotFound, """{"type": "error", "error": """));

        using var client = new BitbucketApiClient(
            new StubCredentialProvider(),
            NullLoggerFactory.Instance,
            transport,
            requestTimeout: ShortTimeout);

        using var caller = CallerGivingUpLate();

        var failure = await Expect.ThrowsAsync<BitbucketApiException>(() =>
            client.GetPullRequestAsync("acme", "widgets", 42, caller.Token));

        Assert.That(failure.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    /// <summary>
    /// The token endpoint's client sends with <c>ResponseHeadersRead</c> too, so its timeout has to
    /// bound the body as well. A refresh that stalls there holds up every call waiting for the
    /// credential.
    /// </summary>
    [Test]
    public async Task ATokenAnswerThatStopsArrivingEndsInTheTimeout()
    {
        using var transport = new StubHttpMessageHandler();
        transport.Enqueue(_ => Stalling(HttpStatusCode.OK, """{"access_token": "acc"""));

        using var tokens = new OAuthTokenClient(
            AuthTestSupport.OAuthOptions("unused-token-file.json"),
            NullLoggerFactory.Instance,
            transport,
            AuthTestSupport.TokenEndpoint,
            requestTimeout: ShortTimeout);

        using var caller = CallerGivingUpLate();

        var failure = await Expect.ThrowsAsync<TaskCanceledException>(() => tokens.RefreshAsync("refresh-1", caller.Token));

        Assert.That(failure.InnerException, Is.InstanceOf<TimeoutException>());
    }

    /// <summary>
    /// The timeout of a plain <see cref="HttpClient"/> is a timeout too, although the runtime stamps
    /// it with a cancelled token of its own, which on its own reads as the caller cancelling.
    /// <see cref="RequestTimeoutHandler"/> copies this shape. Driven through a real client, so the
    /// shape asserted on is the runtime's and not a copy of it.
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

    /// <summary>
    /// A caller that gives up after ten seconds: long past the request timeout, so a call it ends
    /// was bounded by nothing else.
    /// </summary>
    private static CancellationTokenSource CallerGivingUpLate()
    {
        var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        caller.CancelAfter(TimeSpan.FromSeconds(10));

        return caller;
    }

    private static HttpResponseMessage Stalling(HttpStatusCode statusCode, string start) =>
        new(statusCode) { Content = new StallingContent(Encoding.UTF8.GetBytes(start)) };

    /// <summary>A body that sends its first bytes and then never another.</summary>
    private sealed class StallingContent(byte[] start) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StallingStream(start));

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(start, cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return false;
        }
    }

    /// <summary>The stream of <see cref="StallingContent"/>: its first bytes, then a read that never ends.</summary>
    private sealed class StallingStream(byte[] start) : Stream
    {
        private int _sent;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < start.Length)
            {
                var count = Math.Min(buffer.Length, start.Length - _sent);
                start.AsMemory(_sent, count).CopyTo(buffer);
                _sent += count;

                return count;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            throw new InvalidOperationException("An infinite wait ended without being cancelled.");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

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
