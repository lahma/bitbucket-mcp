using System.Globalization;
using System.Net;

namespace Bitbucket.Mcp.Http;

/// <summary>
/// Bounds one exchange with Bitbucket — every attempt <see cref="RetryHandler"/> makes, every wait
/// between them, and the response body to its last byte — and reports running out of time as a
/// timeout.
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
/// <b>The body is inside the budget.</b> Every request is sent with
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so the send returns at the headers, and a
/// bound that ended there — <see cref="HttpClient.Timeout"/>'s included — would leave a body that
/// stops arriving part way to wait on nothing but the caller's cancellation:
/// <see cref="SocketsHttpHandler"/> has no idle read timeout. The response therefore travels up with
/// its content wrapped, and every read of it runs under the same deadline, which ends when the
/// response is disposed.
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
        // Not a using: on success the deadline goes up with the response and is disposed with it.
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);

        HttpResponseMessage response;

        try
        {
            response = await base.SendAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            deadline.Dispose();

            throw TimedOut("answer", ex);
        }
        catch
        {
            deadline.Dispose();

            throw;
        }

        response.Content = new DeadlineContent(response.Content, deadline, this);

        return response;
    }

    /// <param name="what">What Bitbucket did not do in time: "answer", or "finish its answer".</param>
    /// <param name="inner">The cancellation the deadline caused.</param>
    private TaskCanceledException TimedOut(string what, Exception inner)
    {
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Bitbucket did not {what} within the request timeout of {_timeout.TotalSeconds} seconds.");

        return new TaskCanceledException(message, new TimeoutException(message, inner));
    }

    /// <summary>
    /// A response body read under the deadline of the exchange that brought it. It owns the
    /// deadline, and disposing the response disposes both.
    /// </summary>
    private sealed class DeadlineContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly CancellationTokenSource _deadline;
        private readonly CancellationToken _deadlineToken;
        private readonly RequestTimeoutHandler _handler;

        internal DeadlineContent(HttpContent inner, CancellationTokenSource deadline, RequestTimeoutHandler handler)
        {
            _inner = inner;
            _deadline = deadline;
            _deadlineToken = deadline.Token;
            _handler = handler;

            // Content-Range, Content-Type and the rest are read off the response by the client. A
            // length the inner content computes lazily is not among these; TryComputeLength asks.
            foreach (var header in inner.Headers)
            {
                _ = Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        /// <summary>
        /// Runs one read of the body under the deadline and the caller's token together, and turns
        /// the deadline running out into the timeout. A cancellation the caller asked for stays one.
        /// </summary>
        internal async Task<T> UnderDeadlineAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadlineToken);

            try
            {
                return await read(linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is (OperationCanceledException or IOException)
                && _deadlineToken.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                throw _handler.TimedOut("finish its answer", ex);
            }
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            var stream = await UnderDeadlineAsync(_inner.ReadAsStreamAsync, cancellationToken).ConfigureAwait(false);

            return new DeadlineStream(stream, this);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            UnderDeadlineAsync(
                async token =>
                {
                    await _inner.CopyToAsync(stream, context, token).ConfigureAwait(false);
                    return true;
                },
                cancellationToken);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            var known = _inner.Headers.ContentLength;
            length = known.GetValueOrDefault();

            return known.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _deadline.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// The body's stream, each asynchronous read of it under the deadline. A synchronous read
    /// passes straight through, unbounded, because a synchronous read takes no token: nothing in
    /// this server reads a response synchronously.
    /// </summary>
    private sealed class DeadlineStream(Stream inner, DeadlineContent content) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(content.UnderDeadlineAsync(token => inner.ReadAsync(buffer, token).AsTask(), cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
