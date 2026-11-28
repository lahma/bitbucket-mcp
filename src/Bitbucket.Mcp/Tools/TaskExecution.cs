using System.Text.Json.Nodes;

using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bitbucket.Mcp.Tools;

/// <summary>
/// D28: which tool calls may run as MCP tasks, how long a wait may last in each mode, and how a
/// tool tells which mode it is in.
/// </summary>
/// <remarks>
/// <para>
/// A task (the <c>io.modelcontextprotocol/tasks</c> extension) answers a call at once with a task
/// id, runs the tool in the background, and lets the client poll <c>tasks/get</c> for the result —
/// the client polls, so the model spends no turns waiting. Only the two tools that wait are
/// <see cref="McpTaskExecutionMode.Optional"/>; a quick call made a task would make its caller wait
/// a poll interval for an answer it could have had at once.
/// </para>
/// <para>
/// Optional rather than Required: a client without the extension — or on the legacy handshake,
/// which has no per-request extensions at all — still calls the same tools and gets an answer,
/// bounded by <see cref="SynchronousBudget"/>. Every tool is listed for every client.
/// </para>
/// </remarks>
internal static class TaskExecution
{
    /// <summary>
    /// How long a call answered synchronously may wait: the 25 seconds mergePullRequest has always
    /// waited, short enough to stay inside the tool-call timeouts clients apply.
    /// </summary>
    internal static readonly TimeSpan SynchronousBudget = TimeSpan.FromSeconds(25);

    /// <summary>How long waitForPipeline follows a run as a task: longer than nearly any build.</summary>
    internal static readonly TimeSpan PipelineTaskBudget = TimeSpan.FromMinutes(60);

    /// <summary>
    /// How long mergePullRequest follows a queued merge as a task. A merge queue merges once its own
    /// builds pass, so this is a build's length plus the queue ahead of it.
    /// </summary>
    internal static readonly TimeSpan MergeTaskBudget = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a task stays readable from its creation: the longest wait, the hour Claude Code
    /// expects a finished result to be kept, and half an hour for the request time a budget does
    /// not count.
    /// </summary>
    internal static readonly TimeSpan TimeToLive = PipelineTaskBudget + TimeSpan.FromHours(1) + TimeSpan.FromMinutes(30);

    /// <summary>
    /// How often a client is asked to poll <c>tasks/get</c>. A poll is answered from memory and costs
    /// no Bitbucket request, but nothing changes faster than the wait itself looks.
    /// </summary>
    internal const long PollIntervalMs = 5_000;

    private const string WaitForPipeline = "waitForPipeline";
    private const string MergePullRequest = "mergePullRequest";

    /// <summary>The first revision on which a call can declare the extension.</summary>
    private const string FirstTaskProtocolVersion = "2026-07-28";

    /// <summary>
    /// The store tasks live in. In memory is enough for a stdio server: its process is the session,
    /// and a task cannot outlive the client that polls it.
    /// </summary>
    internal static IMcpTaskStore CreateStore() => new InMemoryMcpTaskStore
    {
        DefaultTimeToLive = TimeToLive,
        DefaultPollIntervalMs = PollIntervalMs,
    };

    /// <summary>The server's <see cref="McpTasksOptions.ExecutionModeSelector"/>.</summary>
    internal static McpTaskExecutionMode SelectMode(RequestContext<CallToolRequestParams> request) =>
        ModeFor(request?.Params?.Name);

    /// <summary>Whether a call of the named tool may become a task.</summary>
    internal static McpTaskExecutionMode ModeFor(string? toolName) =>
        toolName is WaitForPipeline or MergePullRequest
            ? McpTaskExecutionMode.Optional
            : McpTaskExecutionMode.Synchronous;

    /// <summary>
    /// Whether this call runs as a task, and so whether the tool may wait for its task budget rather
    /// than <see cref="SynchronousBudget"/>. <see langword="false"/> for a call made directly.
    /// </summary>
    /// <remarks>
    /// The SDK gives a tool no signal of its own: its Tasks filter runs the rest of the call in the
    /// background on a copy of the request context. It makes a task exactly when the tool's mode is
    /// not Synchronous, the request is on 2026-07-28 or later, and the request declares the
    /// extension — in the capabilities the server derived from its <c>_meta</c>, or in the raw
    /// <c>_meta</c>. These are the same three checks on the same JSON-RPC request, which the copy
    /// shares (ModelContextProtocol.Extensions.Tasks 2.4.0 keeps its own private). TaskToolTests
    /// drives both answers through the SDK, so a change in its rule fails there.
    /// </remarks>
    internal static bool RunsAsTask(RequestContext<CallToolRequestParams>? request)
    {
        if (request is null || ModeFor(request.Params?.Name) == McpTaskExecutionMode.Synchronous)
        {
            return false;
        }

        var message = request.JsonRpcRequest;

        if (message.Context?.ProtocolVersion is not { } version ||
            string.CompareOrdinal(version, FirstTaskProtocolVersion) < 0)
        {
            return false;
        }

        return message.Context.ClientCapabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true
            || (message.Params?["_meta"]?[MetaKeys.ClientCapabilities]?["extensions"] is JsonObject extensions
                && extensions.ContainsKey(TasksProtocol.ExtensionId));
    }
}
