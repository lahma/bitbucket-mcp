using System.Globalization;
using System.Net;
using System.Text;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Diffs;
using Bitbucket.Mcp.Http;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;

namespace Bitbucket.Mcp.Tools;

/// <summary>
/// What the tool call was doing, so a failure can name the thing that failed.
/// </summary>
/// <param name="Tool">The tool's MCP name, for logs.</param>
/// <param name="Workspace">The resolved workspace slug.</param>
/// <param name="Repository">The repository slug.</param>
/// <param name="PullRequestId">The pull request number, when the call had one.</param>
/// <param name="Scope">Which Bitbucket scope family the call needs, for a 403 that names the right one.</param>
/// <param name="Resource">
/// What the call was looking for inside the repository, for a 404 that says so. Free text, such as
/// <c>pipeline 42</c>. Without it, a 404 names the repository or the pull request.
/// </param>
/// <param name="IfMissing">
/// What to do when <paramref name="Resource"/> does not exist, for that 404: the call that lists
/// what does. Free text, one sentence.
/// </param>
internal readonly record struct ToolCallContext(
    string Tool,
    string? Workspace = null,
    string? Repository = null,
    int? PullRequestId = null,
    ToolScope Scope = ToolScope.PullRequest,
    string? Resource = null,
    string? IfMissing = null);

/// <summary>
/// Which family of Bitbucket scopes a tool needs, so a 403 can name the one that is actually
/// missing.
/// </summary>
/// <remarks>
/// The pipeline endpoints need a scope the pull-request tools never asked for, which means every
/// credential created before those tools existed answers 403 — and a 403 that recites the
/// pull-request scopes would send that user looking in the wrong place entirely.
/// </remarks>
internal enum ToolScope
{
    /// <summary>The pull-request and repository scopes every tool needed before pipelines existed.</summary>
    PullRequest,

    /// <summary>Additionally the Pipelines read scope.</summary>
    Pipeline,
}

/// <summary>
/// The single place an exception becomes something the model can act on.
/// </summary>
/// <remarks>
/// <para>
/// Every tool body runs inside <see cref="ExecuteAsync"/>, so <b>only <see cref="McpException"/>
/// ever escapes a tool method</b> — anything else would reach the client as the SDK's generic "An
/// error occurred" and throw away the one chance to tell the caller what to do differently.
/// </para>
/// <para>
/// The messages are written for a model mid-task, not for a bug report: each one says what
/// happened, names the parameter or environment variable to change, and where a retry is plausible
/// says which call to make next. Status codes are translated rather than quoted, because "403" on
/// its own is indistinguishable from a dozen different mistakes.
/// </para>
/// </remarks>
internal static class ToolErrors
{
    /// <summary>The scopes the server's operations need, in Bitbucket's own spelling.</summary>
    private const string RequiredScopes = "pullrequest, pullrequest:write, repository, repository:write";

    /// <summary>
    /// The same permissions as Atlassian API token scopes. A different vocabulary from
    /// <see cref="RequiredScopes"/>: the <c>:bitbucket</c> suffix is part of the scope id, and a
    /// token created without it (or without scopes at all) does not work against Bitbucket.
    /// </summary>
    private const string RequiredApiTokenScopes =
        "read:repository:bitbucket, write:repository:bitbucket, read:pullrequest:bitbucket, write:pullrequest:bitbucket";

    /// <summary>The extra OAuth scope the pipeline tools need, in Bitbucket's own spelling.</summary>
    private const string PipelineScope = "pipeline";

    /// <summary>The same permission as an Atlassian API token scope.</summary>
    private const string PipelineApiTokenScope = "read:pipeline:bitbucket";

    /// <summary>
    /// Bitbucket's non-standard status for "the diff is too big to generate". Not in
    /// <see cref="HttpStatusCode"/>, so it is matched numerically.
    /// </summary>
    private const int DiffTooLargeStatus = 555;

