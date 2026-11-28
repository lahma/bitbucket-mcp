using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Http;
using Bitbucket.Mcp.Tools;

using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

using static Bitbucket.Mcp.Tests.Tools.InMemoryServer;

namespace Bitbucket.Mcp.Tests.Tools;

/// <summary>
/// D28 through the protocol: the two tools that wait run as MCP tasks for a client that declares
/// the extension, and answer within a bounded time for every other client.
/// </summary>
/// <remarks>
/// <para>
/// Every test drives a real <see cref="McpClient"/> against the server's own registration, on
/// 2026-07-28 unless it says otherwise — the revision on which a call declares the extension in
/// its <c>_meta</c>. Which budget a wait used is read off the Bitbucket client's
/// <see cref="ManualTimeProvider"/>: its timers fire at once and record the delay asked for, so a
/// wait as long as an hour costs the test nothing.
/// </para>
/// <para>
/// <c>CallToolAsTaskAsync</c> declares the extension on the one call it makes, and a plain
/// <c>CallToolAsync</c> from a client whose options declare nothing declares nothing — the two
/// clients the server has to tell apart.
/// </para>
/// </remarks>
public sealed class TaskToolTests
{
    [Test]
    public async Task ServerDiscoverDeclaresTheTasksExtension()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler);

        Assert.That(server.Client.NegotiatedProtocolVersion, Is.EqualTo("2026-07-28"));
        Assert.That(server.Client.ServerCapabilities.Extensions, Does.ContainKey(TasksProtocol.ExtensionId));
    }

    /// <summary>
    /// The call Claude Code makes: it comes back as a task at once, within the limits Claude Code
    /// puts on a task id, and the client polls it from there.
    /// </summary>
    [Test]
    public async Task ATaskCapableClientGetsATaskFromWaitForPipeline()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline, PipelineFixtures.Pipeline);
        await using var server = await StartAsync(handler, new ManualTimeProvider());

        var answer = await server.Client.CallToolAsTaskAsync(
            WaitForPipeline(pipeline: "8173"),
            TestContext.CurrentContext.CancellationToken);

        Assert.That(answer.IsTask, Is.True);

        var task = Expect.NotNull(answer.TaskCreated);
        Assert.That(task.TaskId, Has.Length.InRange(1, 128));
        Assert.That(task.TaskId.All(character => character is > ' ' and <= '~'), Is.True, task.TaskId);
        Assert.That(task.TimeToLive, Is.EqualTo(TaskExecution.TimeToLive));

        var finished = await FinishAsync(server.Client, task.TaskId);
        Assert.That(finished.GetProperty("structuredContent").GetProperty("state").GetString(), Is.EqualTo("FAILED"));
    }

    /// <summary>
    /// The whole round trip, ending in the same result getPipeline gives — and after a wait the
    /// synchronous budget would have cut short, which is the point of running it as a task.
    /// </summary>
    [Test]
    public async Task CallToolWithPollingEndsWithThePipelineDetail()
    {
        using var handler = PipelineFixtures.RunInStates(
            PipelineFixtures.RunningPipeline,
            PipelineFixtures.RunningPipeline,
            PipelineFixtures.RunningPipeline,
            PipelineFixtures.RunningPipeline,
            PipelineFixtures.RunningPipeline,
            PipelineFixtures.Pipeline);
        var clock = new ManualTimeProvider();
        await using var server = await StartAsync(handler, clock);

        var result = await server.Client.CallToolWithPollingAsync(
            WaitForPipeline(pipeline: "8173"),
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.IsError, Is.Not.True);

        var detail = Expect.NotNull(result.StructuredContent);
        Assert.That(detail.GetProperty("state").GetString(), Is.EqualTo("FAILED"));
        Assert.That(detail.GetProperty("completed").GetBoolean(), Is.True);
        Assert.That(detail.GetProperty("failedStepUuid").GetString(), Is.EqualTo("{951411fa-aa47-472c-80ce-4f4f4899d1b3}"));
        Assert.That(detail.GetProperty("steps").GetArrayLength(), Is.EqualTo(2));

        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.PipelineTaskBudget)[..5]));
        Assert.That(Sum(clock.Delays), Is.GreaterThan(TaskExecution.SynchronousBudget));
    }

    /// <summary>
    /// A client that never mentions tasks still gets an answer, inside the time a tool call can
    /// safely take: the run as it stands, and a hint that it is still going.
    /// </summary>
    [Test]
    public async Task AClientWithoutTasksGetsTheBoundedSynchronousResult()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline);
        var clock = new ManualTimeProvider();
        await using var server = await StartAsync(handler, clock);

        var result = await server.Client.CallToolAsync(
            "waitForPipeline",
            WaitForPipeline(pipeline: "8173").Arguments!.ToDictionary(pair => pair.Key, pair => (object?) pair.Value),
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.IsError, Is.Not.True);

        var detail = Expect.NotNull(result.StructuredContent);
        Assert.That(detail.GetProperty("state").GetString(), Is.EqualTo("RUNNING"));
        Assert.That(detail.GetProperty("completed").GetBoolean(), Is.False);
        Assert.That(detail.GetProperty("hint").GetString(), Does.Contain("call waitForPipeline again"));

        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.SynchronousBudget)));
    }

    /// <summary>
    /// The legacy handshake has no per-request extensions, so asking for a task there is the same as
    /// not asking: the call is answered synchronously and the tool still works.
    /// </summary>
    [Test]
    public async Task ALegacyClientIsAnsweredSynchronouslyEvenWhenItAsksForATask()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline);
        var clock = new ManualTimeProvider();
        await using var server = await StartAsync(handler, clock, new McpClientOptions { ProtocolVersion = "2025-11-25" });

        var answer = await server.Client.CallToolAsTaskAsync(
            WaitForPipeline(pipeline: "8173"),
            TestContext.CurrentContext.CancellationToken);

        Assert.That(answer.IsTask, Is.False);
        Assert.That(Expect.NotNull(answer.Result).IsError, Is.Not.True);
        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.SynchronousBudget)));
    }

    /// <summary>A quick read never becomes a task, even for a client that would accept one.</summary>
    [Test]
    public async Task ATaskCapableClientCallingAQuickToolGetsAnOrdinaryResult()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(ToolFixtures.PullRequestDetail);
        await using var server = await StartAsync(handler);

        var answer = await server.Client.CallToolAsTaskAsync(
            new CallToolRequestParams
            {
                Name = "getPullRequest",
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["repository"] = Json("\"widgets\""),
                    ["pullRequestId"] = Json("42"),
                    ["workspace"] = Json("\"acme\""),
                },
            },
            TestContext.CurrentContext.CancellationToken);

        Assert.That(answer.IsTask, Is.False);
        Assert.That(Expect.NotNull(answer.Result).IsError, Is.Not.True);
        Assert.That(handler.Requests, Has.Exactly(1).Items);
    }

    /// <summary>
    /// A misspelled argument is refused before a task exists: the model learns it in the answer to
    /// its call, not five seconds later from the first poll.
    /// </summary>
    [Test]
    public async Task AnUnknownArgumentIsRefusedBeforeATaskIsCreated()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler);

        var answer = await server.Client.CallToolAsTaskAsync(
            new CallToolRequestParams
            {
                Name = "waitForPipeline",
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["repository"] = Json("\"widgets\""),
                    ["workspace"] = Json("\"acme\""),
                    ["Pipeline"] = Json("\"8173\""),
                },
            },
            TestContext.CurrentContext.CancellationToken);

        Assert.That(answer.IsTask, Is.False);

        var result = Expect.NotNull(answer.Result);
        Assert.That(result.IsError, Is.True);
        Assert.That(Expect.Single(result.Content.OfType<TextContentBlock>()).Text, Does.Contain("'Pipeline' (did you mean 'pipeline'?)"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// An argument the SDK cannot bind fails inside the task, after it was created. The task ends
    /// with an error at once rather than staying working until its time-to-live runs out — the SDK
    /// swallows only a protocol exception there, and a binding failure is not one. The text is the
    /// SDK's own, the same a synchronous call gets.
    /// </summary>
    [TestCase("pipeline", "42")]
    [TestCase("repository", "true")]
    public async Task AnArgumentOfTheWrongTypeEndsTheTaskWithAnError(string name, string json)
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, new ManualTimeProvider());

        var call = WaitForPipeline(pipeline: "8173");
        call.Arguments![name] = Json(json);

        var answer = await server.Client.CallToolAsTaskAsync(call, TestContext.CurrentContext.CancellationToken);
        var result = answer.IsTask ? await FinishAsync(server.Client, Expect.NotNull(answer.TaskCreated).TaskId) : default;

        Assert.That(answer.IsTask, Is.True);
        Assert.That(result.GetProperty("isError").GetBoolean(), Is.True);
        Assert.That(result.GetProperty("content")[0].GetProperty("text").GetString(), Does.Contain("waitForPipeline"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// tasks/cancel arrives at the tool as cancellation: the wait stops where it is, and the task
    /// reads as cancelled rather than as finished or failed.
    /// </summary>
    [Test]
    public async Task CancellingTheTaskStopsTheWait()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline);
        await using var server = await StartAsync(handler, new StalledTimeProvider(), TaskCapableClient());

        var answer = await server.Client.CallToolAsTaskAsync(
            WaitForPipeline(pipeline: "8173"),
            TestContext.CurrentContext.CancellationToken);
        var taskId = Expect.NotNull(answer.TaskCreated).TaskId;

        // The first look at the run happens straight away; the wait after it never ends by itself.
        await EventuallyAsync(() => handler.Requests.Count == 1);

        _ = await server.Client.CancelTaskAsync(taskId, TestContext.CurrentContext.CancellationToken);

        var state = await server.Client.GetTaskAsync(taskId, TestContext.CurrentContext.CancellationToken);
        Assert.That(state, Is.TypeOf<CancelledTaskResult>());
        Assert.That(handler.Requests, Has.Exactly(1).Items);
    }

    /// <summary>
    /// A merge queue holds a pull request for as long as its builds take. As a task the merge is
    /// followed past the synchronous 25 seconds until it lands, instead of coming back QUEUED.
    /// </summary>
    [Test]
    public async Task MergePullRequestAsATaskFollowsAQueuedMergeUntilItLands()
    {
        var stillQueued = BitbucketApiClient.MergeTaskPollDelays.Length + 2;
        using var handler = QueuedMerge(stillQueued, landsAfterwards: true);
        var clock = new ManualTimeProvider();
        await using var server = await StartAsync(handler, clock);

        var result = await server.Client.CallToolWithPollingAsync(
            MergePullRequest(),
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.IsError, Is.Not.True);

        var merge = Expect.NotNull(result.StructuredContent);
        Assert.That(merge.GetProperty("state").GetString(), Is.EqualTo("MERGED"));
        Assert.That(merge.GetProperty("mergeCommitHash").GetString(), Is.EqualTo("abc123def456"));

        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.MergeTaskBudget)[..(stillQueued + 1)]));
    }

    /// <summary>Without the extension, a queued merge comes back QUEUED after the same schedule as before D28.</summary>
    [Test]
    public async Task MergePullRequestWithoutTasksKeepsItsTwentyFiveSecondWait()
    {
        using var handler = QueuedMerge(BitbucketApiClient.MergeTaskPollDelays.Length, landsAfterwards: false);
        var clock = new ManualTimeProvider();
        await using var server = await StartAsync(handler, clock);

        var result = await server.Client.CallToolAsync(
            "mergePullRequest",
            MergePullRequest().Arguments!.ToDictionary(pair => pair.Key, pair => (object?) pair.Value),
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.IsError, Is.Not.True);
        Assert.That(Expect.NotNull(result.StructuredContent).GetProperty("state").GetString(), Is.EqualTo("QUEUED"));
        Assert.That(clock.Delays, Is.EqualTo(BitbucketApiClient.MergeTaskPollDelays));
    }

    /// <summary>
    /// Serves the tools over <see cref="InMemoryServer"/>, with the Bitbucket client on
    /// <paramref name="clock"/> — the clock every wait sleeps on.
    /// </summary>
    private static Task<InMemoryServer> StartAsync(
        StubHttpMessageHandler handler,
        TimeProvider? clock = null,
        McpClientOptions? clientOptions = null) =>
        InMemoryServer.StartAsync(() => ToolTestHost.CreateClient(handler, timeProvider: clock), clientOptions: clientOptions);

    /// <summary>Client options that declare the Tasks extension on every request, as Claude Code does.</summary>
    private static McpClientOptions TaskCapableClient() => new()
    {
        Capabilities = new()
        {
            Extensions = new Dictionary<string, object> { [TasksProtocol.ExtensionId] = new JsonObject() },
        },
    };

    private static CallToolRequestParams WaitForPipeline(string? pipeline = null, string? commit = null)
    {
        var arguments = new Dictionary<string, JsonElement>
        {
            ["repository"] = Json("\"widgets\""),
            ["workspace"] = Json("\"acme\""),
        };

        if (pipeline is not null)
        {
            arguments["pipeline"] = Json($"\"{pipeline}\"");
        }

        if (commit is not null)
        {
            arguments["commit"] = Json($"\"{commit}\"");
        }

        return new CallToolRequestParams { Name = "waitForPipeline", Arguments = arguments };
    }

    private static CallToolRequestParams MergePullRequest() => new()
    {
        Name = "mergePullRequest",
        Arguments = new Dictionary<string, JsonElement>
        {
            ["repository"] = Json("\"widgets\""),
            ["pullRequestId"] = Json("42"),
            ["workspace"] = Json("\"acme\""),
        },
    };

    /// <summary>
    /// A 202 for pull request 42, then <paramref name="queuedLooks"/> looks at its task that find it
    /// still in the merge queue, then — when <paramref name="landsAfterwards"/> — the merged pull
    /// request.
    /// </summary>
    private static StubHttpMessageHandler QueuedMerge(int queuedLooks, bool landsAfterwards)
    {
        var handler = new StubHttpMessageHandler();

        handler.Enqueue(_ =>
        {
            var response = StubHttpMessageHandler.CreateResponse(HttpStatusCode.Accepted, """{"task_status":"PENDING"}""");
            response.Headers.Location = new Uri("https://api.bitbucket.org/2.0/repositories/acme/widgets/pullrequests/42/merge/task-status/task-1");
            return response;
        });

        for (var look = 0; look < queuedLooks; look++)
        {
            handler.EnqueueJson("""{"task_status":"PENDING","queued_pullrequest":{"type":"queued_pullrequest"}}""");
        }

        if (landsAfterwards)
        {
            handler.EnqueueJson($$"""{"task_status":"SUCCESS","merge_result":{{ToolFixtures.MergedPullRequest}}}""");
        }

        return handler;
    }

    /// <summary>Polls a task until it is no longer working, and returns the tool result it completed with.</summary>
    private static async Task<JsonElement> FinishAsync(McpClient client, string taskId)
    {
        for (var poll = 0; poll < 500; poll++)
        {
            var state = await client.GetTaskAsync(taskId, TestContext.CurrentContext.CancellationToken);

            if (state is CompletedTaskResult completed)
            {
                return completed.Result;
            }

            Assert.That(state, Is.TypeOf<WorkingTaskResult>(), "The task ended without completing.");
            await Task.Delay(10, TestContext.CurrentContext.CancellationToken);
        }

        throw new AssertionException($"Task {taskId} was still working after 500 polls.");
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500 && !condition(); attempt++)
        {
            await Task.Delay(10, TestContext.CurrentContext.CancellationToken);
        }

        Assert.That(condition(), Is.True, "The condition never held.");
    }

    private static TimeSpan Sum(IEnumerable<TimeSpan> delays) =>
        delays.Aggregate(TimeSpan.Zero, static (total, delay) => total + delay);
}
