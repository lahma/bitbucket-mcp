using System.Globalization;
using System.Net;
using System.Net.Sockets;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Configuration;

using ModelContextProtocol;

namespace Bitbucket.Mcp.Tests.Authentication;

/// <summary>
/// The browser half of the OAuth flow, driven end to end without a desktop session: the
/// <c>openBrowser</c> seam is replaced by a fake that reads the authorization URL and issues the
/// redirect itself, exactly as a browser would.
/// </summary>
public sealed class InteractiveAuthenticatorTests
{
    [Test]
    public async Task AuthorizeReturnsTheCodeAndTheRedirectUriItWasIssuedAgainst()
    {
        var options = OptionsWithScratchPort();
        var browser = new FakeBrowser(state => $"code=browser-code&state={state}", TestContext.CurrentContext.CancellationToken);

        var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open);

        var result = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Code, Is.EqualTo("browser-code"));
        Assert.That(result.RedirectUri, Is.EqualTo(InteractiveAuthenticator.BuildRedirectUri(options)));

        Assert.That(result.RedirectUri, Is.EqualTo($"http://127.0.0.1:{options.OAuthCallbackPort.ToString(CultureInfo.InvariantCulture)}/callback"));

        await browser.Callback;
    }

    /// <summary>
    /// The authorization URL is the one thing the user may have to open by hand, and every
    /// parameter in it is load bearing — not least <c>state</c>, which is what ties the callback we
    /// accept to the request we made.
    /// </summary>
    [Test]
    public async Task AuthorizeUrlCarriesTheClientIdResponseTypeStateAndEscapedRedirectUri()
    {
        var options = OptionsWithScratchPort();
        var browser = new FakeBrowser(state => $"code=browser-code&state={state}", TestContext.CurrentContext.CancellationToken);

        var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open);

        _ = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

        var url = browser.OpenedUrl;

        Assert.That(url, Is.Not.Null);
        Assert.That(url, Does.StartWith("https://bitbucket.org/site/oauth2/authorize?"));
        Assert.That(AuthTestSupport.QueryValue(url, "client_id"), Is.EqualTo(AuthTestSupport.ConsumerKey));
        Assert.That(AuthTestSupport.QueryValue(url, "response_type"), Is.EqualTo("code"));
        Assert.That(AuthTestSupport.QueryValue(url, "redirect_uri"), Is.EqualTo(InteractiveAuthenticator.BuildRedirectUri(options)));

        // Escaped, not interpolated raw: an unescaped "://" would end the parameter early.
        Assert.That(url, Does.Contain(Uri.EscapeDataString(InteractiveAuthenticator.BuildRedirectUri(options))));

        // 128 bits of CSPRNG entropy, base64url encoded.
        Assert.That(AuthTestSupport.QueryValue(url, "state").Length, Is.EqualTo(22));

        await browser.Callback;
    }

    [Test]
    public async Task EachSignInGetsItsOwnStateValue()
    {
        var states = new List<string>();

        for (var i = 0; i < 2; i++)
        {
            var options = OptionsWithScratchPort();
            var browser = new FakeBrowser(state => $"code=browser-code&state={state}", TestContext.CurrentContext.CancellationToken);
            var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open);

            _ = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

            states.Add(AuthTestSupport.QueryValue(browser.OpenedUrl!, "state"));

            await browser.Callback;
        }

        Assert.That(states, Is.Unique);
    }

    [Test]
    public async Task ErrorRedirectBecomesAnInteractiveFailureNamingTheReason()
    {
        var options = OptionsWithScratchPort();

        var browser = new FakeBrowser(
            state => $"error=access_denied&error_description=The+user+refused&state={state}",
            TestContext.CurrentContext.CancellationToken);

        var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open);

        var failure = await Expect.ThrowsAsync<AuthenticationRequiredException>(async () => await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken));

        Assert.That(failure.Reason, Is.EqualTo(AuthenticationRequiredReason.InteractiveFailed));
        Assert.That(failure.Message, Does.Contain("access_denied"));
        Assert.That(failure.Message, Does.Contain("The user refused"));
        Assert.That(failure.AuthorizeUrl, Is.Not.Null);

        await browser.Callback;
    }

    /// <summary>
    /// A machine with no way to launch a browser is not a failure: the URL is logged and the
    /// listener stays up, so the user can paste it into a browser somewhere else.
    /// </summary>
    [Test]
    public async Task BrowserThatWillNotOpenStillLeavesTheListenerWaiting()
    {
        var options = OptionsWithScratchPort();

        var browser = new FakeBrowser(
            state => $"code=pasted-by-hand&state={state}",
            TestContext.CurrentContext.CancellationToken,
            opened: false);

        var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open);

        var result = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Code, Is.EqualTo("pasted-by-hand"));

        await browser.Callback;
    }

    [Test]
    public async Task PortAlreadyInUseIsReportedWithTheAuthorizeUrlAndTheVariableToChange()
    {
        var options = OptionsWithScratchPort();

        var squatter = new TcpListener(IPAddress.Loopback, options.OAuthCallbackPort);
        squatter.Start();

        try
        {
            var authenticator = new InteractiveAuthenticator(
                options,
                AuthTestSupport.Loggers,
                (_, _) => throw new InvalidOperationException("The browser must not be opened when the port is taken."));

            var failure = await Expect.ThrowsAsync<AuthenticationRequiredException>(async () => await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken));

            Assert.That(failure.Reason, Is.EqualTo(AuthenticationRequiredReason.InteractiveFailed));
            Assert.That(failure.Message, Does.Contain("BITBUCKET_OAUTH_CALLBACK_PORT"));
            Assert.That(failure.AuthorizeUrl, Is.Not.Null);
        }
        finally
        {
            squatter.Dispose();
        }
    }

    [Test]
    public async Task NoBrowserModeRefusesToStartTheFlowAtAll()
    {
        var options = OptionsWithScratchPort() with { NoBrowser = true };

        var authenticator = new InteractiveAuthenticator(
            options,
            AuthTestSupport.Loggers,
            (_, _) => throw new InvalidOperationException("No browser may be opened."));

        var failure = await Expect.ThrowsAsync<AuthenticationRequiredException>(async () => await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken));

        Assert.That(failure.Reason, Is.EqualTo(AuthenticationRequiredReason.BrowserUnavailable));
        Assert.That(failure.Message, Does.Contain("BITBUCKET_MCP_NO_BROWSER"));
    }

    /// <summary>
    /// A client that can show a URL is handed the authorization URL instead of the server opening a
    /// browser itself, so the user sees one prompt rather than two — and the flow still completes
    /// through the loopback listener, which the client's browser is redirected to like any other.
    /// </summary>
    [Test]
    public async Task AClientThatShowsUrlsIsOfferedTheLinkAndNoBrowserIsLaunched()
    {
        var options = OptionsWithScratchPort();
        var browser = FakeBrowser.GrantingCode("client-code", TestContext.CurrentContext.CancellationToken);
        var client = new FakeUrlElicitor(UrlElicitationAnswer.Accepted, browser);

        var authenticator = new InteractiveAuthenticator(
            options,
            AuthTestSupport.Loggers,
            (_, _) => throw new InvalidOperationException("The server must not open a browser when the client shows the link."),
            () => client);

        var result = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Code, Is.EqualTo("client-code"));
        Assert.That(result.RedirectUri, Is.EqualTo(InteractiveAuthenticator.BuildRedirectUri(options)));

        var url = client.ElicitedUrl;

        Assert.That(url, Does.StartWith("https://bitbucket.org/site/oauth2/authorize?"));
        Assert.That(AuthTestSupport.QueryValue(url!, "client_id"), Is.EqualTo(AuthTestSupport.ConsumerKey));
        Assert.That(AuthTestSupport.QueryValue(url!, "redirect_uri"), Is.EqualTo(InteractiveAuthenticator.BuildRedirectUri(options)));

        // The id correlates the prompt with its completion; it is not the CSRF state, which stays
        // a value only the authorization URL carries.
        Assert.That(client.ElicitationId, Is.Not.Null.And.Not.Empty);
        Assert.That(client.ElicitationId, Is.Not.EqualTo(AuthTestSupport.QueryValue(url!, "state")));

        // The client renders the message beside the link: it says what the link is and where the
        // browser comes back to — and, as the elicitation spec requires, carries no URL of its own.
        Assert.That(client.Message, Does.Contain("Bitbucket"));
        Assert.That(client.Message, Does.Contain(options.OAuthCallbackPort.ToString(CultureInfo.InvariantCulture)));
        Assert.That(client.Message, Does.Not.Contain("://"));

        // The callback arrived, so the client is told the out-of-band step is over.
        Assert.That(client.Completed, Is.EqualTo(new[] { client.ElicitationId }));

        await browser.Callback;
    }

    /// <summary>
    /// The user said no when the client offered the link. Nothing waits out the timeout for a
    /// callback that will not come, and nothing opens a browser behind the user's back: the sign-in
    /// ends at once, with a reason of its own.
    /// </summary>
    [TestCase(nameof(UrlElicitationAnswer.Declined))]
    [TestCase(nameof(UrlElicitationAnswer.Cancelled))]
    public async Task ALinkTheUserTurnsDownEndsTheSignInWithoutABrowser(string answer)
    {
        var options = OptionsWithScratchPort();
        var client = new FakeUrlElicitor(Enum.Parse<UrlElicitationAnswer>(answer), browser: null);

        var authenticator = new InteractiveAuthenticator(
            options,
            AuthTestSupport.Loggers,
            (_, _) => throw new InvalidOperationException("A declined link must not open a browser."),
            () => client);

        var failure = await Expect.ThrowsAsync<AuthenticationRequiredException>(async () => await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken));

        Assert.That(failure.Reason, Is.EqualTo(AuthenticationRequiredReason.SignInDeclined));

        // The listener is gone and its state is spent, so the URL would lead nowhere.
        Assert.That(failure.AuthorizeUrl, Is.Null);
        Assert.That(client.Completed, Is.Empty);
    }

    /// <summary>
    /// A client that declared URL mode but then fails the request is not the end of the sign-in:
    /// the server falls back to opening the browser itself, exactly as for a client without it.
    /// </summary>
    [Test]
    public async Task AClientThatFailsToShowTheLinkFallsBackToTheBrowser()
    {
        var options = OptionsWithScratchPort();
        var browser = FakeBrowser.GrantingCode("browser-code", TestContext.CurrentContext.CancellationToken);
        var client = new FakeUrlElicitor(UrlElicitationAnswer.Accepted, browser: null)
        {
            Failure = new McpException("Method not found"),
        };

        var authenticator = new InteractiveAuthenticator(options, AuthTestSupport.Loggers, browser.Open, () => client);

        var result = await authenticator.AuthorizeAsync(AuthTestSupport.ConsumerKey, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Code, Is.EqualTo("browser-code"));
        Assert.That(browser.OpenedUrl, Is.EqualTo(client.ElicitedUrl));
        Assert.That(client.Completed, Is.Empty);

        await browser.Callback;
    }

    /// <summary>
    /// Availability is answered from configuration alone — no port probe, no display check, no
    /// search for a browser binary — because it is consulted on the error path and by <c>status</c>.
    /// </summary>
    [TestCase(false, "key", "secret", true)]
    [TestCase(true, "key", "secret", false)]
    [TestCase(false, null, "secret", false)]
    [TestCase(false, "key", null, false)]
    [TestCase(false, null, null, false)]
    [TestCase(true, null, null, false)]
    public void AvailabilityIsDecidedByConfigurationAlone(bool noBrowser, string? key, string? secret, bool expected)
    {
        var authenticator = new InteractiveAuthenticator(
            new BitbucketMcpOptions { NoBrowser = noBrowser, OAuthKey = key, OAuthSecret = secret },
            AuthTestSupport.Loggers,
            (_, _) => throw new InvalidOperationException("IsAvailable must not open anything."));

        Assert.That(authenticator.IsAvailable, Is.EqualTo(expected));
    }

    [Test]
    public void RedirectUriMatchesTheDocumentedDefaultAndBracketsIpv6Hosts()
    {
        Assert.That(InteractiveAuthenticator.BuildRedirectUri(new BitbucketMcpOptions()), Is.EqualTo("http://127.0.0.1:33418/callback"));

        Assert.That(InteractiveAuthenticator.BuildRedirectUri(new BitbucketMcpOptions { OAuthCallbackHost = "localhost" }), Is.EqualTo("http://localhost:33418/callback"));

        Assert.That(InteractiveAuthenticator.BuildRedirectUri(new BitbucketMcpOptions { OAuthCallbackHost = "::1" }), Is.EqualTo("http://[::1]:33418/callback"));
    }

    private static BitbucketMcpOptions OptionsWithScratchPort() => new()
    {
        OAuthKey = AuthTestSupport.ConsumerKey,
        OAuthSecret = AuthTestSupport.ConsumerSecret,
        OAuthCallbackPort = AuthTestSupport.FreeScratchPort(),
    };

    /// <summary>
    /// Stands in for an MCP client that declared URL-mode elicitation: records what it was asked to
    /// show, answers as the user would, and on <see cref="UrlElicitationAnswer.Accepted"/> opens the
    /// link in <c>browser</c>, the way a client does once the user consents.
    /// </summary>
    private sealed class FakeUrlElicitor(UrlElicitationAnswer answer, FakeBrowser? browser) : IUrlElicitor
    {
        private readonly List<string> _completed = [];

        /// <summary>Thrown from <see cref="ElicitAsync"/> after recording the request, when set.</summary>
        internal Exception? Failure { get; init; }

        internal string? ElicitationId { get; private set; }

        internal string? ElicitedUrl { get; private set; }

        internal string? Message { get; private set; }

        /// <summary>The elicitation ids the server reported complete, in order.</summary>
        internal IReadOnlyList<string> Completed => _completed;

        public ValueTask<UrlElicitationAnswer> ElicitAsync(string elicitationId, string url, string message, CancellationToken cancellationToken)
        {
            ElicitationId = elicitationId;
            ElicitedUrl = url;
            Message = message;

            if (Failure is { } failure)
            {
                throw failure;
            }

            if (answer is UrlElicitationAnswer.Accepted)
            {
                browser?.Follow(url);
            }

            return ValueTask.FromResult(answer);
        }

        public ValueTask CompleteAsync(string elicitationId, CancellationToken cancellationToken)
        {
            _completed.Add(elicitationId);
            return ValueTask.CompletedTask;
        }
    }
}
