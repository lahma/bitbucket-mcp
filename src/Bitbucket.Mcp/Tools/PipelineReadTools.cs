using System.ComponentModel;
using System.Globalization;

using Bitbucket.Mcp.Configuration;
using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Http.Models;
using Bitbucket.Mcp.Pipelines;
using Bitbucket.Mcp.Tools.Models;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bitbucket.Mcp.Tools;

/// <summary>
/// Read-only tools for answering "what is CI doing?" and "why did the build fail?".
/// </summary>
/// <remarks>
/// <para>
/// The same shape as <see cref="PullRequestReadTools"/> in every respect: static methods, the
/// client and options bound from DI as plain leading parameters (D8), sealed rather than static so
/// it can be a type argument to <c>WithTools&lt;T&gt;</c>, and every body inside
/// <see cref="ToolErrors.ExecuteAsync"/>.
/// </para>
/// <para>
/// <b>The surface is read-only on purpose</b> (D20). Running or stopping a pipeline needs a write
/// scope on top of the read one and spends the workspace's build minutes; the problem these tools
/// exist for is diagnosis, and a re-run tool without polling only invites a model into a loop.
/// </para>
/// <para>
/// <c>listCodeInsights</c> lives here although it is not a Pipelines endpoint. It answers the same
/// question — why is the build red — from the commit side, and it needs no scope the pull-request
/// tools do not already hold, which makes it the fallback when the pipeline scope is missing. A
/// class of its own for one tool would buy nothing.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class PipelineReadTools
{
    /// <summary>What a 404 for one run says to do next.</summary>
    private const string RunIfMissing = "listPipelines lists the repository's runs with their numbers.";

    /// <summary>
    /// How many failing tests getPipeline names. Each costs up to about 1,300 characters with its
    /// message and stack trace, so twenty keep the result well inside a client's inline limit (D27).
    /// </summary>
    internal const int FailedTestsNamed = 20;

    private PipelineReadTools()
    {
    }

    [McpServerTool(
        Name = "listPipelines",
        Title = "List pipelines",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists a repository's pipeline runs, newest first — the answer to \"is CI green?\". Each entry carries " +
        "the flattened state (SUCCESSFUL, FAILED, ERROR, STOPPED, EXPIRED, PENDING, RUNNING, PAUSED or " +
        "HALTED), the branch and commit it ran on, how long it took, and both of the identifiers that address " +
        "it later: uuid and buildNumber. To find a pull request's builds, pass its source branch as " +
        "targetBranch, or its sourceCommit as commit. An empty list never means that the build failed: no run " +
        "matches the filters or, with none set, the repository has never run a pipeline. Results are " +
        "paginated: pass the returned nextCursor back as cursor for the next page.")]
    public static async Task<PipelineListResult> ListPipelinesAsync(
        BitbucketApiClient client,
        BitbucketMcpOptions options,
        [Description(ParameterDescriptions.Repository)]
        string repository,
        [Description(ParameterDescriptions.Workspace)]
        string? workspace = null,
        [Description("Only runs for this branch, without any refs/heads/ prefix. A pull request's sourceBranch is what finds its builds.")]
        string? targetBranch = null,
        [Description("Only runs for this commit hash. More precise than targetBranch when a branch has moved on.")]
        string? commit = null,
        [Description("Only runs in this state, spelled the way results spell it: SUCCESSFUL, FAILED, ERROR, STOPPED, EXPIRED, PENDING, RUNNING, PAUSED or HALTED. Omit for every run.")]
        string? status = null,
        [Description("Runs per page, clamped to 1-50. Omit for Bitbucket's default.")]
        int? pageSize = null,
        [Description(ParameterDescriptions.Cursor)]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var slug = ToolDefaults.RequireRepository(repository);
        var resolvedWorkspace = ToolDefaults.ResolveWorkspace(workspace, options);
        var resolvedStatus = ToolDefaults.ResolvePipelineStatus(status);
        var branch = ToolDefaults.ResolveBranchFilter(targetBranch, nameof(targetBranch));
        var resolvedCommit = ToolDefaults.ResolveCommit(commit, nameof(commit));

        var context = new ToolCallContext(
            "listPipelines", resolvedWorkspace, slug, Scope: ToolScope.Pipeline, Resource: "this repository's pipelines");

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var page = await client.ListPipelinesAsync(
                    resolvedWorkspace,
                    slug,
                    branch,
                    resolvedCommit,
                    resolvedStatus,
                    ToolDefaults.ClampPageSize(pageSize),
                    cursor,
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.Pipelines(page, resolvedWorkspace, slug);
        }).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getPipeline",
        Title = "Get pipeline",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads one pipeline run together with its steps — which step failed, and usually why. Start here after " +
        "listPipelines, and read each step's errorMessage BEFORE fetching any log: \"the step timed out\" or " +
        "\"the image could not be pulled\" is frequently the whole answer. The result reports failedStepUuid, " +
        "which is exactly what getPipelineStepLog wants as stepUuid, and commitHash, which listCodeInsights " +
        "takes as commit. Pass includeTestReport=true to learn from the failed step's test report whether its " +
        "tests failed, and which, before reading its log. Accepts either identifier as pipeline: a build " +
        "number like \"42\" or a braced uuid.")]
    public static async Task<PipelineDetail> GetPipelineAsync(
        BitbucketApiClient client,
        BitbucketMcpOptions options,
        [Description(ParameterDescriptions.Repository)]
        string repository,
        [Description("The run to read: a build number as it appears in the pipeline's URL, or a pipeline uuid in braced form. Both come from listPipelines.")]
        string pipeline,
        [Description(ParameterDescriptions.Workspace)]
        string? workspace = null,
        [Description("Also read the failed step's test report — Bitbucket's account of the JUnit-style XML the step left behind — and return how many tests passed, failed, errored and were skipped, and the first 20 that failed or errored, by name, with each one's message and stack trace. Costs one more request when a step failed, and a second when some of its tests did. Omit to read the run and its steps alone.")]
        bool? includeTestReport = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var slug = ToolDefaults.RequireRepository(repository);
        var resolvedWorkspace = ToolDefaults.ResolveWorkspace(workspace, options);
        var id = ToolDefaults.RequirePipelineId(pipeline);

        var context = new ToolCallContext(
            "getPipeline",
            resolvedWorkspace,
            slug,
            Scope: ToolScope.Pipeline,
            Resource: $"pipeline {id}",
            IfMissing: RunIfMissing);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            // Two requests, always. A pipeline on its own cannot answer the question the tool is
            // for — the steps are where a failure actually lives.
            var dto = await client.GetPipelineAsync(resolvedWorkspace, slug, id, cancellationToken)
                .ConfigureAwait(false);

            var steps = await client.ListPipelineStepsAsync(
                    resolvedWorkspace, slug, id, ToolDefaults.MaxPageSize, cursor: null, cancellationToken)
                .ConfigureAwait(false);

            var detail = ResultMapper.Pipeline(dto, steps.Items, steps.NextCursor is not null, resolvedWorkspace, slug);

            if (includeTestReport != true || detail.FailedStepUuid is not { } failedStep)
            {
                return detail;
            }

            // The report is addressed by the run's uuid rather than by what the caller passed, which
            // may be a build number: the uuid is the form these endpoints were verified with.
            var run = dto.Uuid ?? id;

            PipelineTestReportDto? report;

            try
            {
                report = await client.GetPipelineStepTestReportAsync(resolvedWorkspace, slug, run, failedStep, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (FollowUpFailure.IsUnreadableExtra(ex, cancellationToken))
            {
                // The run and its steps are the answer; the report is an extra the caller asked for,
                // and failing to read it must not take the answer with it (D32).
                return ResultMapper.WithUnreadableTestReport(detail, FollowUpFailure.Describe(ex));
            }

            if (report is null || ResultMapper.FailingTests(report) == 0)
            {
                return ResultMapper.WithTestReport(detail, report);
            }

            try
            {
                var failedCases = await client.ListPipelineStepFailedTestCasesAsync(
                        resolvedWorkspace, slug, run, failedStep, FailedTestsNamed, cancellationToken)
                    .ConfigureAwait(false);

                return ResultMapper.WithTestReport(detail, report, failedCases);
            }
            catch (Exception ex) when (FollowUpFailure.IsUnreadableExtra(ex, cancellationToken))
            {
                // The counts are in hand, and stay (D32).
                return ResultMapper.WithTestReport(detail, report, failedCasesUnreadable: FollowUpFailure.Describe(ex));
            }
        }).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "waitForPipeline",
        Title = "Wait for pipeline",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Waits for one pipeline run to finish, then returns it as getPipeline does: the failing step, and " +
        "usually why. Call it once instead of polling listPipelines or getPipeline. A client that supports MCP " +
        "tasks gets a task it polls itself, for up to an hour; any other client gets an answer within 25 " +
        "seconds, and a hint to call again while the run is still going. Pass pipeline for a run you know, or " +
        "commit right after a push: the wait picks up that commit's newest run once Bitbucket has created " +
        "it. A run paused at a manual step ends the wait, since only a person can start that step.")]
    public static async Task<PipelineDetail> WaitForPipelineAsync(
        BitbucketApiClient client,
        BitbucketMcpOptions options,
        [Description(ParameterDescriptions.Repository)]
        string repository,
        [Description(ParameterDescriptions.Workspace)]
        string? workspace = null,
        [Description("The run to wait for: a build number, or a pipeline uuid in braced form, as getPipeline takes. Pass this or commit, not both.")]
        string? pipeline = null,
        [Description("A commit hash whose newest run to wait for — after a push, the commit just pushed, whose run may not exist yet. Pass this or pipeline, not both.")]
        string? commit = null,
        RequestContext<CallToolRequestParams>? request = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var slug = ToolDefaults.RequireRepository(repository);
        var resolvedWorkspace = ToolDefaults.ResolveWorkspace(workspace, options);
        var (id, sha) = RequireOneRun(pipeline, commit);

        // D28: as a task the client polls, so the wait can outlast any build; answered synchronously
        // it has to fit inside the tool-call timeouts clients apply.
        var asTask = TaskExecution.RunsAsTask(request);
        var budget = asTask ? TaskExecution.PipelineTaskBudget : TaskExecution.SynchronousBudget;

        var context = new ToolCallContext(
            "waitForPipeline",
            resolvedWorkspace,
            slug,
            Scope: ToolScope.Pipeline,
            Resource: id is not null ? $"pipeline {id}" : $"the pipelines of commit {sha}",
            IfMissing: id is not null ? RunIfMissing : null);

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var outcome = await client.WaitForPipelineAsync(
                    resolvedWorkspace,
                    slug,
                    id,
                    sha,
                    ResultMapper.IsSettled,
                    PollSchedule.Backoff(budget),
                    progress is null ? null : wait => progress.Report(WaitProgress(wait, sha)),
                    cancellationToken)
                .ConfigureAwait(false);

            if (outcome is not { Pipeline: { } run, PipelineId: { } followed })
            {
                throw new McpException(NoRunAppeared(sha, budget, asTask));
            }

            var steps = await client.ListPipelineStepsAsync(
                    resolvedWorkspace, slug, followed, ToolDefaults.MaxPageSize, cursor: null, cancellationToken)
                .ConfigureAwait(false);

            var moreSteps = steps.NextCursor is not null;
            var detail = ResultMapper.Pipeline(run, steps.Items, moreSteps, resolvedWorkspace, slug);

            if (outcome.Settled)
            {
                return detail;
            }

            // A step that already failed is worth reading while the rest runs on, so its advice stays.
            var waiting = StillWaiting(detail, followed, budget, asTask);

            return detail with
            {
                Hint = detail.FailedStepUuid is not null
                    ? waiting + " " + detail.Hint
                    : waiting + ResultMapper.StepOverflow(moreSteps),
            };
        }).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "getPipelineStepLog",
        Title = "Get pipeline step log",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Reads one step's build log. By default it returns the END of the log, which is where a failing step " +
        "reports why — a pipeline step runs under set -e, so the last thing printed is the thing that broke. " +
        "Pass pattern to search the whole log for a literal substring instead (case-insensitive, not a regular " +
        "expression), with contextLines around each hit; supplying pattern selects search mode on its own, so " +
        "mode never has to be set. Use mode=\"head\" only for a step that died before producing output of its " +
        "own, such as an image that would not pull. The response is always truncated to maxLines and a " +
        "character budget, with the cut marked inside the text and reported by truncated — never present a " +
        "truncated log as the whole log. " +
        "Ask getPipeline for the failing step's errorMessage first; it often makes this call unnecessary.")]
    public static async Task<PipelineStepLogResult> GetPipelineStepLogAsync(
        BitbucketApiClient client,
        BitbucketMcpOptions options,
        [Description(ParameterDescriptions.Repository)]
        string repository,
        [Description("The run the step belongs to: a build number, or a pipeline uuid in braced form.")]
        string pipeline,
        [Description("The step's uuid in braced form, from getPipeline — failedStepUuid is usually the one wanted.")]
        string stepUuid,
        [Description(ParameterDescriptions.Workspace)]
        string? workspace = null,
        [Description("\"tail\" (default) for the end of the log, \"head\" for the start, or \"search\" to keep only matching lines. Omit it: supplying pattern already selects search.")]
        string? mode = null,
        [Description("Literal text to search for, case-insensitive — not a regular expression. Supplying this selects search mode.")]
        string? pattern = null,
        [Description("Lines to keep on either side of each search hit. Only meaningful with pattern. Omit for 3.")]
        int? contextLines = null,
        [Description("Cap on the log lines returned, clamped to 1-5000. Omit for the server default (BITBUCKET_MCP_MAX_LOG_LINES, 200).")]
        int? maxLines = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        var slug = ToolDefaults.RequireRepository(repository);
        var resolvedWorkspace = ToolDefaults.ResolveWorkspace(workspace, options);
        var id = ToolDefaults.RequirePipelineId(pipeline);
        var step = ToolDefaults.RequireStepUuid(stepUuid);
        var resolved = ResolveLogMode(mode, pattern);

        var lines = ToolDefaults.ClampLogLines(maxLines, options.MaxLogLines);

        var context = new ToolCallContext(
            "getPipelineStepLog",
            resolvedWorkspace,
            slug,
            Scope: ToolScope.Pipeline,
            Resource: $"the log of step {step} of pipeline {id}",
            IfMissing: "A step that has not started, or has printed nothing yet, has no log: getPipeline gives each step's state and its uuid.");

        return await ToolErrors.ExecuteAsync(context, async () =>
        {
            var excerpt = await client.GetPipelineStepLogAsync(
                    resolvedWorkspace,
                    slug,
                    id,
                    step,
                    resolved,
                    pattern?.Trim(),
                    ToolDefaults.ClampContextLines(contextLines),
                    lines,
                    options.MaxLogChars,
                    // Enough bytes to make the line cap the binding constraint rather than the byte
                    // one, without letting a huge maxLines turn into an unbounded buffer.
                    Math.Min((long) lines * 512, options.MaxLogBytes),
                    cancellationToken)
                .ConfigureAwait(false);

            return ResultMapper.StepLog(excerpt);
        }).ConfigureAwait(false);
    }

    [McpServerTool(
        Name = "listCodeInsights",
        Title = "List code insights",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description(
        "Lists the Code Insights reports on a commit and the file-and-line findings behind the failing ones — " +
        "what a linter, scanner, coverage or test tool published about that revision. This is the one build " +
        "signal that points at a place in the code rather than at a log, so it is often faster than reading " +
        "one: a failing analyzer names the file, the line and the message directly. Pass a pull request's " +
        "sourceCommit, or a pipeline's commitHash. With no reportId it returns every report plus the " +
        "annotations of the FAILED ones, up to maxAnnotations; pass reportId to page through one report's " +
        "annotations in full. An empty result means no tool published anything for that commit.")]
    public static async Task<CodeInsightsResult> ListCodeInsightsAsync(
        BitbucketApiClient client,
        BitbucketMcpOptions options,
        [Description(ParameterDescriptions.Repository)]
        string repository,
        [Description("The commit hash to read reports for — a pull request's sourceCommit, or a pipeline's commitHash.")]
        string commit,
        [Description(ParameterDescriptions.Workspace)]
        string? workspace = null,
        [Description("Read one report's annotations in full, paginated. The reportId comes from a previous call's reports list. Omit to see every report with the failing ones expanded.")]
        string? reportId = null,
        [Description("Cap on annotations pulled in across the failing reports, clamped to 1-100. Only meaningful without reportId. Omit for 20.")]
        int? maxAnnotations = null,
        [Description("Annotations per page, clamped to 1-50. Only meaningful with reportId. Omit for Bitbucket's default.")]
        int? pageSize = null,
        [Description(ParameterDescriptions.Cursor + " Pass the same reportId with it.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var slug = ToolDefaults.RequireRepository(repository);
        var resolvedWorkspace = ToolDefaults.ResolveWorkspace(workspace, options);
        var sha = ToolDefaults.RequireCommit(commit);
        var report = string.IsNullOrWhiteSpace(reportId) ? null : reportId.Trim();

        if (cursor is not null && report is null)
        {
            throw new McpException(
                "cursor is only meaningful together with reportId: it pages through one report's annotations. "
                + "Call listCodeInsights with just the commit to see the reports, then pass one report's "
                + "reportId back with the cursor.");
        }

        // The commit scope is the repository one, which every credential that can read a pull
        // request already holds — so this must not send anyone looking for a pipeline scope.
        var context = new ToolCallContext(
            "listCodeInsights", resolvedWorkspace, slug, Resource: $"the code insights on commit {sha}");

        return await ToolErrors.ExecuteAsync(context, async () =>
            report is null
                ? await AllReportsAsync(
                        client, resolvedWorkspace, slug, sha, ToolDefaults.ClampAnnotations(maxAnnotations), cancellationToken)
                    .ConfigureAwait(false)
                : await OneReportAsync(
                        client, resolvedWorkspace, slug, sha, report, ToolDefaults.ClampPageSize(pageSize), cursor, cancellationToken)
                    .ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    /// <summary>Every report on the commit, with the failing ones expanded into annotations.</summary>
    /// <remarks>
    /// Only <c>FAILED</c> reports are expanded. A passing coverage report has annotations too, and
    /// fetching them would spend the budget on findings nobody is looking for.
    /// </remarks>
    private static async Task<CodeInsightsResult> AllReportsAsync(
        BitbucketApiClient client,
        string workspace,
        string repositorySlug,
        string commit,
        int maxAnnotations,
        CancellationToken cancellationToken)
    {
        var page = await client
            .ListCodeInsightsReportsAsync(workspace, repositorySlug, commit, ToolDefaults.MaxPageSize, null, cancellationToken)
            .ConfigureAwait(false);

        var reports = new List<CodeInsightReport>(page.Items.Count);
        var annotations = new List<CodeInsightAnnotation>();
        var unreadable = new List<string>();
        var truncated = false;

        foreach (var dto in page.Items)
        {
            var id = dto.Uuid ?? dto.ExternalId;
            var expand = string.Equals(dto.Result, "FAILED", StringComparison.OrdinalIgnoreCase) && id is not null;

            if (!expand)
            {
                reports.Add(ResultMapper.Report(dto, annotationsShown: null));
                continue;
            }

            if (annotations.Count >= maxAnnotations)
            {
                truncated = true;
                reports.Add(ResultMapper.Report(dto, annotationsShown: 0));
                continue;
            }

            Page<CodeInsightsAnnotationDto> found;

            try
            {
                found = await client
                    .ListCodeInsightsAnnotationsAsync(
                        workspace, repositorySlug, commit, id!, ToolDefaults.MaxPageSize, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (FollowUpFailure.IsUnreadableExtra(ex, cancellationToken))
            {
                // Reports come from third parties, and one whose annotations cannot be read must not
                // take the others with it (D32): it is listed unexpanded, and the hint says how to
                // try it again on its own.
                unreadable.Add($"'{dto.Title}' (reportId=\"{id}\", {FollowUpFailure.Describe(ex)})");
                reports.Add(ResultMapper.Report(dto, annotationsShown: null));
                continue;
            }

            var room = maxAnnotations - annotations.Count;
            var taken = Math.Min(room, found.Items.Count);

            for (var i = 0; i < taken; i++)
            {
                annotations.Add(ResultMapper.Annotation(found.Items[i], dto.Title));
            }

            truncated |= taken < found.Items.Count || found.NextCursor is not null;
            reports.Add(ResultMapper.Report(dto, taken));
        }

        return new CodeInsightsResult
        {
            Reports = reports,
            Annotations = annotations,
            Truncated = truncated,
            Hint = Hint(reports.Count, annotations.Count, truncated, unreadable),
        };
    }

    /// <summary>One report's annotations, paginated.</summary>
    private static async Task<CodeInsightsResult> OneReportAsync(
        BitbucketApiClient client,
        string workspace,
        string repositorySlug,
        string commit,
        string reportId,
        int? pageSize,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var page = await client
            .ListCodeInsightsAnnotationsAsync(
                workspace, repositorySlug, commit, reportId, pageSize, cursor, cancellationToken)
            .ConfigureAwait(false);

        var annotations = new List<CodeInsightAnnotation>(page.Items.Count);

        foreach (var item in page.Items)
        {
            annotations.Add(ResultMapper.Annotation(item, reportTitle: null));
        }

        return new CodeInsightsResult
        {
            Annotations = annotations,
            NextCursor = page.NextCursor,
        };
    }

    private static string? Hint(int reports, int annotations, bool truncated, List<string> unreadable)
    {
        if (reports == 0)
        {
            return "No tool published a report for this commit. The build's own log is the remaining source: "
                + "listPipelines with commit set, then getPipeline and getPipelineStepLog.";
        }

        var unread = unreadable.Count > 0
            ? "The annotations of " + string.Join(", ", unreadable) + " could not be read; pass that reportId "
              + "to try it again on its own."
            : null;

        if (truncated)
        {
            const string More = "More findings exist than were returned. Raise maxAnnotations, or pass one report's "
                + "reportId to page through it in full.";

            return unread is null ? More : More + " " + unread;
        }

        if (unread is not null)
        {
            return unread;
        }

        return annotations == 0
            ? "No report failed, so no findings were pulled in. Pass a reportId to read a passing report's "
              + "annotations anyway."
            : null;
    }

    /// <summary>Validates that a wait names exactly one run: by its identifier, or by its commit.</summary>
    private static (string? Pipeline, string? Commit) RequireOneRun(string? pipeline, string? commit)
    {
        var hasPipeline = !string.IsNullOrWhiteSpace(pipeline);
        var hasCommit = !string.IsNullOrWhiteSpace(commit);

        if (hasPipeline && hasCommit)
        {
            throw new McpException(
                "Pass pipeline or commit, not both: pipeline names one run, and commit waits for that commit's "
                + "newest run. Drop commit to wait for the run you named, or drop pipeline to wait for the "
                + "commit's newest run.");
        }

        if (!hasPipeline && !hasCommit)
        {
            throw new McpException(
                "waitForPipeline needs pipeline or commit: a build number or uuid from listPipelines, or the hash "
                + "of the commit whose run to wait for — after a push, the commit just pushed.");
        }

        return hasPipeline
            ? (ToolDefaults.RequirePipelineId(pipeline!), null)
            : (null, ToolDefaults.ResolveCommit(commit, nameof(commit)));
    }

    /// <summary>One look at a run that has not settled, as an MCP progress notification.</summary>
    private static ProgressNotificationValue WaitProgress(PipelineWait wait, string? commit) => new()
    {
        Progress = wait.Attempt,
        Total = wait.Attempts,
        Message = wait.Pipeline is { } run
            ? $"Pipeline {Shown(run.BuildNumber, run.Uuid)} is {ResultMapper.FlattenState(run.State?.Name, run.State?.Result?.Name, run.State?.Stage?.Name)}."
            : $"No run has appeared yet for commit {commit}.",
    };

    /// <summary>What a caller does about a run that was still going when the wait ran out.</summary>
    private static string StillWaiting(PipelineDetail detail, string followed, TimeSpan budget, bool asTask)
    {
        var limit = asTask ? string.Empty : ", the longest a call without MCP tasks waits";

        return $"Still {detail.State} after waiting {Describe(budget)}{limit}: call waitForPipeline again with "
            + $"pipeline=\"{Shown(detail.BuildNumber, detail.Uuid ?? followed)}\" to keep waiting.";
    }

    /// <summary>Why a commit's wait ended without a run to report.</summary>
    private static string NoRunAppeared(string? commit, TimeSpan budget, bool asTask)
    {
        const string Causes =
            "no definition in bitbucket-pipelines.yml matches the commit's branch, or Pipelines is not enabled for "
            + "this repository. listPipelines shows the runs that do exist.";

        var opening = $"No pipeline run has appeared for commit {commit} after waiting {Describe(budget)}.";

        return asTask
            ? $"{opening} Either {Causes}"
            : $"{opening} Bitbucket can take a few seconds to start one after a push: call waitForPipeline again "
              + $"to keep waiting. If none ever appears, {Causes}";
    }

    /// <summary>The identifier to quote back: the build number when there is one, as a human would.</summary>
    private static string? Shown(int? buildNumber, string? uuid) =>
        buildNumber?.ToString(CultureInfo.InvariantCulture) ?? uuid;

    /// <summary>A budget in the unit a reader thinks of it in.</summary>
    private static string Describe(TimeSpan budget) => budget < TimeSpan.FromMinutes(2)
        ? string.Create(CultureInfo.InvariantCulture, $"{budget.TotalSeconds:0} seconds")
        : string.Create(CultureInfo.InvariantCulture, $"{budget.TotalMinutes:0} minutes");

    /// <summary>
    /// Resolves <c>mode</c> against <c>pattern</c>.
    /// </summary>
    /// <remarks>
    /// Supplying <c>pattern</c> <em>is</em> the request to search, the same way supplying
    /// <c>paths</c> is the request for a diff in <c>getPullRequestDiff</c>. Naming a contradictory
    /// mode alongside it is refused rather than silently ignored — the caller believes one of the
    /// two things they asked for, and guessing which is how a search quietly becomes a tail.
    /// </remarks>
    private static LogReadMode ResolveLogMode(string? mode, string? pattern)
    {
        var resolved = ToolDefaults.ResolveLogMode(mode);
        var hasPattern = !string.IsNullOrWhiteSpace(pattern);

        if (hasPattern && resolved is not null && resolved != ToolDefaults.LogModeSearch)
        {
            throw new McpException(
                $"mode=\"{resolved}\" contradicts pattern, which searches the whole log. Drop mode to search "
                + "(pattern selects it on its own), or drop pattern to read the "
                + (resolved == ToolDefaults.LogModeHead ? "start" : "end") + " of the log.");
        }

        if (!hasPattern && resolved == ToolDefaults.LogModeSearch)
        {
            throw new McpException(
                "mode=\"search\" needs pattern: the literal text to look for. Supply pattern, or drop mode to "
                + "read the end of the log, which is where a failing step reports why.");
        }

        return resolved switch
        {
            ToolDefaults.LogModeHead => LogReadMode.Head,
            ToolDefaults.LogModeSearch => LogReadMode.Search,
            _ => hasPattern ? LogReadMode.Search : LogReadMode.Tail,
        };
    }
}
