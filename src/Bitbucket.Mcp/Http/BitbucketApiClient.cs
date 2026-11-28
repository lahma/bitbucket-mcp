using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Http.Models;
using Bitbucket.Mcp.Pipelines;

using Microsoft.Extensions.Logging;

namespace Bitbucket.Mcp.Http;

/// <summary>
/// The only thing in this server that talks to Bitbucket. One instance, one
/// <see cref="HttpClient"/>, one hand-built handler chain (D5 — no
/// <c>IHttpClientFactory</c>, which exists to manage many named clients we do not have).
/// </summary>
/// <remarks>
/// <para>
/// The chain is <see cref="AuthenticationHandler"/> → <see cref="RequestTimeoutHandler"/> →
/// <see cref="RetryHandler"/> → <see cref="SocketsHttpHandler"/>, built here rather than by DI so
/// that the ordering is visible in one place. It is load-bearing twice over: the 401 refresh and
/// redirect following happen in the outermost handler, and the request timeout sits below it, so
/// that it bounds Bitbucket and not a sign-in the credential is waiting on (D29).
/// </para>
/// <para>
/// Every response is deserialised straight from the response stream through
/// <see cref="BitbucketWireJsonContext"/>, and every request body is serialised to UTF-8 bytes
/// through the same context. No intermediate JSON strings exist anywhere on the success path; the
/// one place a body becomes a string is a failed request, where the raw text is what makes the
/// error diagnosable.
/// </para>
/// <para>
/// Failures: a non-2xx response becomes a <see cref="BitbucketApiException"/> carrying the status
/// (including Bitbucket's non-standard <c>555</c> for an oversized diff), the parsed error envelope
/// when the body was JSON, the raw body capped at 16 KiB, and how many retries the request already
/// cost. Transport failures that outlived the retry budget propagate as
/// <see cref="HttpRequestException"/>, and a missing or unusable credential as
/// <see cref="AuthenticationRequiredException"/> — both unwrapped, so the tool-layer funnel can
/// tell them apart.
/// </para>
/// </remarks>
internal sealed class BitbucketApiClient : IDisposable
{
    /// <summary>The Bitbucket Cloud REST API 2.0 root. Every relative URL is resolved against it.</summary>
    internal static readonly Uri DefaultBaseAddress = new("https://api.bitbucket.org/2.0/");

    /// <summary>
    /// What one exchange with Bitbucket may take, its retries and its response body included
    /// (<see cref="RequestTimeoutHandler"/>).
    /// Generous because a large diffstat is genuinely slow; the connect phase is bounded far more
    /// tightly by the transport.
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(100);

    /// <summary>The length of a full SHA-1 commit hash, the only form a pipelines filter matches.</summary>
    private const int FullCommitHashLength = 40;

    /// <summary>Bitbucket's hard ceiling on <c>pagelen</c>.</summary>
    private const int MaxPageSize = 100;

    private const string ProjectUrl = "https://github.com/lahma/bitbucket-mcp";

