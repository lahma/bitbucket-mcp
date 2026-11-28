using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bitbucket.Mcp.Authentication;

/// <summary>
/// Shows a URL to the user through the MCP client a tool call came from, as a URL-mode
/// elicitation (D29).
/// </summary>
/// <remarks>
/// <para>
/// A sign-in starts far below the tool that needs it — inside the HTTP handler chain, when the
/// credential provider finds no token — where nothing knows which client the call came from. So
/// the call-tool filter that <c>McpServerSetup.WithBitbucketTools</c> registers runs each call
/// inside <see cref="RunInToolCallAsync{T}"/>, and an <see cref="AsyncLocal{T}"/> carries the
/// call's server down: from the filter to the handler chain is one async call chain, so the value
/// arrives without a parameter on any tool, client or provider method in between. Outside a tool
/// call — <c>bitbucket-mcp login</c> — there is none, and the browser path applies.
/// </para>
/// <para>
/// It has to be the request's own server, not the root one. On the 2026-07-28 revision a client
/// declares its capabilities on every request, in <c>_meta</c>, and only the request-scoped server
/// reads them; on earlier revisions they come from <c>initialize</c>, and the request-scoped server
/// reports those. It is also the one that delivers the elicitation the way the revision wants: as a
/// request of its own on 2025-11-25, and on 2026-07-28 as an input request in the call's result
/// (MRTR), which holds the call until the client calls again with the answer.
/// </para>
/// </remarks>
internal sealed class ClientUrlElicitor : IUrlElicitor
{
    /// <summary>The request-scoped server of the tool call this async flow is serving.</summary>
    private static readonly AsyncLocal<McpServer?> ToolCallServer = new();

    private readonly McpServer _server;

    private ClientUrlElicitor(McpServer server) => _server = server;

    /// <summary>Runs one tool call with <paramref name="server"/> as the server it came in on.</summary>
    /// <remarks>
    /// The value is set inside an async method, so it is undone when the method returns: nothing
    /// outside the call ever sees it, concurrent calls each see their own, and no scope has to be
    /// disposed.
    /// </remarks>
    internal static async ValueTask<T> RunInToolCallAsync<T>(McpServer server, Func<ValueTask<T>> call)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(call);

        ToolCallServer.Value = server;

        return await call().ConfigureAwait(false);
    }

    /// <summary>
    /// The elicitor of the current tool call, or <see langword="null"/> outside one or when its
    /// client did not declare URL mode — a client that declares only form mode cannot render a link,
    /// and sending it one would fail the call instead of falling back to the browser.
    /// </summary>
    internal static IUrlElicitor? ForCurrentToolCall() =>
        ToolCallServer.Value is { ClientCapabilities.Elicitation.Url: not null } server
            ? new ClientUrlElicitor(server)
            : null;

    /// <inheritdoc />
    public async ValueTask<UrlElicitationAnswer> ElicitAsync(
        string elicitationId,
        string url,
        string message,
        CancellationToken cancellationToken)
    {
        var result = await _server.ElicitAsync(
            new ElicitRequestParams
            {
                Mode = "url",
                ElicitationId = elicitationId,
                Url = url,
                Message = message,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.IsAccepted)
        {
            return UrlElicitationAnswer.Accepted;
        }

        // "cancel", and anything a client invents: either way, no consent was given.
        return string.Equals(result.Action, "decline", StringComparison.OrdinalIgnoreCase)
            ? UrlElicitationAnswer.Declined
            : UrlElicitationAnswer.Cancelled;
    }

    /// <inheritdoc />
    public async ValueTask CompleteAsync(string elicitationId, CancellationToken cancellationToken) =>
        await _server.SendNotificationAsync(
            NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = elicitationId },
            McpJsonUtilities.DefaultOptions,
            cancellationToken).ConfigureAwait(false);
}