    /// <summary>How much of an unparsed response body is quoted back to the caller.</summary>
    private const int MaxRawDetailLength = 300;

    /// <summary>
    /// Where the unexpected-exception branch logs its stack trace. Assigned once from
    /// <c>McpServerSetup</c>; a null logger keeps the funnel usable from tests, where nothing has
    /// wired up logging.
    /// </summary>
    private static ILogger _logger = NullLogger.Instance;

    /// <summary>Points the funnel's diagnostic logging at the server's stderr logger.</summary>
    internal static void UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _logger = loggerFactory.CreateLogger(typeof(ToolErrors).Namespace!);
    }

    /// <summary>
    /// Runs a tool body, converting anything it throws into an <see cref="McpException"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="OperationCanceledException"/> is rethrown untouched when the client cancelled:
    /// the SDK's cancellation path — not an error result — is the correct answer. A timeout is the
    /// other kind, and becomes the timeout error. An <see cref="McpException"/> from argument
    /// validation is already the finished product and passes through unchanged.
    /// </remarks>
    internal static async Task<T> ExecuteAsync<T>(ToolCallContext context, Func<Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException cancellation)
            when (cancellation.CancellationToken.IsCancellationRequested && cancellation.InnerException is not TimeoutException)
        {
            // A genuine cancellation: the client asked, and the SDK's cancellation path — not an
            // error result — is the right answer.
            throw;
        }
        catch (OperationCanceledException timeout)
        {
            // A timeout — RequestTimeoutHandler's, or an HttpClient's own. Both wrap a
            // TimeoutException, which is the one reliable mark: HttpClient stamps its timeout with
            // its own, cancelled, token, so the token alone reads as a cancellation. Rethrowing it
            // as one tells the caller they cancelled a call they were waiting on, which is both
            // wrong and unactionable.
            throw new McpException(Timeout(context), timeout);
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw ToMcpException(exception, context);
        }
    }

    /// <summary>Maps one exception to the error the caller sees.</summary>
    internal static McpException ToMcpException(Exception exception, ToolCallContext context)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            AuthenticationRequiredException authentication => new McpException(
                Authentication(authentication), authentication),

            BitbucketApiException api => new McpException(Api(api, context), api),

            UnknownCommitException unknown => new McpException(UnknownCommit(unknown, context), unknown),

            InvalidCursorException cursor => new McpException(
                "Invalid cursor. Omit cursor to start from the first page and pass nextCursor back verbatim.",
                cursor),

            InlineAnchorException anchor => new McpException(anchor.Message, anchor),

            // An argument this server refused before it reached Bitbucket — today the request
            // builder's slug guard. It is the caller's mistake, so it reads like the other argument
            // errors instead of like a bug ("Unexpected error: ArgumentException: …").
            ArgumentException argument => new McpException(InvalidArgument(argument), argument),

            // The network failed the request after the retries. Nothing in this server failed, so it
            // reads like the timeout, what happened and what to check, rather than as "Unexpected".
            _ when FollowUpFailure.IsNetworkFailure(exception) => new McpException(Unreachable(exception), exception),

            _ => Unexpected(exception, context),
        };
    }

    /// <summary>
    /// A request that got no answer because the network failed it
    /// (<see cref="FollowUpFailure.IsNetworkFailure"/>). It quotes what the transport said, which for
    /// a name that did not resolve includes the host, and points at the settings outside this server
    /// that decide the route: the proxy variables.
    /// </summary>
    private static string Unreachable(Exception exception)
    {
        var said = exception.Message.Trim();

        // A TLS failure's own message is "see the inner exception"; the inner one says what was wrong.
        if (exception.InnerException is { Message.Length: > 0 } inner && !said.Contains(inner.Message.Trim(), StringComparison.Ordinal))
        {
            said += " " + inner.Message.Trim();
        }

        return "Bitbucket could not be reached: " + said +
            "\nNo answer arrived, and a failed connection is already retried, so this is the network between this " +
            "server and Bitbucket (name resolution, a refused or reset connection, TLS, or a proxy), not an answer " +
            "from Bitbucket, and nothing in the request needs changing. Calling again later may work." +
            "\nIf it keeps failing, check that this machine reaches api.bitbucket.org, and bitbucket.org for a " +
            "sign-in. Requests go through the proxy HTTPS_PROXY names, with NO_PROXY exempting hosts, as the " +
            "environment this server is launched with sets them.";
    }

    /// <summary>
    /// An argument rejected inside the server. The exception's own message already names the
    /// parameter (<c>ArgumentException</c> appends it), so the funnel only has to say that this is
    /// the caller's to fix rather than something to retry.
    /// </summary>
    private static string InvalidArgument(ArgumentException exception) =>
        "Invalid argument. " + exception.Message +
        "\nFix the named argument and call again; retrying unchanged will fail the same way.";

    // -------------------------------------------------------------------------------------------
    // Authentication
    // -------------------------------------------------------------------------------------------

    /// <summary>
    /// Composes the sign-in message: a first line saying what is wrong, then every route out of it
    /// in order of how little work it is.
    /// </summary>
    private static string Authentication(AuthenticationRequiredException exception)
    {
        var message = new StringBuilder(ReasonLine(exception.Reason));

        if (!string.IsNullOrWhiteSpace(exception.AuthorizeUrl))
        {
            message.Append("\n\nOpen this URL in a browser to authorize, then retry the call:\n  ")
                .Append(exception.AuthorizeUrl);
        }

        message
            .Append("\n\nOr sign in once from a terminal on this machine:\n  bitbucket-mcp login")
            .Append("\nThe token is cached, and this server picks it up on the next call — no restart needed.")
            .Append("\n\nOr skip OAuth entirely by setting one of these in the environment the MCP client ")
            .Append("launches this server with, then restarting it:")
            .Append("\n  BITBUCKET_ACCESS_TOKEN — a workspace or repository access token (sent as Bearer)")
            .Append("\n  BITBUCKET_EMAIL + BITBUCKET_API_TOKEN — an Atlassian account email and API token")
            .Append("\n(Bitbucket app passwords were removed on 2026-07-28 and are not an option.)")
            .Append("\n\nAlready had one of those set? If this server was installed as a Claude Code ")
            .Append("plugin, check the plugin version: before 1.2.1 its manifest wrote every prompt into ")
            .Append("this server's environment even when the prompt was left blank, which blanked the ")
            .Append("variable you had. `bitbucket-mcp status` names the variable each credential actually ")
            .Append("came from.");

        return message.ToString();
    }

    private static string ReasonLine(AuthenticationRequiredReason reason) => reason switch
    {
        AuthenticationRequiredReason.NotConfigured =>
            "Bitbucket authentication is not configured, so this server cannot call the API yet.",

        AuthenticationRequiredReason.NoCachedToken =>
            "You are not signed in to Bitbucket: OAuth is configured but there is no cached token.",

        AuthenticationRequiredReason.RefreshFailed =>
            "Your Bitbucket sign-in expired and could not be renewed — the cached refresh token was rejected " +
            "(Bitbucket's refresh tokens are single-use, so this also happens if one was lost mid-rotation). " +
            "Signing in again fixes it.",

        AuthenticationRequiredReason.BrowserUnavailable =>
            "Bitbucket needs an interactive sign-in, but no browser could be opened here " +
            "(BITBUCKET_MCP_NO_BROWSER is set, or launching one failed).",

        AuthenticationRequiredReason.InteractiveTimeout =>
            "The Bitbucket sign-in was started but nobody completed it in time " +
            "(BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS bounds the wait).",

        AuthenticationRequiredReason.InteractiveFailed =>
            "The Bitbucket sign-in did not complete — the browser callback never arrived, or it failed " +
            "verification.",

        AuthenticationRequiredReason.SignInDeclined =>
            "The Bitbucket sign-in was declined: the MCP client offered the sign-in link and it was turned " +
            "down or dismissed, so this call did not reach Bitbucket. Ask the user before calling again — " +
            "every call that needs a sign-in offers the link again.",

        _ => "Bitbucket authentication is required.",
    };

    // -------------------------------------------------------------------------------------------
    // Bitbucket API failures
    // -------------------------------------------------------------------------------------------

    private static string Api(BitbucketApiException exception, ToolCallContext context)
    {
        var status = (int) exception.StatusCode;
        var detail = Detail(exception);

        return status switch
        {
            400 => BadRequest(exception, detail),
            401 => Unauthorized(detail),
            403 => Forbidden(detail, context),
            404 => NotFound(detail, context),
            409 => Conflict(detail),
            429 => RateLimited(exception, detail),
            DiffTooLargeStatus => DiffTooLarge(detail),
            >= 500 => ServerError(exception, status, detail),
            _ => Other(status, detail),
        };
    }

    private static string BadRequest(BitbucketApiException exception, string? detail)
    {
        var message = new StringBuilder("Bitbucket rejected the request as invalid (400).");
        Append(message, detail);

        var fields = exception.Error?.Error?.Fields;

        if (fields is { Count: > 0 })
        {
            message.Append("\nField errors:");

            foreach (var (field, errors) in fields)
            {
                message.Append("\n  ").Append(field).Append(": ").Append(string.Join(" ", errors));
            }
        }

        message.Append("\nFix the named arguments and call again; retrying unchanged will fail the same way.");
        return message.ToString();
    }

    private static string Unauthorized(string? detail)
    {
        var message = new StringBuilder("Bitbucket rejected the credentials (401 Unauthorized).");
        Append(message, detail);

        message
            .Append("\nThe token is missing, expired, revoked — or was created without any Bitbucket scope at ")
            .Append("all, which Bitbucket reports as \"API Token provided has no Bitbucket scopes\" and which ")
            .Append("no amount of signing in will fix. An Atlassian API token has to be created with the ")
            .Append("Create API token with scopes button; the plain button makes an unscoped one that cannot ")
            .Append("call this API. Scopes cannot be added afterwards, so that means a new token.")
            .Append("\nOtherwise: run `bitbucket-mcp login` to sign in again, or replace ")
            .Append("BITBUCKET_ACCESS_TOKEN / BITBUCKET_API_TOKEN in this server's environment.")
            .Append("\nBitbucket has required auth headers since 2026-05: a token in a URL or a body is a 401.");

        return message.ToString();
    }

    private static string Forbidden(string? detail, ToolCallContext context)
    {
        var message = new StringBuilder("Bitbucket refused this operation (403 Forbidden).");
        Append(message, detail);

        // A pipeline 403 is almost always one specific thing — a credential that predates these
        // tools — so it gets its own diagnosis rather than the general scopes-or-access one. The
        // branch below is left exactly as it was, so no pull-request 403 grows a line.
        if (context.Scope is ToolScope.Pipeline)
        {
            message
                .Append("\nReading Bitbucket Pipelines needs a scope the pull-request tools do not, so a ")
                .Append("credential created before these tools existed will not have it. This is very likely ")
                .Append("not a repository-permission problem.")
                .Append("\n  OAuth consumer: add Pipelines: Read (scope ").Append(PipelineScope)
                .Append("), then run `bitbucket-mcp logout` and `bitbucket-mcp login` — widening a consumer ")
                .Append("does not widen a grant that was already cached.")
                .Append("\n  Atlassian API token: it needs ").Append(PipelineApiTokenScope)
                .Append(". A token's scopes cannot be edited after it is created, so this means a new token ")
                .Append("carrying that scope alongside the ones the pull-request tools use.")
                .Append("\nlistCodeInsights needs no extra scope and often names the failing file and line ")
                .Append("without one.");

            return message.ToString();
        }

        message.Append("\nEither the credential lacks a scope or the account lacks write access to ")
            .Append(Target(context))
            .Append(". Scopes do not imply one another, so read and write are both needed for what this call ")
            .Append("touches: OAuth consumer scopes ").Append(RequiredScopes)
            .Append("; Atlassian API token scopes ").Append(RequiredApiTokenScopes).Append('.')
            .Append("\nAn API token works either as Basic, via BITBUCKET_EMAIL + BITBUCKET_API_TOKEN, or as ")
            .Append("Bearer via BITBUCKET_ACCESS_TOKEN — Bitbucket has accepted both since 2026-08. The ")
            .Append("scopes are what matter here, not which header carried them.");

        return message.ToString();
    }

    /// <summary>The message for an <see cref="HttpClient"/> request timeout.</summary>
    private static string Timeout(ToolCallContext context)
    {
        var message = new StringBuilder("Bitbucket did not answer in time (the request timed out).");

        message.Append("\nThis call was reading ").Append(Target(context)).Append('.');

        if (context.Scope is ToolScope.Pipeline)
        {
            message.Append("\nA very large pipeline log can take longer than the client will wait. Ask for ")
                .Append("less of it: a smaller maxLines, or pattern=\"...\" to search instead of streaming ")
                .Append("the whole file.");
        }
        else
        {
            message.Append("\nAsk for less in one call — a smaller pageSize, or a diff of named paths rather ")
                .Append("than a whole pull request — and try again.");
        }

        return message.ToString();
    }

    private static string NotFound(string? detail, ToolCallContext context)
    {
        var message = new StringBuilder("Bitbucket has no such resource (404 Not Found).");
        Append(message, detail);

        // Something inside a repository - a run, a step's log - is missing far more often than the
        // repository is wrong, so it leads, and the slug advice follows as the other possibility.
        if (context.Resource is { } resource)
        {
            var repository = Repository(context);

            message.Append("\nThis call looked for ").Append(resource).Append(" in ").Append(repository).Append('.');

            if (context.IfMissing is { } ifMissing)
            {
                message.Append('\n').Append(ifMissing);
            }

            message.Append("\nIf ").Append(repository).Append(" is not the repository meant: workspace and repository ")
                .Append("are the two URL segments of bitbucket.org/{workspace}/{repository}, the slugs rather than ")
                .Append("the display names, and Bitbucket answers 404, not 403, for a private repository the ")
                .Append("credential cannot see.");

            return message.ToString();
        }

        message.Append("\nThis call looked for ").Append(Target(context)).Append('.')
            .Append("\nworkspace and repository are the two URL segments of ")
            .Append("bitbucket.org/{workspace}/{repository} — the slugs, not the display names. A pull request ")
            .Append("number belongs to one repository, so the same number in a different repository is a ")
            .Append("different pull request (or none).")
            .Append("\nBitbucket also answers 404 — not 403 — for a private repository the credential cannot ")
            .Append("see, so check the token's access if the slugs are right.");

        return message.ToString();
    }

    /// <summary>
    /// A commit filter that names no commit of the repository. The repository was read, so the
    /// slugs are right, and the advice is about the hash.
    /// </summary>
    private static string UnknownCommit(UnknownCommitException exception, ToolCallContext context)
    {
        var message = new StringBuilder()
            .Append("Commit ").Append(exception.Commit).Append(" is not in ").Append(Repository(context))
            .Append(" (404 Not Found).");

        Append(message, Detail(exception.Answer));

        message
            .Append("\nThe hash may be mistyped, or name a commit of another repository, such as the fork a pull ")
            .Append("request comes from. targetBranch finds a branch's runs by its name instead.");

        return message.ToString();
    }

    /// <summary>
    /// The 404 of a range whose starting commit the repository does not have — the one 404 whose
    /// likely cause is not a slug, so it does not get <see cref="NotFound"/>'s advice about slugs.
    /// </summary>
    /// <param name="exception">Bitbucket's answer.</param>
    /// <param name="sinceCommit">The commit the caller asked to diff from.</param>
    /// <param name="repository">The <c>workspace/slug</c> the range was looked up in.</param>
    internal static McpException SinceCommitNotFound(BitbucketApiException exception, string sinceCommit, string repository)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var message = new StringBuilder()
            .Append("sinceCommit ").Append(sinceCommit).Append(" is not a commit of ").Append(repository)
            .Append(" (404 Not Found).");

        Append(message, Detail(exception));

        message
            .Append("\nThe hash may be mistyped, or a force-push replaced the commits it named and Bitbucket no ")
            .Append("longer has it. Omit sinceCommit to review the whole pull request instead; the sourceCommit ")
            .Append("getPullRequest reports is the sinceCommit of the next re-review.");

        return new McpException(message.ToString(), exception);
    }

    private static string Conflict(string? detail)
    {
        var message = new StringBuilder("Bitbucket reported a conflict (409).");
        Append(message, detail);

        message
            .Append("\nFor a merge this normally means the branches conflict, the pull request is already ")
            .Append("merged or declined, or the destination branch moved since it was opened. Re-read it with ")
            .Append("getPullRequest, resolve the conflict in git and push, then merge again. Retrying the same ")
            .Append("merge without changing anything will conflict again.");

        return message.ToString();
    }

    private static string RateLimited(BitbucketApiException exception, string? detail)
    {
        var message = new StringBuilder("Bitbucket rate-limited this request (429 Too Many Requests).");
        Append(message, detail);

        if (exception.RetryAttempts > 0)
        {
            message.Append(CultureInfo.InvariantCulture,
                $"\nIt was already retried {exception.RetryAttempts} time(s) with backoff, honouring Retry-After, and was still throttled.");
        }

        // Bitbucket's own number beats a guess. A Retry-After of zero is not one: it means "come
        // back now", which is exactly what the retries above already did.
        if (exception.RetryAfterSeconds is { } seconds && seconds > 0)
        {
            message.Append(CultureInfo.InvariantCulture,
                $"\nBitbucket's Retry-After says to try again in ~{seconds}s, and cut the request rate: ask for ");
        }
        else
        {
            message.Append("\nWait about a minute before calling again, and cut the request rate: ask for ");
        }

        message
            .Append("fewer items per page, and fetch diffs per file (mode=\"diffstat\" then paths=[...]) instead ")
            .Append("of whole pull requests.");

        return message.ToString();
    }

    private static string DiffTooLarge(string? detail)
    {
        var message = new StringBuilder("Bitbucket refused to build this diff because it is too large (555).");
        Append(message, detail);

        message
            .Append("\nDiff too large; use mode=diffstat then paths=[...].")
            .Append("\nCall getPullRequestDiff with mode=\"diffstat\" to list the changed files, then call it ")
            .Append("again with mode=\"diff\" and paths=[\"...\"] naming only the files you need. The threshold ")
            .Append("is around 8,000 changed lines or 200 files, and no amount of retrying moves it.");

        return message.ToString();
    }

    private static string ServerError(BitbucketApiException exception, int status, string? detail)
    {
        var message = new StringBuilder();
        message.Append(CultureInfo.InvariantCulture, $"Bitbucket failed on its own side (HTTP {status}).");
        Append(message, detail);

        message.Append(exception.RetryAttempts > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"\nThe request was already retried {exception.RetryAttempts} time(s) with backoff, so this is not a single unlucky call.")
            : "\nThis status is retried automatically when it is transient, so it arrived on the first attempt.");

        message
            .Append("\nNothing in the request needs changing. Try again in a few minutes, and check ")
            .Append("https://bitbucket.status.atlassian.com/ if it persists.");

        return message.ToString();
    }

    private static string Other(int status, string? detail)
    {
        var message = new StringBuilder();
        message.Append(CultureInfo.InvariantCulture, $"Bitbucket returned an unexpected HTTP {status}.");
        Append(message, detail);
        return message.ToString();
    }

    /// <summary>Bitbucket's own words about the failure, when it supplied any.</summary>
    /// <remarks>
    /// The fallback to the raw body is load-bearing, not defensive. <c>ErrorEnvelopeDto.Error</c> is
    /// an object, and several of Bitbucket's most useful errors put a bare string there instead —
    /// <c>{"error": "API Token provided has no Bitbucket scopes."}</c> being the one a
    /// misconfigured token actually hits. Parsing fails, the envelope comes back null, and without
    /// this the single sentence that explains the failure is dropped in favour of generic advice.
    /// </remarks>
    private static string? Detail(BitbucketApiException exception)
    {
        var error = exception.Error?.Error;

        if (!string.IsNullOrWhiteSpace(error?.Message))
        {
            return Combine(error.Message.Trim(), error.Detail);
        }

        if (!string.IsNullOrWhiteSpace(error?.Detail))
        {
            return error.Detail.Trim();
        }

        return RawBodySnippet(exception.RawBody);
    }

    /// <summary>
    /// A one-line rendering of a response body that did not parse as the documented envelope.
    /// </summary>
    /// <remarks>
    /// Collapsed to a single line and capped, because the body may be an HTML error page from a
    /// proxy rather than anything Bitbucket wrote, and a wall of markup helps nobody.
    /// </remarks>
    private static string? RawBodySnippet(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        var collapsed = string.Join(' ', rawBody.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries));

        // An empty object is what a fields= filter leaves of an error body it stripped: it says
        // nothing, and "Bitbucket said: {}" is worse than no line at all.
        if (collapsed.Length == 0 || collapsed.StartsWith('<') || collapsed is "{}" or "{ }")
        {
            return null;
        }

        return collapsed.Length <= MaxRawDetailLength ? collapsed : collapsed[..MaxRawDetailLength] + "...";
    }

    private static string Combine(string message, string? detail) =>
        string.IsNullOrWhiteSpace(detail) || message.Contains(detail.Trim(), StringComparison.Ordinal)
            ? message
            : message + " " + detail.Trim();

    private static void Append(StringBuilder message, string? detail)
    {
        if (!string.IsNullOrWhiteSpace(detail))
        {
            message.Append("\nBitbucket said: ").Append(detail);
        }
    }

    /// <summary>Names the thing the call was addressing, for the 403 and 404 messages.</summary>
    private static string Target(ToolCallContext context) =>
        context.PullRequestId is { } id
            ? string.Create(CultureInfo.InvariantCulture, $"pull request #{id} in {Repository(context)}")
            : $"repository {Repository(context)}";

    /// <summary>The call's <c>workspace/repository</c>, with <c>?</c> for a part it did not have.</summary>
    private static string Repository(ToolCallContext context)
    {
        var workspace = string.IsNullOrWhiteSpace(context.Workspace) ? "?" : context.Workspace;
        var repository = string.IsNullOrWhiteSpace(context.Repository) ? "?" : context.Repository;

        return $"{workspace}/{repository}";
    }

    // -------------------------------------------------------------------------------------------
    // Everything else
    // -------------------------------------------------------------------------------------------

    /// <summary>
    /// The catch-all. The type name goes in the message because it is the one detail that makes an
    /// unanticipated failure reportable; the stack trace goes to stderr at Debug, where it can be
    /// turned on with <c>BITBUCKET_MCP_LOG_LEVEL=Debug</c> without polluting the model's context.
    /// </summary>
    private static McpException Unexpected(Exception exception, ToolCallContext context)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                exception,
                "Tool {Tool} failed unexpectedly for {Workspace}/{Repository} #{PullRequestId}",
                context.Tool,
                context.Workspace,
                context.Repository,
                context.PullRequestId);
        }

        return new McpException(
            $"Unexpected error: {exception.GetType().Name}: {exception.Message}", exception);
    }
}
