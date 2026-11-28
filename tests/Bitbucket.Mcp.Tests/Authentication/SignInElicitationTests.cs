using System.Collections.Concurrent;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Configuration;
using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Tools;

using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Bitbucket.Mcp.Tests.Authentication;

/// <summary>
/// The sign-in a tool call starts when there is no token, driven end to end through a real
/// <see cref="McpClient"/>: the authorization URL has to reach the user, and the call has to carry
/// on once Bitbucket's redirect lands on the loopback listener.
/// </summary>
/// <remarks>
/// <para>
/// A client that declared URL-mode elicitation is sent the link as one, and the server opens no
/// browser of its own; any other client gets the browser, exactly as before. Everything between the
/// client and Bitbucket is the production code: the call-tool filter that makes the request's
/// server visible to the HTTP handler chain, the refresh state machine, the authenticator and its
/// listener. Only the two HTTP endpoints and the browsers are stubs.
/// </para>
/// <para>
/// Each case runs on both ways a client declares its capabilities — once at <c>initialize</c>
/// (2025-11-25), and on every request in <c>_meta</c> (2026-07-28), where the elicitation also
/// travels differently: as an input request in the tool call's result, which the client answers by
/// calling again.
/// </para>
/// </remarks>
public sealed class SignInElicitationTests
{
    private static readonly string[] ProtocolVersions = ["2025-11-25", "2026-07-28"];

    [TestCaseSource(nameof(ProtocolVersions))]
    public async Task AClientWithUrlModeIsSentTheSignInLinkAndTheCallCompletes(string protocolVersion)
    {
        using var signIn = new SignInContext();
        var clientBrowser = FakeBrowser.GrantingCode("client-code", Token);
        var client = new SignInClient(protocolVersion, urlMode: true, answer: "accept", clientBrowser);

        await using var server = await InMemoryServer.StartAsync(signIn.CreateApiClient, clientOptions: client.Options);

        var result = await server.CallAsync("getPullRequest", PullRequest42);

        Assert.That(result.IsError, Is.Not.True, Text(result));

        var elicitation = Expect.Single(client.Elicitations);

        Assert.That(elicitation.Mode, Is.EqualTo("url"));
        Assert.That(elicitation.Url, Does.StartWith("https://bitbucket.org/site/oauth2/authorize?"));
        Assert.That(AuthTestSupport.QueryValue(elicitation.Url!, "client_id"), Is.EqualTo(AuthTestSupport.ConsumerKey));
        Assert.That(AuthTestSupport.QueryValue(elicitation.Url!, "redirect_uri"), Is.EqualTo(signIn.RedirectUri));
        Assert.That(elicitation.ElicitationId, Is.Not.Null.And.Not.Empty);
        Assert.That(elicitation.Message, Does.Contain("Bitbucket"));

        // One prompt, not two: the client's browser is the only one that opened.
        Assert.That(signIn.ServerBrowser.OpenedUrl, Is.Null);
        Assert.That(clientBrowser.OpenedUrl, Is.EqualTo(elicitation.Url));

        // The code the client's browser brought back is the one exchanged, and the token it bought
        // is the one the call went to Bitbucket with.
        var exchange = Expect.Single(signIn.TokenEndpoint.Requests);

        Assert.That(AuthTestSupport.ParseForm(exchange.Body)["code"], Is.EqualTo("client-code"));
        Assert.That(Expect.Single(signIn.Api.Requests).Headers["Authorization"], Is.EqualTo("Bearer access-signed-in"));

        // And the client was told the out-of-band step is over, so it can put its prompt away.
        Assert.That(await client.Completion.WaitAsync(TimeSpan.FromSeconds(30), Token), Is.EqualTo(elicitation.ElicitationId));

        await clientBrowser.Callback;
    }

    /// <summary>
    /// A client that can show forms but not links — every client before URL mode — is never sent
    /// an elicitation it cannot render: the server opens the browser itself, as it always has.
    /// </summary>
    [TestCaseSource(nameof(ProtocolVersions))]
    public async Task AClientWithoutUrlModeGetsTheBrowserAsBefore(string protocolVersion)
    {
        using var signIn = new SignInContext();
        var client = new SignInClient(protocolVersion, urlMode: false, answer: "accept", browser: null);

        await using var server = await InMemoryServer.StartAsync(signIn.CreateApiClient, clientOptions: client.Options);

        var result = await server.CallAsync("getPullRequest", PullRequest42);

        Assert.That(result.IsError, Is.Not.True, Text(result));
        Assert.That(client.Elicitations, Is.Empty);

        Assert.That(signIn.ServerBrowser.OpenedUrl, Does.StartWith("https://bitbucket.org/site/oauth2/authorize?"));
        Assert.That(AuthTestSupport.ParseForm(Expect.Single(signIn.TokenEndpoint.Requests).Body)["code"], Is.EqualTo("browser-code"));
        Assert.That(Expect.Single(signIn.Api.Requests).Headers["Authorization"], Is.EqualTo("Bearer access-signed-in"));

        await signIn.ServerBrowser.Callback;
    }

