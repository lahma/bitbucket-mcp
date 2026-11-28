using Bitbucket.Mcp.Tools;

using ModelContextProtocol.Extensions.Tasks;

namespace Bitbucket.Mcp.Tests.Tools;

/// <summary>
/// Which tool calls may become MCP tasks, and how long a task is kept (D28).
/// </summary>
public sealed class TaskExecutionTests
{
    private static readonly string[] WaitingTools = ["mergePullRequest", "waitForPipeline"];

    /// <summary>
    /// Only the two tools that wait may run as tasks. A quick call made a task would cost the client
    /// a poll interval before it saw an answer it could have had at once.
    /// </summary>
    [Test]
    public void OnlyTheToolsThatWaitMayRunAsTasks()
    {
        foreach (var tool in ToolTestHost.Tools)
        {
            var name = tool.ProtocolTool.Name;
            var expected = WaitingTools.Contains(name) ? McpTaskExecutionMode.Optional : McpTaskExecutionMode.Synchronous;

            Assert.That(TaskExecution.ModeFor(name), Is.EqualTo(expected), name);
        }

        Assert.That(TaskExecution.ModeFor(null), Is.EqualTo(McpTaskExecutionMode.Synchronous));
        Assert.That(TaskExecution.ModeFor("noSuchTool"), Is.EqualTo(McpTaskExecutionMode.Synchronous));
    }

    /// <summary>
    /// Claude Code expects a finished result to stay readable for an hour, and clamps the poll
    /// interval to 250-30,000 ms. The store the server runs with has to satisfy both.
    /// </summary>
    [Test]
    public void TheTaskStoreKeepsAResultForAnHourAfterTheLongestWait()
    {
        var store = (InMemoryMcpTaskStore) TaskExecution.CreateStore();

        Assert.That(store.DefaultTimeToLive, Is.EqualTo(TaskExecution.TimeToLive));
        Assert.That(TaskExecution.TimeToLive, Is.GreaterThanOrEqualTo(TaskExecution.PipelineTaskBudget + TimeSpan.FromHours(1)));
        Assert.That(TaskExecution.PipelineTaskBudget, Is.GreaterThanOrEqualTo(TaskExecution.MergeTaskBudget));
        Assert.That(store.DefaultPollIntervalMs, Is.EqualTo(5_000));
        Assert.That(store.DefaultPollIntervalMs, Is.InRange(250, 30_000));
    }

    /// <summary>The synchronous budget is the one mergePullRequest has always had: 25 seconds.</summary>
    [Test]
    public void TheSynchronousBudgetIsTheMergeWaitThatAlreadyShipped()
    {
        var merge = Bitbucket.Mcp.Http.BitbucketApiClient.MergeTaskPollDelays
            .Aggregate(TimeSpan.Zero, static (total, delay) => total + delay);

        Assert.That(TaskExecution.SynchronousBudget, Is.EqualTo(merge));
    }
}
