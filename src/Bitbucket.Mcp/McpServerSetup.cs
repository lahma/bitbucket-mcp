using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Configuration;
using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tools;
using Bitbucket.Mcp.Tools.Models;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bitbucket.Mcp;

/// <summary>
/// Builds and runs the stdio MCP server.
/// </summary>
/// <remarks>
/// Nothing in this file — or anything it starts — may write to stdout: stdout is the JSON-RPC
/// channel and a stray write corrupts the protocol stream. Logging goes to stderr.
/// </remarks>
internal static class McpServerSetup
{
    /// <summary>
    /// Logs one warning for each value the configuration could not use, each naming the variable,
    /// the value it ignored and the default used instead. The options are read before any logger
    /// exists, so this is the first moment they can be reported.
    /// </summary>
    internal static void ReportRejectedValues(ILogger logger, BitbucketMcpOptions options)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);

        foreach (var rejected in options.RejectedValues)
        {
            logger.LogWarning("{RejectedValue}", rejected.Message);
        }
    }

    /// <summary>
    /// Runs the server until stdin closes or the process is asked to shut down, then returns the
    /// process exit code.
    /// </summary>
    internal static async Task<int> RunStdioAsync()
    {
        using var shutdown = new CancellationTokenSource();

        // Cooperative shutdown: cancel the server loop rather than letting the runtime tear the
        // process down mid-write (D3 - there is no generic host to own lifetime for us).
        using var sigInt = RegisterShutdownSignal(PosixSignal.SIGINT, shutdown);
        using var sigTerm = RegisterShutdownSignal(PosixSignal.SIGTERM, shutdown);

        // Environment variables only (D3). This is the one and only read; everything downstream
        // takes the resulting options object.
        var options = BitbucketMcpOptions.FromEnvironment();

        // D3: a bare ServiceCollection, not Host.CreateApplicationBuilder - no configuration
        // providers, metrics or lifetime machinery in the cold-start path.
        var services = new ServiceCollection();

        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(options.LogLevel);
            logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        });

        // Every registration below is an explicit factory rather than AddSingleton<T>(): the
        // constructors are internal (which the container's reflection-based selection does not
        // see), and writing the graph out by hand keeps it reflection-free for AOT and readable as
        // the wiring diagram it is.
        //
        // None of these run at startup. They are all constructed on the first tool call, and
        // constructing them still touches neither disk nor network - authentication happens inside
        // GetAuthenticationHeaderAsync, where a failure can be reported to the caller.
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new TokenStore(
            sp.GetRequiredService<BitbucketMcpOptions>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new OAuthTokenClient(
            sp.GetRequiredService<BitbucketMcpOptions>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<TimeProvider>()));

        // The browser flow: loopback listener plus browser launcher. Constructing it binds no
        // socket and launches nothing - that happens inside AuthorizeAsync, which only the refresh
        // state machine calls, and only after every non-interactive option has been exhausted.
        services.AddSingleton<IInteractiveAuthenticator>(sp => new InteractiveAuthenticator(
            sp.GetRequiredService<BitbucketMcpOptions>(),
            sp.GetRequiredService<ILoggerFactory>()));

        services.AddSingleton(CredentialProviderFactory.Create);
        services.AddSingleton(sp => new BitbucketApiClient(
            sp.GetRequiredService<ICredentialProvider>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<TimeProvider>()));

        var jsonOptions = CreateToolSerializerOptions();

        services
            .AddMcpServer(serverOptions =>
            {
                serverOptions.ServerInfo = new Implementation
                {
                    Name = ServerVersion.Name,
                    Version = ServerVersion.Value,
                };

                // Sent to the client at initialize: the conventions no single tool description can
                // carry (slugs, diffstat-first, opaque cursors, reviewer UUIDs).
                serverOptions.ServerInstructions = ServerInstructions.Text;
            })
            .WithStdioServerTransport()
            .WithBitbucketTools(jsonOptions, options, TaskExecution.CreateStore());

        await using var provider = services.BuildServiceProvider();

        // The error funnel's only dependency. Resolved here rather than passed into every tool
        // method, so that no tool signature carries a parameter the schema then has to exclude.
        ToolErrors.UseLoggerFactory(provider.GetRequiredService<ILoggerFactory>());

        ReportRejectedValues(provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpServerSetup)), options);

        // The SDK registers McpServer as a singleton; running it directly is the SDK's own AOT
        // test-app shape (D3).
        var server = provider.GetRequiredService<McpServer>();

        try
        {
            await server.RunAsync(shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            // Signalled shutdown is a normal exit.
        }

        return Cli.CliDispatcher.ExitSuccess;
    }

    /// <summary>
    /// Registers the tool surface, the two filters in front of it, the Tasks extension (D28) and,
    /// unless <paramref name="options"/> turns it off, the shipped skill: what every transport serves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One <c>WithTools&lt;T&gt;(jsonOptions)</c> per tool class — never <c>WithToolsFromAssembly</c>
    /// (IL2026). These also populate the tool collection, which is what makes the server advertise
    /// the <c>tools</c> capability and answer <c>tools/list</c>. Factored out of
    /// <see cref="RunStdioAsync"/> so that a test can serve exactly this over an in-memory transport,
    /// with a task store that answers polls sooner.
    /// </para>
    /// <para>
    /// A call the guard refuses is never made a task. The guard is an ordinary call-tool filter, and
    /// for a task those run in the background after the task is created, so a misspelled argument
    /// would reach the caller only at its first poll of <c>tasks/get</c>. The SDK's way to run a
    /// filter before task creation is experimental (MCPEXP002); the execution-mode selector is not.
    /// </para>
    /// </remarks>
    internal static IMcpServerBuilder WithBitbucketTools(
        this IMcpServerBuilder builder,
        JsonSerializerOptions jsonOptions,
        BitbucketMcpOptions options,
        IMcpTaskStore taskStore)
    {
        builder
            .WithTools<PullRequestReadTools>(jsonOptions)
            .WithTools<PullRequestWriteTools>(jsonOptions)
            .WithTools<PipelineReadTools>(jsonOptions)
            .WithRequestFilters(static filters =>
            {
                filters.AddCallToolFilter(RefuseUnknownArguments);
                filters.AddCallToolFilter(ExposeTheCallsClient);
            })
            .WithTasks(taskStore, static tasks => tasks.ExecutionModeSelector = static request =>
                Refusal(request) is null ? TaskExecution.SelectMode(request) : McpTaskExecutionMode.Synchronous);

        // D26: the skill is served only when nothing else installs it. Off, the server declares
        // neither the Skills extension nor the resources capability.
        return options.ServeSkills ? builder.WithServedSkill() : builder;
    }

    /// <summary>
    /// Runs each call with its request-scoped server visible to the code below the tool, so that a
    /// sign-in the call starts can show its link in the call's own client (D29,
    /// <see cref="ClientUrlElicitor"/>).
    /// </summary>
    private static McpRequestHandler<CallToolRequestParams, CallToolResult> ExposeTheCallsClient(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (context, cancellationToken) =>
            ClientUrlElicitor.RunInToolCallAsync(context.Server, () => next(context, cancellationToken));

    /// <summary>
    /// Answers a call that names an argument its tool does not take with a tool error saying which,
    /// instead of letting the SDK drop it (see <see cref="ToolArguments"/>). A tool error rather than
    /// a protocol error, because it is the model that has to correct the call.
    /// </summary>
    private static McpRequestHandler<CallToolRequestParams, CallToolResult> RefuseUnknownArguments(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (context, cancellationToken) =>
        {
            if (Refusal(context) is { } refusal)
            {
                return ValueTask.FromResult(new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = refusal }],
                });
            }

            return next(context, cancellationToken);
        };

    /// <summary>Why the guard refuses a call, or <see langword="null"/> when it lets it through.</summary>
    private static string? Refusal(RequestContext<CallToolRequestParams> context) =>
        context.Params is { } call &&
        context.Server.ServerOptions.ToolCollection is { } toolCollection &&
        toolCollection.TryGetPrimitive(call.Name, out var tool)
            ? ToolArguments.Refuse(tool.ProtocolTool, call.Arguments?.Keys)
            : null;

    /// <summary>
    /// Builds the tool-facing serializer options that every <c>WithTools&lt;T&gt;</c> registration —
    /// and therefore every generated tool schema — is created with.
    /// </summary>
    /// <remarks>
    /// Ours goes FIRST in the chain (D6) so that JIT and AOT resolve identically; the SDK resolver
    /// stays second for MCP protocol types, which our context returns null for. The chain is cleared
    /// first because copying the SDK's options copies its chain too, and a duplicate entry ahead of
    /// ours would decide the tie.
    /// <para>
    /// Factored out of <see cref="RunStdioAsync"/> so the schema tests can generate schemas with the
    /// exact options the server ships, rather than a hand-rolled copy that could drift out of step.
    /// </para>
    /// <para>
    /// These options also write the text block of a structured result, the copy of its JSON that
    /// Codex, Cursor, Gemini CLI, VS Code and most other clients hand the model; Claude Code hands it
    /// <c>structuredContent</c> instead, so this changes nothing in Claude Code's context. The
    /// default encoder spells every <c>+</c>, <c>&lt;</c>, <c>&gt;</c>, <c>'</c> and <c>"</c> — most
    /// of a diff — and every non-ASCII character as a six-character escape, which made this server's
    /// results 7–16% larger than relaxed escaping does (D27). Relaxed escaping is safe here because
    /// the text is never embedded in HTML or a script, which is what the escaped
    /// <c>&lt; &gt; ' + &amp;</c> defend against, and escaping non-ASCII buys nothing either: the
    /// text travels as a JSON-RPC string, which the SDK's protocol serializer escapes again with its
    /// own encoder on the way to the wire. Quotes, backslashes and control
    /// characters are still escaped, so the text stays valid JSON.
    /// </para>
    /// </remarks>
    internal static JsonSerializerOptions CreateToolSerializerOptions()
    {
        var jsonOptions = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        jsonOptions.TypeInfoResolverChain.Clear();
        jsonOptions.TypeInfoResolverChain.Add(BitbucketToolJsonContext.Default);
        jsonOptions.TypeInfoResolverChain.Add(McpJsonUtilities.DefaultOptions.TypeInfoResolver!);
        jsonOptions.MakeReadOnly();

        return jsonOptions;
    }

    private static PosixSignalRegistration? RegisterShutdownSignal(PosixSignal signal, CancellationTokenSource shutdown)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, context =>
            {
                // Suppress the default action (immediate termination) and unwind the server loop.
                context.Cancel = true;

                try
                {
                    shutdown.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already shutting down.
                }
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }
}