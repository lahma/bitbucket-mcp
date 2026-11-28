namespace Bitbucket.Mcp.Authentication;

/// <summary>
/// Puts a URL in front of the user through the MCP client of the current tool call: a URL-mode
/// elicitation, which the client shows with the URL's domain and opens in a browser once the user
/// consents.
/// </summary>
/// <remarks>
/// <see cref="InteractiveAuthenticator"/> takes one for the current call instead of opening a
/// browser itself, so the sign-in link appears where the user is already looking — the client —
/// rather than only on stderr when no browser can be launched. <see cref="ClientUrlElicitor"/> is
/// the implementation; the interface is the seam the authenticator's tests stand in for.
/// </remarks>
internal interface IUrlElicitor
{
    /// <summary>Asks the client to show <paramref name="url"/>, and returns what the user answered.</summary>
    /// <param name="elicitationId">Correlates this request with <see cref="CompleteAsync"/>.</param>
    /// <param name="url">What the user is to open. It must appear in no other field.</param>
    /// <param name="message">Why: shown beside the URL. It must not contain a URL itself.</param>
    /// <param name="cancellationToken">Cancellation, which withdraws the prompt.</param>
    /// <exception cref="ModelContextProtocol.McpException">The client answered with an error.</exception>
    /// <exception cref="InvalidOperationException">The request could not be sent to the client.</exception>
    ValueTask<UrlElicitationAnswer> ElicitAsync(string elicitationId, string url, string message, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the client that the out-of-band step an accepted elicitation started is over, so that
    /// it can put its prompt away.
    /// </summary>
    /// <exception cref="ModelContextProtocol.McpException">The notification could not be sent.</exception>
    /// <exception cref="InvalidOperationException">The notification could not be sent.</exception>
    ValueTask CompleteAsync(string elicitationId, CancellationToken cancellationToken);
}

/// <summary>What the user answered when the client offered a URL.</summary>
internal enum UrlElicitationAnswer
{
    /// <summary>The user consented, and the client opened the URL.</summary>
    Accepted,

    /// <summary>The user refused.</summary>
    Declined,

    /// <summary>The user dismissed the prompt without choosing.</summary>
    Cancelled,
}