    /// <summary>
    /// The user turned the link down. The call fails at once — not after the sign-in timeout — with
    /// an error that says so and what else there is, and nothing reaches Bitbucket.
    /// </summary>
    [TestCaseSource(nameof(ProtocolVersions))]
    public async Task AUserWhoDeclinesTheLinkGetsAClearToolError(string protocolVersion)
    {
        using var signIn = new SignInContext();
        var client = new SignInClient(protocolVersion, urlMode: true, answer: "decline", browser: null);

        await using var server = await InMemoryServer.StartAsync(signIn.CreateApiClient, clientOptions: client.Options);

        var result = await server.CallAsync("getPullRequest", PullRequest42);

        Assert.That(result.IsError, Is.True);

        var text = Text(result);

        Assert.That(text, Does.Contain("The Bitbucket sign-in was declined"));
        Assert.That(text, Does.Contain("bitbucket-mcp login"));
        Assert.That(text, Does.Not.Contain("Open this URL"));

        Assert.That(Expect.Single(client.Elicitations).Mode, Is.EqualTo("url"));
        Assert.That(signIn.ServerBrowser.OpenedUrl, Is.Null);
        Assert.That(signIn.TokenEndpoint.Requests, Is.Empty);
        Assert.That(signIn.Api.Requests, Is.Empty);
    }

    /// <summary>
    /// A wait run as an MCP task (D28) that needs the sign-in. The link cannot ride on the call's
    /// result, which was the task, so it becomes the task's input request: <c>tasks/get</c> answers
    /// <c>input_required</c> with the URL elicitation, the client answers it with
    /// <c>tasks/update</c> — what Claude Code does — and the task completes once the browser lands on
    /// the listener.
    /// </summary>
    [Test]
    public async Task AWaitRunAsATaskSendsTheSignInLinkAsTheTasksInputRequest()
    {
        using var signIn = new SignInContext(PipelineFixtures.Pipeline, PipelineFixtures.StepPage);
        var clientBrowser = FakeBrowser.GrantingCode("client-code", Token);
        var client = new SignInClient("2026-07-28", urlMode: true, answer: "accept", clientBrowser);

        await using var server = await InMemoryServer.StartAsync(signIn.CreateApiClient, clientOptions: client.Options);

        var answer = await server.Client.CallToolAsTaskAsync(
            new CallToolRequestParams
            {
                Name = "waitForPipeline",
                Arguments = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["workspace"] = InMemoryServer.Json("\"acme\""),
                    ["repository"] = InMemoryServer.Json("\"widgets\""),
                    ["pipeline"] = InMemoryServer.Json("\"8173\""),
                },
            },
            Token);

        var taskId = Expect.NotNull(answer.TaskCreated).TaskId;

        var waiting = Expect.NotNull(await PollAsync<InputRequiredTaskResult>(server.Client, taskId));
        var request = Expect.Single(waiting.InputRequests!.Values);

        Assert.That(request.Method, Is.EqualTo(RequestMethods.ElicitationCreate));
        Assert.That(request.ElicitationParams?.Mode, Is.EqualTo("url"));
        Assert.That(request.ElicitationParams?.Url, Does.StartWith("https://bitbucket.org/site/oauth2/authorize?"));

        var responses = await server.Client.ResolveInputRequestsAsync(waiting.InputRequests, Token);
        var update = new UpdateTaskRequestParams { TaskId = taskId };
        update.InputResponses = responses;
        _ = await server.Client.UpdateTaskAsync(update, Token);

        var completed = Expect.NotNull(await PollAsync<CompletedTaskResult>(server.Client, taskId));

