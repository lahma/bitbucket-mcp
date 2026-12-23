# Sign-in and tokens

Bitbucket's refresh tokens are single-use: losing a rotation signs the user out, and spending one twice
destroys a working grant. `OAuthCredentialProvider` is the only place that spends or stores one, and its
doc comment gives the order that keeps this safe. Read it before you change the refresh, the lock or
`TokenStore`.

Bitbucket removed app passwords on 2026-07-28, so there is no support for them to add.

## Decisions

### D12: the OAuth callback listens on a raw `TcpListener`

It answers one request shape. `HttpListener` behaves differently per platform, with a URL ACL on
Windows and another implementation elsewhere.

**Risk R3, the callback host.** Bitbucket compares the redirect URI as a string. A consumer may have
`localhost` registered where the server sends `127.0.0.1`, or the name may resolve to IPv6 first. So the
listener binds both `127.0.0.1` and `::1`, and `BITBUCKET_OAUTH_CALLBACK_HOST` sets the host.

### D13: a confidential OAuth client, without PKCE

The user creates their own consumer; its key and secret authenticate at the token endpoint with Basic.
Bitbucket Cloud's support for PKCE is unconfirmed. The place to add it is small, and
`InteractiveAuthenticator`'s comment names it.

### D14: an access token's lifetime comes from `expires_in`

It is never hard-coded, because Atlassian's documentation gives both one hour and two. A token counts as
expired 60 seconds early.

### D29: a sign-in that a tool call starts shows its link in that call's client

When the call's client declared URL-mode elicitation, as Claude Code does, the authorize URL goes out as
a URL elicitation and the server opens no browser. That is one prompt, in the window the user is looking
at. Before, a server that could not launch a browser left the URL on stderr, which most clients never
show.

- **The client has to be the one of that call.** A call-tool filter runs each call inside
  `ClientUrlElicitor.RunInToolCallAsync`, whose `AsyncLocal` carries the request-scoped `McpServer` down
  to `InteractiveAuthenticator`. The root server will not do: on protocol 2026-07-28 a client declares
  its capabilities per request, and the elicitation is delivered as an input request of that call.
- **The rest of the flow is the same either way:** the listener is bound first, then `state`, the
  timeout and the token exchange. When the callback lands, the server sends
  `notifications/elicitation/complete`.
- **A declined or dismissed link ends the sign-in at once** as `SignInDeclined`. The server does not
  wait for a callback that will not come, and opens no browser behind the user's answer.
- **The browser path stays** for a client without URL mode, a client that fails the request, and
  `bitbucket-mcp login`. `BITBUCKET_MCP_NO_BROWSER` turns the sign-in off altogether, because whoever
  opens the link, the browser has to reach this machine's loopback listener.
- **The request timeout bounds Bitbucket alone.** The sign-in runs inside the request that needs the
  credential, and `HttpClient.Timeout` covered both: at 100 s it cut the 180 s of
  `BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS` short. It is now infinite, and `RequestTimeoutHandler`, below
  `AuthenticationHandler`, bounds each exchange. The token endpoint's client uses the same handler with
  30 s.
- **A timeout is recognised by the `TimeoutException` inside it.** On .NET 10 `HttpClient` stamps its own
  timeout with its own cancelled token, so the token alone cannot tell a timeout from a cancellation.

`SignInElicitationTests` drives accepting, declining and dismissing through a real `McpClient` on both
protocol revisions.

**Risk R4, the outcome of an interactive sign-in.** A browser flow can fail in ways a tool call has no
words for: the user closed the tab, denied consent or never came back. The outcome is therefore
explicit, never a null or a bare timeout: an authorization code in `InteractiveAuthorizationResult`, or
an `AuthenticationRequiredException` whose `Reason` names what happened.