    /// <summary>
    /// How long <see cref="MergeAsync"/> waits between looks at a merge task by default, and so how
    /// many looks it takes: 25 seconds in all. Long enough for a merge that merely ran past
    /// Bitbucket's synchronous timeout; short enough to stay inside the tool-call timeouts MCP
    /// clients apply. A merge queue can hold a pull request for as long as its builds take, which no
    /// synchronous tool call should wait out — that case comes back as the task, unless the call runs
    /// as an MCP task and passes a longer schedule (D28).
    /// </summary>
    internal static readonly TimeSpan[] MergeTaskPollDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5),
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;

    /// <summary>
    /// The same clock <see cref="RetryHandler"/> uses, kept because an HTTP-date <c>Retry-After</c>
    /// on the response that finally failed is only a number of seconds relative to "now".
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// The production constructor: builds its own transport. This is the one the container binds —
    /// the test constructor below cannot be satisfied from the service collection because
    /// <see cref="HttpMessageHandler"/> is not registered.
    /// </summary>
    /// <param name="credentialProvider">Supplies the <c>Authorization</c> header per request.</param>
    /// <param name="loggerFactory">Source of the handlers' loggers.</param>
    /// <param name="timeProvider">
    /// The container's clock, which the retry backoff and every wait this client makes sleep on.
    /// </param>
    internal BitbucketApiClient(
        ICredentialProvider credentialProvider,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider = null)
        : this(credentialProvider, loggerFactory, CreateTransport(), baseAddress: null, timeProvider)
    {
    }

    /// <summary>
    /// The test constructor: takes the innermost handler and, optionally, a different base address
    /// and clock.
    /// </summary>
    /// <param name="credentialProvider">Supplies the <c>Authorization</c> header per request.</param>
    /// <param name="loggerFactory">Source of the handlers' loggers.</param>
    /// <param name="transport">
    /// The innermost handler. Disposed with this client. In production this is a
    /// <see cref="SocketsHttpHandler"/>; in tests, a stub.
    /// </param>
    /// <param name="baseAddress">
    /// Overrides <see cref="DefaultBaseAddress"/>. Note that pagination cursors are validated
    /// against the real API host regardless (see <see cref="BitbucketCursor"/>), so fixtures should
    /// still use <c>https://api.bitbucket.org/2.0/…</c> in their <c>next</c> links.
    /// </param>
    /// <param name="timeProvider">Clock and delay source for <see cref="RetryHandler"/>.</param>
    /// <param name="requestTimeout">Overrides <see cref="RequestTimeout"/>.</param>
    internal BitbucketApiClient(
        ICredentialProvider credentialProvider,
        ILoggerFactory loggerFactory,
        HttpMessageHandler transport,
        Uri? baseAddress = null,
        TimeProvider? timeProvider = null,
        TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(credentialProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(transport);

        _logger = loggerFactory.CreateLogger<BitbucketApiClient>();
        _timeProvider = timeProvider ?? TimeProvider.System;

        var retry = new RetryHandler(loggerFactory.CreateLogger<RetryHandler>(), timeProvider)
        {
            InnerHandler = transport,
        };

        var timeout = new RequestTimeoutHandler(requestTimeout ?? RequestTimeout)
        {
            InnerHandler = retry,
        };

        var authentication = new AuthenticationHandler(credentialProvider, loggerFactory.CreateLogger<AuthenticationHandler>())
        {
            InnerHandler = timeout,
        };

        _httpClient = new HttpClient(authentication, disposeHandler: true)
        {
            BaseAddress = baseAddress ?? DefaultBaseAddress,

            // Infinite, because this one would also bound AuthenticationHandler, and with it a
            // sign-in the user is still working through. RequestTimeoutHandler bounds Bitbucket.
            Timeout = Timeout.InfiniteTimeSpan,
        };

        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // TryParseAdd rather than Add: a malformed User-Agent is not worth failing every request
        // over, and the version string comes from an assembly attribute we do not fully control.
        _ = _httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd(
            $"{ServerVersion.Name}/{ServerVersion.Value} (+{ProjectUrl})");

        // Deliberately absent: DefaultRequestHeaders.Authorization. See AuthenticationHandler.
    }

    /// <summary>
    /// Lists pull requests, newest activity first unless <paramref name="sort"/> says otherwise.
    /// </summary>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="states">
    /// States to include (<c>OPEN</c>, <c>MERGED</c>, <c>DECLINED</c>, <c>SUPERSEDED</c>). Empty or
    /// <see langword="null"/> leaves Bitbucket's default, which is open pull requests only.
    /// </param>
    /// <param name="author">
    /// Restricts to one author. A value in Bitbucket's braced UUID form is matched against
    /// <c>author.uuid</c>; anything else against <c>author.nickname</c>.
    /// </param>
    /// <param name="sourceBranch">
    /// Restricts to pull requests opened from one branch, matched against <c>source.branch.name</c>.
    /// The name is quoted and escaped like any other literal.
    /// </param>
    /// <param name="reviewer">
    /// Restricts to pull requests with this reviewer, matched like <paramref name="author"/> against
    /// <c>reviewers.uuid</c> or <c>reviewers.nickname</c>.
    /// </param>
    /// <param name="destinationBranch">
    /// Restricts to pull requests into one branch, matched against <c>destination.branch.name</c>.
    /// </param>
    /// <param name="query">An extra BBQL fragment, combined with the rest using <c>AND</c>.</param>
    /// <param name="sort">A sort field, for example <c>-updated_on</c>.</param>
    /// <param name="pageSize">Items per page; clamped to 1–100.</param>
    /// <param name="cursor">
    /// A cursor from a previous page. When present every other filter argument is ignored — the
    /// cursor already encodes the original query.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<PullRequestSummaryDto>> ListPullRequestsAsync(
        string workspace,
        string repositorySlug,
        IReadOnlyList<string>? states = null,
        string? author = null,
        string? sourceBranch = null,
        string? reviewer = null,
        string? destinationBranch = null,
        string? query = null,
        string? sort = null,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : BitbucketRequestBuilder.Repository(workspace, repositorySlug)
                .Segment("pullrequests")
                .Query("fields", FieldSets.PullRequestList)
                .Query("q", BuildPullRequestQuery(states, author, sourceBranch, reviewer, destinationBranch, query))
                .Query("sort", sort)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.PullRequestSummaryPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Fetches one pull request in full.</summary>
    internal Task<PullRequestDto> GetPullRequestAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        GetPullRequestAsync(workspace, repositorySlug, pullRequestId, FieldSets.PullRequestDetail, cancellationToken);

    /// <summary>
    /// Fetches only where a pull request's source branch stands, and the repository that holds it:
    /// what a diff since an earlier commit needs, and nothing else.
    /// </summary>
    internal Task<PullRequestDto> GetPullRequestSourceAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        GetPullRequestAsync(workspace, repositorySlug, pullRequestId, FieldSets.PullRequestSource, cancellationToken);

    /// <summary>
    /// Lists the files a pull request touches, with per-file line counts. Always the first call of
    /// a diff workflow: it is paginated, cheap, and still works on pull requests whose full diff
    /// answers <c>555</c>.
    /// </summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal Task<Page<DiffStatEntryDto>> GetDiffStatAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        GetDiffStatAsync(
            PullRequest(workspace, repositorySlug, pullRequestId).Segment("diffstat"),
            pageSize,
            cursor,
            cancellationToken);

    /// <summary>
    /// Lists the files that differ between two commits, with per-file line counts — the diffstat of
    /// <paramref name="range"/> alone, whatever the branches around it did.
    /// </summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal Task<Page<DiffStatEntryDto>> GetDiffStatAsync(
        string workspace,
        string repositorySlug,
        CommitRange range,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        GetDiffStatAsync(
            Range(workspace, repositorySlug, "diffstat", range),
            pageSize,
            cursor,
            cancellationToken);

    /// <summary>
    /// Asks for the best common ancestor of a range's two commits, which is
    /// <see cref="CommitRange.From"/> itself when the range only moves forward. The hash comes back
    /// in full whatever the spec abbreviated, and a commit the repository does not have answers
    /// <c>404</c> — as the diff and diffstat of the same spec do.
    /// </summary>
    internal async Task<CommitRefDto> GetMergeBaseAsync(
        string workspace,
        string repositorySlug,
        CommitRange range,
        CancellationToken cancellationToken = default)
    {
        var url = BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("merge-base")
            .Segment(range.Spec)
            .Query("fields", FieldSets.MergeBase)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.CommitRefDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the raw unified diff, optionally narrowed to specific files.
    /// </summary>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    /// <param name="paths">
    /// Repository-relative paths, exactly as diffstat reported them. Each becomes its own
    /// <c>path=</c> parameter. Empty or <see langword="null"/> asks for the whole diff, which is
    /// what returns <c>555</c> on a large pull request — hence the diffstat-first rule.
    /// </param>
    /// <param name="contextLines">Context lines around each hunk.</param>
    /// <param name="ignoreWhitespace">Whether to ignore whitespace-only changes.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The diff as text; never JSON.</returns>
    internal Task<string> GetDiffAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        IReadOnlyList<string>? paths = null,
        int? contextLines = null,
        bool? ignoreWhitespace = null,
        CancellationToken cancellationToken = default) =>
        GetDiffAsync(
            PullRequest(workspace, repositorySlug, pullRequestId).Segment("diff"),
            paths,
            contextLines,
            ignoreWhitespace,
            cancellationToken);

    /// <summary>
    /// Fetches the raw unified diff between two commits, optionally narrowed to specific files —
    /// <paramref name="range"/>'s own diff, as <c>git diff</c> of the same two commits shows it.
    /// </summary>
    /// <returns>The diff as text; never JSON.</returns>
    internal Task<string> GetDiffAsync(
        string workspace,
        string repositorySlug,
        CommitRange range,
        IReadOnlyList<string>? paths = null,
        int? contextLines = null,
        bool? ignoreWhitespace = null,
        CancellationToken cancellationToken = default) =>
        GetDiffAsync(
            Range(workspace, repositorySlug, "diff", range),
            paths,
            contextLines,
            ignoreWhitespace,
            cancellationToken);

    /// <summary>The shared body of both diff reads: the file selection, the options, the text.</summary>
    private async Task<string> GetDiffAsync(
        BitbucketRequestBuilder endpoint,
        IReadOnlyList<string>? paths,
        int? contextLines,
        bool? ignoreWhitespace,
        CancellationToken cancellationToken)
    {
        var url = endpoint
            .QueryEach("path", paths)
            .Query("context", contextLines)
            .Query("ignore_whitespace", ignoreWhitespace)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        // Overrides the client-wide JSON default: this endpoint answers with text, after a 302 to
        // another path on the API host. A request-level Accept header suppresses the default one
        // entirely, and AuthenticationHandler carries it across the redirect.
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));

        return await SendTextAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists a pull request's comments, general and inline, including deleted ones — Bitbucket
    /// returns those with blanked content to keep threads intact, and the caller filters them.
    /// </summary>
    /// <remarks>
    /// Not with <c>q=deleted=false</c>, which would keep a page from coming back short: the comments
    /// endpoint documents no query filter for it, and an Atlassian Community report says it does not
    /// work. Sending it unverified risks failing every comment read; verify it against a live
    /// workspace before adding it.
    /// </remarks>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<CommentDto>> GetCommentsAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : PullRequest(workspace, repositorySlug, pullRequestId)
                .Segment("comments")
                .Query("fields", FieldSets.Comments)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.CommentPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Opens a pull request.</summary>
    internal async Task<PullRequestDto> CreatePullRequestAsync(
        string workspace,
        string repositorySlug,
        CreatePullRequestRequest body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var url = BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("pullrequests")
            .Query("fields", FieldSets.PullRequestDetail)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.CreatePullRequestRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PullRequestDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Partially updates a pull request. Fields left unset on <paramref name="body"/> are omitted
    /// from the request and keep their current values — except <c>reviewers</c>, which replaces the
    /// whole list when sent.
    /// </summary>
    internal async Task<PullRequestDto> UpdatePullRequestAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        UpdatePullRequestRequest body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Query("fields", FieldSets.PullRequestDetail)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.UpdatePullRequestRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PullRequestDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Posts a comment — general, inline, or a reply, depending on <paramref name="body"/>.</summary>
    internal async Task<CommentDto> AddCommentAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CommentRequest body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("comments")
            .Query("fields", FieldSets.Comment)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.CommentRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.CommentDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces a comment's text. Only its author may; an inline comment keeps its anchor.
    /// </summary>
    internal async Task<CommentDto> UpdateCommentAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long commentId,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var url = Comment(workspace, repositorySlug, pullRequestId, commentId)
            .Query("fields", FieldSets.Comment)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = JsonBody(
                new CommentRequest { Content = new CommentContentRequest { Raw = content } },
                BitbucketWireJsonContext.Default.CommentRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.CommentDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a comment. Bitbucket keeps a deleted comment in its thread with the text blanked, so
    /// replies to it stay where they were.
    /// </summary>
    internal async Task DeleteCommentAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long commentId,
        CancellationToken cancellationToken = default)
    {
        var url = Comment(workspace, repositorySlug, pullRequestId, commentId).Build();

        using var request = new HttpRequestMessage(HttpMethod.Delete, url);

        await SendNoContentAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a comment thread resolved as the authenticated user.
    /// </summary>
    /// <remarks>
    /// Bitbucket answers with the resolution record — <c>user</c> and <c>created_on</c> — not with
    /// the comment. It answers <c>409</c> when the thread is already resolved, and <c>403</c> when
    /// the comment is not a top-level comment on the diff, which is the only kind that has a thread
    /// to resolve.
    /// </remarks>
    internal async Task<CommentResolutionDto> ResolveCommentAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long commentId,
        CancellationToken cancellationToken = default)
    {
        var url = Comment(workspace, repositorySlug, pullRequestId, commentId)
            .Segment("resolve")
            .Query("fields", FieldSets.CommentResolution)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.CommentResolutionDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reopens a resolved comment thread. Answers <c>204</c> with no body, and <c>404</c> when the
    /// thread was not resolved in the first place.
    /// </summary>
    internal async Task UnresolveCommentAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long commentId,
        CancellationToken cancellationToken = default)
    {
        var url = Comment(workspace, repositorySlug, pullRequestId, commentId)
            .Segment("resolve")
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Delete, url);

        await SendNoContentAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the repository's effective default reviewers — its own, plus the ones inherited from
    /// its project.
    /// </summary>
    /// <remarks>
    /// The <c>effective-</c> variant, not plain <c>default-reviewers</c>, because a repository in a
    /// project that configures reviewers centrally has none of its own and the plain endpoint then
    /// answers with an empty list. Each entry is a wrapper carrying the account and where the rule
    /// came from.
    /// </remarks>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<DefaultReviewerDto>> ListDefaultReviewersAsync(
        string workspace,
        string repositorySlug,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : BitbucketRequestBuilder.Repository(workspace, repositorySlug)
                .Segment("effective-default-reviewers")
                .Query("fields", FieldSets.DefaultReviewers)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.DefaultReviewerPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lists the build statuses reported against a pull request's commits.</summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<CommitStatusDto>> ListStatusesAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : PullRequest(workspace, repositorySlug, pullRequestId)
                .Segment("statuses")
                .Query("fields", FieldSets.CommitStatuses)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.CommitStatusPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lists a repository's pipeline runs, newest first.</summary>
    /// <remarks>
    /// <c>status</c> is Bitbucket's own filter vocabulary (<c>PASSED</c>, <c>FAILED</c>, …), which
    /// is <b>not</b> the vocabulary its responses use — the tool layer translates before calling
    /// this, and refuses anything outside the set, because Bitbucket answers an unknown value with
    /// <c>200</c> and an empty page rather than an error.
    /// </remarks>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    /// <exception cref="UnknownCommitException">The repository has no commit <paramref name="commit"/>.</exception>
    internal async Task<Page<PipelineDto>> ListPipelinesAsync(
        string workspace,
        string repositorySlug,
        string? targetBranch = null,
        string? commit = null,
        string? status = null,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        // A cursor carries the filter of the page that made it, the full hash included.
        if (cursor is null && commit is not null)
        {
            commit = await ResolveCommitAsync(workspace, repositorySlug, commit, cancellationToken).ConfigureAwait(false);
        }

        var url = cursor is not null
            ? WithFields(DecodeCursor(cursor), FieldSets.Pipelines)
            : BitbucketRequestBuilder.Repository(workspace, repositorySlug)
                .Segment("pipelines")
                .Query("fields", FieldSets.Pipelines)
                .Query("sort", "-created_on")
                .Query("target.branch", targetBranch)
                .Query("target.commit.hash", commit)
                .Query("status", status)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.PipelinePage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The full hash of <paramref name="commit"/>, which may be abbreviated, as a filter on a
    /// repository's pipelines needs it.
    /// </summary>
    /// <remarks>
    /// Bitbucket matches <c>target.commit.hash</c> against the full 40 characters only: a run on
    /// <c>4cede84a72c6b3f6…</c> is found by that hash and by nothing shorter, and the shorter
    /// filter answers an empty page rather than an error (verified live on 2026-11-28). The
    /// pull-request API hands out 12-character hashes, so a commit taken from a pull request has to
    /// be expanded before it can filter anything. <c>GET /commit/{hash}</c> expands it; a full hash
    /// costs no request.
    /// </remarks>
    /// <exception cref="UnknownCommitException">The repository has no commit by that hash.</exception>
    internal async Task<string> ResolveCommitAsync(
        string workspace,
        string repositorySlug,
        string commit,
        CancellationToken cancellationToken = default)
    {
        if (commit.Length == FullCommitHashLength)
        {
            return commit;
        }

        var url = BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("commit")
            .Segment(commit)
            .Query("fields", FieldSets.Commit)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        try
        {
            var resolved = await SendJsonAsync(request, BitbucketWireJsonContext.Default.CommitRefDto, cancellationToken)
                .ConfigureAwait(false);

            return resolved.Hash ?? commit;
        }
        catch (BitbucketApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UnknownCommitException(commit, ex);
        }
    }

    /// <summary>Reads one pipeline run, addressed by UUID or by build number.</summary>
    internal async Task<PipelineDto> GetPipelineAsync(
        string workspace,
        string repositorySlug,
        string pipeline,
        CancellationToken cancellationToken = default)
    {
        var url = Pipeline(workspace, repositorySlug, pipeline)
            .Query("fields", FieldSets.Pipeline)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PipelineDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lists the steps of one pipeline run, in execution order.</summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<PipelineStepDto>> ListPipelineStepsAsync(
        string workspace,
        string repositorySlug,
        string pipeline,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? WithFields(DecodeCursor(cursor), FieldSets.PipelineSteps)
            : Pipeline(workspace, repositorySlug, pipeline)
                .Segment("steps")
                .Query("fields", FieldSets.PipelineSteps)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.PipelineStepPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the test report of one step: how many of its test cases passed, failed, errored or were
    /// skipped. <see langword="null"/> when the step published no report.
    /// </summary>
    /// <remarks>
    /// A step publishes a report only when it leaves JUnit-style XML where Pipelines looks for it
    /// (<c>test-results/</c>, <c>test-reports/</c>, <c>surefire-reports/</c> and the like). Without
    /// one, Bitbucket answers <c>404</c> with the key <c>report-service.test-report.not-found</c>
    /// (verified live on 2026-11-28). The caller has just read this step from the step list, so a
    /// <c>404</c> here means "no report", and is answered as such rather than as an error.
    /// </remarks>
    internal async Task<PipelineTestReportDto?> GetPipelineStepTestReportAsync(
        string workspace,
        string repositorySlug,
        string pipeline,
        string stepUuid,
        CancellationToken cancellationToken = default)
    {
        var url = Pipeline(workspace, repositorySlug, pipeline)
            .Segment("steps")
            .Segment(stepUuid)
            .Segment("test_reports")
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        try
        {
            return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PipelineTestReportDto, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BitbucketApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists the failing cases of one step's test report, sorted by name: the first
    /// <paramref name="pageSize"/> of them, and in <see cref="Page{T}.TotalSize"/> how many
    /// Bitbucket lists in all.
    /// </summary>
    /// <remarks>
    /// Only <c>FAILED</c> and <c>ERROR</c> cases are listed, and only those Bitbucket has read out
    /// of the report so far (<see cref="PipelineTestCaseDto"/>). The answer has no <c>next</c> link,
    /// so the page it returns is the one there is. Sorting by name makes a second call list the same
    /// cases as the first.
    /// </remarks>
    internal async Task<Page<PipelineTestCaseDto>> ListPipelineStepFailedTestCasesAsync(
        string workspace,
        string repositorySlug,
        string pipeline,
        string stepUuid,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var url = Pipeline(workspace, repositorySlug, pipeline)
            .Segment("steps")
            .Segment(stepUuid)
            .Segment("test_reports")
            .Segment("test_cases")
            .Query("fields", FieldSets.PipelineTestCases)
            .Query("pagelen", ClampPageSize(pageSize))
            .Query("sort", "name")
            .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.PipelineTestCasePage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Follows one pipeline run until <paramref name="isSettled"/> says it is done or
    /// <paramref name="pollDelays"/> runs out, whichever comes first.
    /// </summary>
    /// <remarks>
    /// Given <paramref name="pipeline"/>, every look reads that run. Given only
    /// <paramref name="commit"/>, a look lists the commit's runs newest first, one to a page, until
    /// one appears — right after a push there may be none yet — and from then on reads that run by
    /// its uuid, so a run started later cannot change what is being waited for. A look is one
    /// request either way: the list's field set is the run's own, so the look that finds the run
    /// already has all of it.
    /// </remarks>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="pipeline">The run to follow, by build number or uuid; <see langword="null"/> to find it by <paramref name="commit"/>.</param>
    /// <param name="commit">The commit whose newest run to follow when <paramref name="pipeline"/> is <see langword="null"/>.</param>
    /// <param name="isSettled">Whether a run, as read, needs no more waiting.</param>
    /// <param name="pollDelays">The wait after each look but the last, and so how many looks there are.</param>
    /// <param name="onWaiting">Called after every look that found the run unsettled, before the wait.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal async Task<PipelineWaitOutcome> WaitForPipelineAsync(
        string workspace,
        string repositorySlug,
        string? pipeline,
        string? commit,
        Func<PipelineDto, bool> isSettled,
        IReadOnlyList<TimeSpan> pollDelays,
        Action<PipelineWait>? onWaiting = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isSettled);
        ArgumentNullException.ThrowIfNull(pollDelays);

        var id = pipeline;
        PipelineDto? lastRun = null;

        // Expanded once, before the first look, so that no look spends a request on it.
        if (id is null && commit is not null)
        {
            commit = await ResolveCommitAsync(workspace, repositorySlug, commit, cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; ; attempt++)
        {
            PipelineDto? run;

            try
            {
                if (id is not null)
                {
                    run = await GetPipelineAsync(workspace, repositorySlug, id, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var newest = await ListPipelinesAsync(
                            workspace, repositorySlug, commit: commit, pageSize: 1, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    run = newest.Items.Count > 0 ? newest.Items[0] : null;
                    id = run?.Uuid ?? run?.BuildNumber?.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex) when (FollowUpFailure.IsTransient(ex, cancellationToken)
                && (attempt < pollDelays.Count || lastRun is not null))
            {
                // The run goes on whether or not one look at it could be read, so a wait that may have
                // lasted many minutes does not end on it (D32): the look counts, and the next one is
                // made as scheduled. Only a wait that never read the run at all ends in the error.
                _logger.LogWarning(
                    "Could not read pipeline {Pipeline} while waiting for it ({Reason}); still waiting",
                    id ?? commit,
                    FollowUpFailure.Describe(ex));

                if (attempt == pollDelays.Count)
                {
                    return new PipelineWaitOutcome { Pipeline = lastRun, PipelineId = id };
                }

                onWaiting?.Invoke(new PipelineWait(attempt + 1, pollDelays.Count, lastRun));

                await Task.Delay(pollDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }

            lastRun = run ?? lastRun;

            if (run is not null && isSettled(run))
            {
                return new PipelineWaitOutcome { Pipeline = run, PipelineId = id, Settled = true };
            }

            if (attempt == pollDelays.Count)
            {
                return new PipelineWaitOutcome { Pipeline = run, PipelineId = id };
            }

            onWaiting?.Invoke(new PipelineWait(attempt + 1, pollDelays.Count, run));

            await Task.Delay(pollDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches a pipeline step's log and reduces it on the way past, so the whole file is never
    /// held in memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The ladder.</b> A tail or head read asks for a byte range; a search read cannot, because a
    /// grep has to see every line. Bitbucket answers <c>307</c> to a presigned storage URL, and the
    /// hop is followed by <see cref="AuthenticationHandler"/> — anonymously, since the target is not
    /// <c>api.bitbucket.org</c>. That is not merely allowed but required: a presigned URL carries
    /// its signature in the query string, and storage rejects a request that also presents an
    /// <c>Authorization</c> header. This is the first endpoint in the server that redirects off the
    /// API host (D16 and D19).
    /// </para>
    /// <para>
    /// A <c>206</c> is the happy path and its <c>Content-Range</c> gives the log's full size for
    /// free. A <c>200</c> means the range was ignored, so the reducer streams and keeps a bounded
    /// ring instead. A <c>416</c> is retried once without the header, landing on the same
    /// <c>200</c> path. Verified against live storage on 2026-09-09: suffix ranges are honoured,
    /// ranged responses are not compressed, and <c>HEAD</c> answers <c>403</c> because the URL is
    /// signed for <c>GET</c> — so the size is never probed separately.
    /// </para>
    /// </remarks>
    internal async Task<LogExcerpt> GetPipelineStepLogAsync(
        string workspace,
        string repositorySlug,
        string pipeline,
        string stepUuid,
        LogReadMode mode,
        string? pattern,
        int contextLines,
        int maxLines,
        int maxChars,
        long byteBudget,
        CancellationToken cancellationToken = default)
    {
        var url = Pipeline(workspace, repositorySlug, pipeline)
            .Segment("steps")
            .Segment(stepUuid)
            .Segment("log")
            .Build();

        var ranged = mode is not LogReadMode.Search;

        var response = await SendLogAsync(url, mode, byteBudget, ranged, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // 416 means the range was refused outright — an empty log is the usual cause. One retry
            // without the header turns it into the ordinary whole-body read.
            if ((int) response.StatusCode == 416)
            {
                response.Dispose();
                response = await SendLogAsync(url, mode, byteBudget, ranged: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            var (rangeStart, totalBytes) = ReadContentRange(response);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            return mode switch
            {
                LogReadMode.Head => await LogReducer
                    .HeadAsync(stream, maxLines, maxChars, byteBudget, totalBytes, cancellationToken)
                    .ConfigureAwait(false),

                LogReadMode.Search => await LogReducer
                    .SearchAsync(stream, pattern!, contextLines, maxLines, maxChars, totalBytes, cancellationToken)
                    .ConfigureAwait(false),

                _ => await LogReducer
                    .TailAsync(stream, maxLines, maxChars, byteBudget, rangeStart, totalBytes, cancellationToken)
                    .ConfigureAwait(false),
            };
        }
        finally
        {
            response.Dispose();
        }
    }

    /// <summary>Issues one log request, optionally ranged, and fails anything but 2xx or 416.</summary>
    private async Task<HttpResponseMessage> SendLogAsync(
        string url,
        LogReadMode mode,
        long byteBudget,
        bool ranged,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        // A request-level Accept suppresses the client-wide JSON default entirely, and the header
        // survives the redirect hop. It must name application/octet-stream: unlike the diff
        // endpoint, this one serves the log as a binary stream and answers 406 to an Accept that
        // offers only text/plain (verified against the live API on 2026-09-09). text/plain follows
        // it because the content genuinely is text, and a wildcard keeps a future content type from
        // reintroducing the same 406.
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain", 0.9));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));

        if (ranged)
        {
            // A suffix range (bytes=-N) is what makes the tail one request rather than two: the
            // response carries Content-Range, so the log's full size arrives with the bytes instead
            // of needing a HEAD — which the presigned storage URL refuses anyway, being signed for
            // GET alone.
            request.Headers.Range = mode is LogReadMode.Head
                ? new RangeHeaderValue(0, byteBudget - 1)
                : new RangeHeaderValue(null, byteBudget);
        }

        var attempts = new RetryAttemptCounter();
        var response = await SendAsync(request, attempts, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode || (int) response.StatusCode == 416)
        {
            return response;
        }

        try
        {
            await ThrowIfNotSuccessAsync(response, attempts.Value, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }

        throw new UnreachableException();
    }

    /// <summary>Reads <c>Content-Range: bytes {start}-{end}/{total}</c>, when there is one.</summary>
    private static (long RangeStart, long? TotalBytes) ReadContentRange(HttpResponseMessage response)
    {
        var range = response.Content.Headers.ContentRange;

        if (range is null || !range.HasRange)
        {
            return (0, response.Content.Headers.ContentLength);
        }

        return (range.From.GetValueOrDefault(), range.Length);
    }

    /// <summary>Lists the Code Insights reports attached to a commit.</summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<CodeInsightsReportDto>> ListCodeInsightsReportsAsync(
        string workspace,
        string repositorySlug,
        string commit,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? WithFields(DecodeCursor(cursor), FieldSets.CodeInsightsReports)
            : Commit(workspace, repositorySlug, commit)
                .Segment("reports")
                .Query("fields", FieldSets.CodeInsightsReports)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.CodeInsightsReportPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lists one report's annotations — its file-and-line findings.</summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<CodeInsightsAnnotationDto>> ListCodeInsightsAnnotationsAsync(
        string workspace,
        string repositorySlug,
        string commit,
        string reportId,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? WithFields(DecodeCursor(cursor), FieldSets.CodeInsightsAnnotations)
            : Commit(workspace, repositorySlug, commit)
                .Segment("reports")
                .Segment(reportId)
                .Segment("annotations")
                .Query("fields", FieldSets.CodeInsightsAnnotations)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.CodeInsightsAnnotationPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lists a pull request's tasks.</summary>
    /// <exception cref="InvalidCursorException"><paramref name="cursor"/> did not decode to an API URL.</exception>
    internal async Task<Page<TaskDto>> ListTasksAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        int? pageSize = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : PullRequest(workspace, repositorySlug, pullRequestId)
                .Segment("tasks")
                .Query("fields", FieldSets.Tasks)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.TaskPage, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Fetches one task.</summary>
    internal async Task<TaskDto> GetTaskAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long taskId,
        CancellationToken cancellationToken = default)
    {
        var url = PullRequestTask(workspace, repositorySlug, pullRequestId, taskId)
            .Query("fields", FieldSets.Task)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.TaskDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Creates a task, optionally attached to a comment.</summary>
    internal async Task<TaskDto> CreateTaskAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CreateTaskRequest body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("tasks")
            .Query("fields", FieldSets.Task)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.CreateTaskRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.TaskDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Updates a task's state, its text, or both.</summary>
    internal async Task<TaskDto> UpdateTaskAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long taskId,
        UpdateTaskRequest body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var url = PullRequestTask(workspace, repositorySlug, pullRequestId, taskId)
            .Query("fields", FieldSets.Task)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.UpdateTaskRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.TaskDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Approves the pull request as the authenticated user.</summary>
    /// <returns>The caller's own participant entry, which is what this endpoint answers with.</returns>
    internal Task<ParticipantDto> ApproveAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        PostReviewStateAsync(workspace, repositorySlug, pullRequestId, "approve", cancellationToken);

    /// <summary>Withdraws the authenticated user's approval. Succeeds silently if there was none.</summary>
    internal Task UnapproveAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        DeleteReviewStateAsync(workspace, repositorySlug, pullRequestId, "approve", cancellationToken);

    /// <summary>Requests changes as the authenticated user.</summary>
    /// <returns>The caller's own participant entry.</returns>
    internal Task<ParticipantDto> RequestChangesAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        PostReviewStateAsync(workspace, repositorySlug, pullRequestId, "request-changes", cancellationToken);

    /// <summary>Withdraws a change request. Succeeds silently if there was none.</summary>
    internal Task UnrequestChangesAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default) =>
        DeleteReviewStateAsync(workspace, repositorySlug, pullRequestId, "request-changes", cancellationToken);

    /// <summary>
    /// Merges the pull request, following the merge for as long as <paramref name="pollDelays"/>
    /// lasts when Bitbucket turns it into a task.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bitbucket answers <c>200</c> with the merged pull request, or <c>202</c> with the task to poll
    /// in <c>Location</c>: a merge that ran past its synchronous timeout, or any merge into a branch
    /// with an active merge queue, which answers <c>202</c> even though <c>async</c> is not set. The
    /// task is then polled on a fixed schedule; a merge that lands in time comes back exactly as a
    /// <c>200</c> would, and one that does not comes back as its task, never as a failure — the merge
    /// is under way, and calling it again is the mistake to prevent.
    /// </para>
    /// <para>
    /// A failed task (a conflict, a ref that moved, a pull request that left the queue without
    /// merging) answers the poll with an error, which surfaces as the
    /// <see cref="BitbucketApiException"/> it is.
    /// </para>
    /// </remarks>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    /// <param name="body">Strategy, message and branch handling.</param>
    /// <param name="onWaiting">Called after every look at the task that found it unfinished.</param>
    /// <param name="pollDelays">
    /// The wait before each look at the task, and so how many looks there are. Omit for
    /// <see cref="MergeTaskPollDelays"/>.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal async Task<MergeOutcome> MergeAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        MergeRequest body,
        Action<MergeWait>? onWaiting = null,
        IReadOnlyList<TimeSpan>? pollDelays = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        pollDelays ??= MergeTaskPollDelays;

        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("merge")
            .Query("fields", FieldSets.PullRequestDetail)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(body, BitbucketWireJsonContext.Default.MergeRequest),
        };

        var attempts = new RetryAttemptCounter();
        string? taskId;

        // Scoped so that the 202 - whose body is never read - releases its connection before the
        // polling starts, rather than holding it for the whole wait.
        using (var response = await SendAsync(request, attempts, cancellationToken).ConfigureAwait(false))
        {
            await ThrowIfNotSuccessAsync(response, attempts.Value, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                var merged = await ReadJsonAsync(response, BitbucketWireJsonContext.Default.PullRequestDto, attempts.Value, cancellationToken)
                    .ConfigureAwait(false);

                return new MergeOutcome { PullRequest = merged };
            }

            taskId = MergeTaskId(response.Headers.Location, request.RequestUri, workspace, repositorySlug, pullRequestId);

            if (taskId is null)
            {
                _logger.LogWarning(
                    "Bitbucket accepted the merge of pull request {PullRequest} without a task link this client follows ({Location})",
                    pullRequestId,
                    response.Headers.Location);

                return new MergeOutcome();
            }
        }

        var inMergeQueue = false;

        for (var attempt = 0; attempt < pollDelays.Count; attempt++)
        {
            await Task.Delay(pollDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);

            MergeTaskStatusDto status;

            try
            {
                status = await GetMergeTaskStatusAsync(workspace, repositorySlug, pullRequestId, taskId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (FollowUpFailure.IsTransient(ex, cancellationToken))
            {
                // Bitbucket accepted the merge, so a look that could not be read changes nothing about
                // it: the next look may, and at worst the task comes back as it does when the schedule
                // runs out. An error here would read as a failed merge and invite a second one (D32).
                _logger.LogWarning(
                    "Could not read the merge task of pull request {PullRequest} ({Reason}); still following it",
                    pullRequestId,
                    FollowUpFailure.Describe(ex));

                onWaiting?.Invoke(new MergeWait(attempt + 1, pollDelays.Count, inMergeQueue));
                continue;
            }

            if (status.MergeResult is not null)
            {
                return new MergeOutcome { PullRequest = status.MergeResult };
            }

            if (status.Succeeded)
            {
                // A success that did not carry the pull request: read it, so the result is the same
                // shape a synchronous merge has.
                var merged = await GetPullRequestAsync(workspace, repositorySlug, pullRequestId, cancellationToken)
                    .ConfigureAwait(false);

                return new MergeOutcome { PullRequest = merged };
            }

            inMergeQueue = status.InMergeQueue;
            onWaiting?.Invoke(new MergeWait(attempt + 1, pollDelays.Count, inMergeQueue));
        }

        return new MergeOutcome { TaskId = taskId, InMergeQueue = inMergeQueue };
    }

    /// <summary>
    /// Asks Bitbucket which of its merge checks the pull request passes right now — the checks the
    /// merge endpoint would apply, evaluated without merging.
    /// </summary>
    /// <remarks>
    /// The endpoint has a rate limit of its own and evaluates git mergeability, which is why it is
    /// asked once before a merge rather than folded into every pull request read.
    /// </remarks>
    internal async Task<MergeabilityChecksDto> GetMergeabilityChecksAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        CancellationToken cancellationToken = default)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("mergeability")
            .Segment("checks")
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.MergeabilityChecksDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reads a merge task's state. A failed task answers with an error instead.</summary>
    internal async Task<MergeTaskStatusDto> GetMergeTaskStatusAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("merge")
            .Segment("task-status")
            .Segment(taskId)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.MergeTaskStatusDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Declines the pull request.</summary>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    /// <param name="reason">
    /// Sent best effort as the pull request's <c>reason</c>; Bitbucket documents no request body
    /// for this endpoint, so callers must not depend on it round-tripping.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal async Task<PullRequestDto> DeclineAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("decline")
            .Query("fields", FieldSets.PullRequestDetail)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(new DeclineRequest { Reason = reason }, BitbucketWireJsonContext.Default.DeclineRequest),
        };

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PullRequestDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();

    private static SocketsHttpHandler CreateTransport() => new()
    {
        // Redirect following lives in AuthenticationHandler instead (D16). Bitbucket answers the
        // diff and diffstat endpoints with a 302 to another path on api.bitbucket.org whose target
        // still requires the credential, and SocketsHttpHandler strips the Authorization header on
        // *every* automatic redirect — same-origin ones included. Following them here would send
        // the second request unauthenticated, which Bitbucket answers with a 404.
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,

        // Bounded so a long-lived server eventually notices DNS changes and load-balancer moves.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),

        // Far tighter than the overall timeout: a connect that has not happened in 15 s will not.
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    private static BitbucketRequestBuilder PullRequest(string workspace, string repositorySlug, int pullRequestId) =>
        BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("pullrequests")
            .Segment(pullRequestId);

    /// <summary>
    /// Builder for a repository endpoint over two commits: <c>diff</c> or <c>diffstat</c>, as a
    /// plain diff between them.
    /// </summary>
    /// <remarks>
    /// <c>topic=false</c> is the whole point. Bitbucket's default, <c>true</c>, is the pull request
    /// view: the first commit against its merge base with the second. For a range that only moves
    /// forward the two agree, but for two diverged commits — a review, then a rebase — <c>true</c>
    /// shows everything since they split rather than the change from one to the other, and with
    /// the older commit first it shows nothing at all (both verified 2026-11-28 against
    /// <c>git diff</c>). Neither endpoint redirects, unlike the pull request diff.
    /// </remarks>
    private static BitbucketRequestBuilder Range(string workspace, string repositorySlug, string endpoint, CommitRange range) =>
        BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment(endpoint)
            .Segment(range.Spec)
            .Query("topic", false);

    private async Task<PullRequestDto> GetPullRequestAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        string fields,
        CancellationToken cancellationToken)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Query("fields", fields)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.PullRequestDto, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The shared body of both diffstat reads: one page of an endpoint, or the page a cursor names.</summary>
    private async Task<Page<DiffStatEntryDto>> GetDiffStatAsync(
        BitbucketRequestBuilder endpoint,
        int? pageSize,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var url = cursor is not null
            ? DecodeCursor(cursor)
            : endpoint
                .Query("fields", FieldSets.DiffStat)
                .Query("pagelen", ClampPageSize(pageSize))
                .Build();

        return await GetPageAsync(url, BitbucketWireJsonContext.Default.DiffStatEntryPage, cancellationToken)
            .ConfigureAwait(false);
    }

    private static BitbucketRequestBuilder Comment(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long commentId) =>
        PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("comments")
            .Segment(commentId);

    private static BitbucketRequestBuilder PullRequestTask(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        long taskId) =>
        PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment("tasks")
            .Segment(taskId);

    private async Task<ParticipantDto> PostReviewStateAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        string segment,
        CancellationToken cancellationToken)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment(segment)
            .Query("fields", FieldSets.Participant)
            .Build();

        // No body at all: HttpClient still writes Content-Length: 0 for a POST, which is what the
        // endpoint expects, and a null content is trivially re-sendable on a 401 or a 429.
        using var request = new HttpRequestMessage(HttpMethod.Post, url);

        return await SendJsonAsync(request, BitbucketWireJsonContext.Default.ParticipantDto, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task DeleteReviewStateAsync(
        string workspace,
        string repositorySlug,
        int pullRequestId,
        string segment,
        CancellationToken cancellationToken)
    {
        var url = PullRequest(workspace, repositorySlug, pullRequestId)
            .Segment(segment)
            .Build();

        using var request = new HttpRequestMessage(HttpMethod.Delete, url);

        await SendNoContentAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The task id out of a <c>202</c>'s <c>Location</c>, or <see langword="null"/> when the link is
    /// not this pull request's own task-status endpoint on the API host.
    /// </summary>
    /// <remarks>
    /// Only the id is taken, and the poll URL is rebuilt from it: a server-supplied URL is never
    /// requested as given, which is the same rule <see cref="BitbucketCursor"/> applies to
    /// pagination links. A link anywhere else — another host, another pull request, a path that
    /// does not end in one segment — is not followed at all.
    /// </remarks>
    /// <param name="location">The response's <c>Location</c> header.</param>
    /// <param name="requestUri">The merge request's URI, which a relative <c>Location</c> resolves against.</param>
    /// <param name="workspace">Workspace URL segment.</param>
    /// <param name="repositorySlug">Repository slug.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    private string? MergeTaskId(Uri? location, Uri? requestUri, string workspace, string repositorySlug, int pullRequestId)
    {
        if (location is null)
        {
            return null;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(requestUri ?? _httpClient.BaseAddress!, location);
        var expected = new Uri(
            _httpClient.BaseAddress!,
            PullRequest(workspace, repositorySlug, pullRequestId).Segment("merge").Segment("task-status").Build() + "/");

        if (target.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(target.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
            !target.AbsolutePath.StartsWith(expected.AbsolutePath, StringComparison.Ordinal))
        {
            return null;
        }

        var segment = target.AbsolutePath[expected.AbsolutePath.Length..];

        if (segment.Length == 0 || segment.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        var taskId = Uri.UnescapeDataString(segment);

        return taskId.Trim() is "" or "." or ".." ? null : taskId;
    }

    /// <summary>
    /// Composes the BBQL <c>q=</c> filter. Values are quoted and escaped;
    /// <paramref name="extra"/> is the caller's own fragment and is parenthesised so that its
    /// operator precedence cannot silently rearrange the rest.
    /// </summary>
    private static string? BuildPullRequestQuery(
        IReadOnlyList<string>? states,
        string? author,
        string? sourceBranch,
        string? reviewer,
        string? destinationBranch,
        string? extra)
    {
        var clauses = new List<string>(6);

        if (states is not null)
        {
            var stateClauses = new List<string>(states.Count);

            foreach (var state in states)
            {
                if (!string.IsNullOrWhiteSpace(state))
                {
                    stateClauses.Add($"state = {Quote(state.Trim().ToUpperInvariant())}");
                }
            }

            if (stateClauses.Count == 1)
            {
                clauses.Add(stateClauses[0]);
            }
            else if (stateClauses.Count > 1)
            {
                clauses.Add($"({string.Join(" OR ", stateClauses)})");
            }
        }

        AddAccountClause(clauses, "author", author);
        AddAccountClause(clauses, "reviewers", reviewer);

        // Branch names only, with no refs/heads/ prefix — the spelling the pull request's own
        // source.branch.name and destination.branch.name carry.
        if (!string.IsNullOrWhiteSpace(sourceBranch))
        {
            clauses.Add($"source.branch.name = {Quote(sourceBranch.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(destinationBranch))
        {
            clauses.Add($"destination.branch.name = {Quote(destinationBranch.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(extra))
        {
            clauses.Add($"({extra.Trim()})");
        }

        return clauses.Count == 0 ? null : string.Join(" AND ", clauses);
    }

    /// <summary>
    /// Adds <c>{field}.uuid = …</c> or <c>{field}.nickname = …</c>. Bitbucket account UUIDs are
    /// returned — and matched — in braced form; anything else is taken as a nickname, the only other
    /// account identifier BBQL exposes.
    /// </summary>
    private static void AddAccountClause(List<string> clauses, string field, string? account)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            return;
        }

        var trimmed = account.Trim();
        clauses.Add($"{field}.{(trimmed.StartsWith('{') ? "uuid" : "nickname")} = {Quote(trimmed)}");
    }

    /// <summary>Builder rooted at one pipeline run, addressed by UUID or by build number.</summary>
    private static BitbucketRequestBuilder Pipeline(string workspace, string repositorySlug, string pipeline) =>
        BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("pipelines")
            .Segment(pipeline);

    /// <summary>Builder rooted at one commit.</summary>
    private static BitbucketRequestBuilder Commit(string workspace, string repositorySlug, string commit) =>
        BitbucketRequestBuilder.Repository(workspace, repositorySlug)
            .Segment("commit")
            .Segment(commit);

    /// <summary>
    /// Re-applies a <c>fields=</c> list to a decoded cursor when the URL Bitbucket handed back does
    /// not already carry one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pull-request and commit endpoints echo <c>fields=</c> into their <c>next</c> link, so a
    /// cursor followed verbatim keeps returning the trimmed shape. <b>The pipelines endpoints do
    /// not.</b> Measured against the live API on 2026-09-09: page one of
    /// <c>/pipelines?fields=next,values.uuid</c> answers 50 bytes per entry, and its own
    /// <c>next</c> link — which omits <c>fields</c> — answers 2,615, a 52x increase that lands
    /// squarely in the model's context and only on page two.
    /// </para>
    /// <para>
    /// Appending is safe for both kinds: a cursor that already names <c>fields</c> is returned
    /// untouched, so an endpoint that starts echoing the parameter later needs no change here.
    /// </para>
    /// </remarks>
    private static string WithFields(string url, string fields)
    {
        var query = url.IndexOf('?', StringComparison.Ordinal);

        if (query >= 0 && url.AsSpan(query).Contains("fields=", StringComparison.Ordinal))
        {
            return url;
        }

        var separator = query >= 0 ? '&' : '?';

        return string.Concat(url, separator.ToString(), "fields=", Uri.EscapeDataString(fields));
    }

    /// <summary>Wraps a value in BBQL's double quotes, escaping backslashes and quotes.</summary>
    private static string Quote(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private static int? ClampPageSize(int? pageSize) =>
        pageSize is null ? null : Math.Clamp(pageSize.GetValueOrDefault(), 1, MaxPageSize);

    private static string DecodeCursor(string cursor) =>
        BitbucketCursor.TryDecode(cursor, out var url) ? url : throw new InvalidCursorException(cursor);

    private static ByteArrayContent JsonBody<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        // Serialised to bytes rather than streamed: ByteArrayContent can be replayed, and that is
        // precisely what makes a write retryable after a 429 or a 401 credential refresh.
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    /// <summary>Synthesises an error envelope for a failure Bitbucket did not describe itself.</summary>
    private static ErrorEnvelopeDto SyntheticError(string message) => new()
    {
        Type = "error",
        Error = new ErrorDetailDto { Message = message },
    };

    private async Task<Page<T>> GetPageAsync<T>(
        string url,
        JsonTypeInfo<PageEnvelope<T>> typeInfo,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        var envelope = await SendJsonAsync(request, typeInfo, cancellationToken).ConfigureAwait(false);

        return new Page<T>(envelope.Values ?? [], BitbucketCursor.Encode(envelope.Next), envelope.Size);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        RetryAttemptCounter attempts,
        CancellationToken cancellationToken)
    {
        request.Options.Set(RetryHandler.RetryAttemptsKey, attempts);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Bitbucket {Method} {Url}", request.Method.Method, request.RequestUri);
        }

        // ResponseHeadersRead so that a multi-megabyte diff is streamed rather than buffered before
        // the status code is even looked at.
        return await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<T> SendJsonAsync<T>(
        HttpRequestMessage request,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var attempts = new RetryAttemptCounter();

        using var response = await SendAsync(request, attempts, cancellationToken).ConfigureAwait(false);
        await ThrowIfNotSuccessAsync(response, attempts.Value, cancellationToken).ConfigureAwait(false);

        return await ReadJsonAsync(response, typeInfo, attempts.Value, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SendTextAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var attempts = new RetryAttemptCounter();

        using var response = await SendAsync(request, attempts, cancellationToken).ConfigureAwait(false);
        await ThrowIfNotSuccessAsync(response, attempts.Value, cancellationToken).ConfigureAwait(false);

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SendNoContentAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var attempts = new RetryAttemptCounter();

        using var response = await SendAsync(request, attempts, cancellationToken).ConfigureAwait(false);
        await ThrowIfNotSuccessAsync(response, attempts.Value, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo,
        int retryAttempts,
        CancellationToken cancellationToken)
    {
        T? value;

        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            value = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new BitbucketApiException(
                response.StatusCode,
                SyntheticError("Bitbucket returned a success status with a body this server could not parse."),
                rawBody: null,
                retryAttempts,
                retryAfterSeconds: null,
                ex);
        }

        return value ?? throw new BitbucketApiException(
            response.StatusCode,
            SyntheticError("Bitbucket returned a success status with an empty body."),
            rawBody: null,
            retryAttempts);
    }

    /// <summary>
    /// Turns a non-2xx response into a <see cref="BitbucketApiException"/>. Bitbucket's <c>555</c>
    /// arrives here like any other status and keeps its numeric value.
    /// </summary>
    /// <remarks>
    /// The <c>Retry-After</c> read here is the one on the response that finally failed — the retry
    /// handler has already honoured (or declined) the earlier ones, so this is the wait the caller
    /// still has ahead of it.
    /// </remarks>
    private async Task ThrowIfNotSuccessAsync(
        HttpResponseMessage response,
        int retryAttempts,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var rawBody = await ReadBodySnippetAsync(response, cancellationToken).ConfigureAwait(false);

        throw new BitbucketApiException(
            response.StatusCode,
            TryParseError(rawBody),
            rawBody,
            retryAttempts,
            RetryHandler.RetryAfterSeconds(response, _timeProvider));
    }

    private static ErrorEnvelopeDto? TryParseError(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(rawBody, BitbucketWireJsonContext.Default.ErrorEnvelopeDto);
        }
        catch (JsonException)
        {
            // Best effort by contract: a bare 555, an HTML maintenance page or a proxy's error body
            // is not JSON, and the raw text travels on the exception regardless.
            return null;
        }
    }

    /// <summary>
    /// Reads at most <see cref="BitbucketApiException.MaxRawBodyLength"/> bytes of a failed
    /// response. Bounded because this text ends up in a log line and in the model's context, and
    /// unbounded because of a failure is how a bad day becomes an expensive one.
    /// </summary>
    private static async Task<string> ReadBodySnippetAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[BitbucketApiException.MaxRawBodyLength];

            var read = await stream
                .ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);

            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (HttpRequestException)
        {
            // The status code is the useful part of a failure; losing the body to a broken
            // connection must not replace it with a different, less informative exception.
            return string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            // The request timeout ran out while the body was still arriving; the status is still
            // the answer.
            return string.Empty;
        }
    }
}