        Assert.That(completed.Result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), Is.False, completed.Result.GetRawText());
        Assert.That(completed.Result.GetProperty("structuredContent").GetProperty("state").GetString(), Is.EqualTo("FAILED"));

        // The link went to the client, whose browser opened it; the server opened none of its own.
        Assert.That(Expect.Single(client.Elicitations).Url, Is.EqualTo(request.ElicitationParams?.Url));
        Assert.That(clientBrowser.OpenedUrl, Is.EqualTo(request.ElicitationParams?.Url));
        Assert.That(signIn.ServerBrowser.OpenedUrl, Is.Null);
        Assert.That(AuthTestSupport.ParseForm(Expect.Single(signIn.TokenEndpoint.Requests).Body)["code"], Is.EqualTo("client-code"));
        Assert.That(signIn.Api.Requests[0].Headers["Authorization"], Is.EqualTo("Bearer access-signed-in"));

        await clientBrowser.Callback;
    }

    /// <summary>Polls a task until it reads as <typeparamref name="T"/>, or fails the test if it ends otherwise.</summary>
    private static async Task<T?> PollAsync<T>(McpClient client, string taskId)
        where T : GetTaskResult
    {
        for (var poll = 0; poll < 1_000; poll++)
        {
            var state = await client.GetTaskAsync(taskId, Token);

            if (state is T wanted)
            {
                return wanted;
            }

            Assert.That(state, Is.TypeOf<WorkingTaskResult>(), $"The task read as {state.GetType().Name} while waiting for {typeof(T).Name}.");
            await Task.Delay(10, Token);
        }

        Assert.Fail($"Task {taskId} never read as {typeof(T).Name}.");
        return null;
    }

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    private static readonly (string Name, string Json)[] PullRequest42 =
    [
        ("workspace", "\"acme\""),
        ("repository", "\"widgets\""),
        ("pullRequestId", "42"),
    ];

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    /// <summary>
    /// The server side: an OAuth consumer with no token cached yet, a token endpoint that grants
    /// one, a Bitbucket API that answers the call, and the browser the server would open itself.
    /// </summary>
    private sealed class SignInContext : IDisposable
    {
        private readonly TempTokenDirectory _temp = new();
        private readonly List<IDisposable> _owned = [];

        /// <param name="apiResponses">
        /// What Bitbucket answers once the call is signed in, in order; one pull request when none are
        /// given.
        /// </param>
        internal SignInContext(params string[] apiResponses)
        {
            // A short bound, so that a flow that never completes fails the test in seconds rather
            // than sitting out the three-minute default.
            Options = AuthTestSupport.OAuthOptions(_temp.TokenFilePath, authTimeoutSeconds: 30) with
            {
                OAuthCallbackPort = AuthTestSupport.FreeScratchPort(),
            };

            TokenEndpoint.EnqueueJson(AuthTestSupport.TokenResponseJson("access-signed-in"));
            foreach (var response in apiResponses is [] ? [ToolFixtures.PullRequestDetail] : apiResponses)
            {
                Api.EnqueueJson(response);
            }
        }

        internal BitbucketMcpOptions Options { get; }

        internal string RedirectUri => InteractiveAuthenticator.BuildRedirectUri(Options);

        internal StubHttpMessageHandler TokenEndpoint { get; } = new();

        internal StubHttpMessageHandler Api { get; } = new();

        internal FakeBrowser ServerBrowser { get; } = FakeBrowser.GrantingCode("browser-code", Token);

        /// <summary>The API client the server's tools are given, signing in through the real flow.</summary>
        internal BitbucketApiClient CreateApiClient()
        {
            var tokenClient = new OAuthTokenClient(
                Options,
                AuthTestSupport.Loggers,
                TokenEndpoint,
                AuthTestSupport.TokenEndpoint,
                new TestTimeProvider { ExpireTimersImmediately = true });

            var provider = new OAuthCredentialProvider(
                Options,
                new TokenStore(Options, AuthTestSupport.Loggers),
                tokenClient,
                new InteractiveAuthenticator(Options, AuthTestSupport.Loggers, ServerBrowser.Open),
                TimeProvider.System,
                AuthTestSupport.Loggers);

            _owned.Add(tokenClient);
            _owned.Add(provider);

            return ToolTestHost.CreateClient(Api, provider);
        }

        public void Dispose()
        {
            foreach (var owned in _owned)
            {
                owned.Dispose();
            }

            TokenEndpoint.Dispose();
            Api.Dispose();
            _temp.Dispose();
        }
    }

    /// <summary>
    /// The client side: what it declares, and what its user does with an elicitation — answers it,
    /// and on acceptance opens the link in <c>browser</c>, as a client does once the user consents.
    /// </summary>
    private sealed class SignInClient
    {
        private readonly ConcurrentQueue<ElicitRequestParams> _elicitations = new();
        private readonly TaskCompletionSource<string?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <param name="protocolVersion">The revision the client insists on.</param>
        /// <param name="urlMode">
        /// Whether it declares URL mode beside form mode — what Claude Code declares — or form mode
        /// alone, as every client before URL mode does.
        /// </param>
        /// <param name="answer">The user's answer: <c>accept</c>, <c>decline</c> or <c>cancel</c>.</param>
        /// <param name="browser">Opened at the elicited URL on acceptance.</param>
        internal SignInClient(string protocolVersion, bool urlMode, string answer, FakeBrowser? browser)
        {
            Options = new McpClientOptions
            {
                ProtocolVersion = protocolVersion,
                Capabilities = new ClientCapabilities
                {
                    Elicitation = new ElicitationCapability
                    {
                        Form = new FormElicitationCapability(),
                        Url = urlMode ? new UrlElicitationCapability() : null,
                    },
                },
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = (request, _) =>
                    {
                        ArgumentNullException.ThrowIfNull(request);
                        _elicitations.Enqueue(request);

                        if (answer == "accept" && request.Url is { } url)
                        {
                            browser?.Follow(url);
                        }

                        return ValueTask.FromResult(new ElicitResult { Action = answer });
                    },
                    NotificationHandlers =
                    [
                        new(NotificationMethods.ElicitationCompleteNotification, (notification, _) =>
                        {
                            _completion.TrySetResult(notification.Params?["elicitationId"]?.GetValue<string>());
                            return ValueTask.CompletedTask;
                        }),
                    ],
                },
            };
        }

        internal McpClientOptions Options { get; }

        internal IReadOnlyList<ElicitRequestParams> Elicitations => [.. _elicitations];

        /// <summary>The elicitation id of the first <c>notifications/elicitation/complete</c>.</summary>
        internal Task<string?> Completion => _completion.Task;
    }
}
