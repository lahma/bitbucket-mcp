using System.Globalization;

using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Http.Models;
using Bitbucket.Mcp.Pipelines;
using Bitbucket.Mcp.Tools.Models;

namespace Bitbucket.Mcp.Tools;

/// <summary>
/// The pipeline half of the wire-to-result mapping.
/// </summary>
/// <remarks>
/// Split from <c>ResultMapper.cs</c> only for size — the pull-request half is already about 430
/// lines. The conventions are identical.
/// </remarks>
internal static partial class ResultMapper
{
    /// <summary>The state names that mean the run is over.</summary>
    private static readonly string[] TerminalStates =
        ["SUCCESSFUL", "FAILED", "ERROR", "STOPPED", "EXPIRED", "NOT_RUN"];

    /// <summary>Maps one page of pipeline runs.</summary>
    internal static PipelineListResult Pipelines(Page<PipelineDto> page, string workspace, string repositorySlug)
    {
        ArgumentNullException.ThrowIfNull(page);

        var pipelines = new List<PipelineSummary>(page.Items.Count);

        foreach (var item in page.Items)
        {
            pipelines.Add(PipelineSummary(item, workspace, repositorySlug));
        }

        return new PipelineListResult
        {
            Pipelines = pipelines,
            NextCursor = page.NextCursor,
            TotalSize = page.TotalSize,
        };
    }

    /// <summary>Maps one run summary.</summary>
    private static PipelineSummary PipelineSummary(PipelineDto dto, string workspace, string repositorySlug)
    {
        var state = FlattenState(dto.State?.Name, dto.State?.Result?.Name, dto.State?.Stage?.Name);

        return new PipelineSummary
        {
            Uuid = dto.Uuid,
            BuildNumber = dto.BuildNumber,
            State = state,
            Completed = IsTerminal(state),
            RefName = dto.Target?.RefName,
            RefType = dto.Target?.RefType,
            CommitHash = dto.Target?.Commit?.Hash,
            SelectorType = dto.Target?.Selector?.Type,
            SelectorPattern = dto.Target?.Selector?.Pattern,
            Trigger = dto.Trigger?.Name,
            Creator = User(dto.Creator),
            CreatedOn = dto.CreatedOn,
            CompletedOn = dto.CompletedOn,
            DurationSeconds = dto.DurationInSeconds,
            Url = PipelineUrl(workspace, repositorySlug, dto.BuildNumber),
        };
    }

    /// <summary>Maps one run with its steps, and works out which step to look at next.</summary>
    internal static PipelineDetail Pipeline(
        PipelineDto dto,
        IReadOnlyList<PipelineStepDto> steps,
        bool moreSteps,
        string workspace,
        string repositorySlug)
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(steps);

        var state = FlattenState(dto.State?.Name, dto.State?.Result?.Name, dto.State?.Stage?.Name);

        var mapped = new List<PipelineStepSummary>(steps.Count);

        foreach (var step in steps)
        {
            mapped.Add(Step(step));
        }

        var failed = mapped.Find(step => step.State is "FAILED" or "ERROR");

        return new PipelineDetail
        {
            Uuid = dto.Uuid,
            BuildNumber = dto.BuildNumber,
            State = state,
            Completed = IsTerminal(state),
            RefName = dto.Target?.RefName,
            RefType = dto.Target?.RefType,
            CommitHash = dto.Target?.Commit?.Hash,
            SelectorType = dto.Target?.Selector?.Type,
            SelectorPattern = dto.Target?.Selector?.Pattern,
            Trigger = dto.Trigger?.Name,
            Creator = User(dto.Creator),
            CreatedOn = dto.CreatedOn,
            CompletedOn = dto.CompletedOn,
            DurationSeconds = dto.DurationInSeconds,
            Url = PipelineUrl(workspace, repositorySlug, dto.BuildNumber),
            Steps = mapped,
            FailedStepUuid = failed?.Uuid,
            Hint = Next(failed, state, dto.Target?.Commit?.Hash, moreSteps),
        };
    }

    /// <summary>The most of a failure's message a result keeps.</summary>
    internal const int FailedTestMessageLength = 500;

    /// <summary>The most of the start of a failure's stack trace a result keeps.</summary>
    internal const int FailedTestStackTraceHead = 600;

    /// <summary>
    /// The most of the end of a failure's stack trace a result keeps: where a framework that prints
    /// the source around the failure, as pytest does, names the file and the line.
    /// </summary>
    internal const int FailedTestStackTraceTail = 200;

    /// <summary>Where a hint sends a reader for failing tests the report does not name.</summary>
    private const string FailingTestLogSearch =
        "getPipelineStepLog and a pattern for the test framework's failure line, such as \"FAIL\", "
        + "\"FAILED\" or \"Tests run:\"";

    /// <summary>How many of a report's tests failed or errored: the ones the case list names.</summary>
    internal static int FailingTests(PipelineTestReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        return report.FailedTestCases.GetValueOrDefault() + report.ErrorTestCases.GetValueOrDefault();
    }

    /// <summary>
    /// Adds the failed step's test report to a run: its counts, its failing tests by name, and a
    /// hint that says what they mean for where to look next.
    /// </summary>
    /// <param name="detail">The run, as <see cref="Pipeline"/> mapped it; it names the failed step.</param>
    /// <param name="report">The step's report, or <see langword="null"/> when it published none.</param>
    /// <param name="failedCases">
    /// The report's failing cases, when some failed and they were read; <see langword="null"/>
    /// otherwise.
    /// </param>
    /// <param name="failedCasesUnreadable">
    /// Why the failing cases could not be read, from <see cref="FollowUpFailure.Describe"/>, when
    /// they could not.
    /// </param>
    internal static PipelineDetail WithTestReport(
        PipelineDetail detail,
        PipelineTestReportDto? report,
        Page<PipelineTestCaseDto>? failedCases = null,
        string? failedCasesUnreadable = null)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var stepName = detail.Steps.FirstOrDefault(step => step.Uuid == detail.FailedStepUuid)?.Name;

        if (report is null)
        {
            return detail with
            {
                Hint = Append(
                    detail.Hint,
                    $"Step '{stepName}' published no test report — Pipelines found no JUnit-style XML in it — "
                    + "so there are no test counts for it; its log has the answer."),
            };
        }

        var failing = FailingTests(report);
        var total = report.TestCases.GetValueOrDefault().ToString(CultureInfo.InvariantCulture);
        var failedTests = failedCases?.Items.Select(FailedTest).ToList();

        var hint = failing == 0
            ? $"Every one of the {total} tests in step '{stepName}' passed or was skipped, so it failed "
              + "outside its tests: read its log."
            : $"{Count(failing)} of the {total} tests in step '{stepName}' failed or errored. "
              + FailingTestsHint(failing, failedTests?.Count, failedCases?.TotalSize, failedCasesUnreadable);

        return detail with
        {
            TestReport = new PipelineTestReport
            {
                StepUuid = detail.FailedStepUuid ?? report.StepUuid,
                Total = report.TestCases,
                Passed = report.SuccessfulTestCases,
                Failed = report.FailedTestCases,
                Errored = report.ErrorTestCases,
                Skipped = report.SkippedTestCases,
                FailedTests = failedTests is { Count: > 0 } ? failedTests : null,
            },
            Hint = Append(detail.Hint, hint),
        };
    }

    /// <summary>
    /// Says how far the failing tests are named: all of them, the first page, the ones Bitbucket
    /// has read so far, none yet, or none because they could not be read.
    /// </summary>
    /// <param name="failing">How many failed or errored, by the report's counts.</param>
    /// <param name="listed">How many the result names, or <see langword="null"/> when none were read.</param>
    /// <param name="known">How many Bitbucket lists in all, which grows while it reads the report.</param>
    /// <param name="unreadable">Why the cases could not be read, when they could not.</param>
    private static string FailingTestsHint(int failing, int? listed, int? known, string? unreadable)
    {
        if (listed is not { } shown)
        {
            return unreadable is null
                ? "Find them with " + FailingTestLogSearch + "."
                : $"They could not be listed ({unreadable}): find them with " + FailingTestLogSearch
                  + ", or call getPipeline again.";
        }

        if (shown == 0)
        {
            return "Bitbucket lists none of them yet; it reads them out of the report in the minute or so "
                + "after the step ends. Call getPipeline again shortly, or find them with "
                + FailingTestLogSearch + ".";
        }

        var all = known ?? shown;

        var named = all > shown
            ? $"failedTests names the first {Count(shown)}, sorted by name, with what the test framework "
              + "said about each; find the rest with " + FailingTestLogSearch + "."
            : "failedTests names them, with what the test framework said about each.";

        return all < failing
            ? named + $" Bitbucket has read only {Count(all)} of the {Count(failing)} out of the report so "
              + "far, as it does in the minute or so after the step ends: call getPipeline again shortly "
              + "for the rest."
            : named;
    }

    /// <summary>Maps one failing case, cutting what a test framework can make long.</summary>
    private static PipelineFailedTest FailedTest(PipelineTestCaseDto dto) => new()
    {
        Name = dto.Name,
        ClassName = WholeClassName(dto),
        Suite = dto.SuiteName,
        Status = dto.Status,
        Message = dto.Reason?.Message is { } message ? CutFailureMessage(message) : null,
        StackTrace = dto.Reason?.StackTrace is { } stackTrace ? CutStackTrace(stackTrace) : null,
    };

    /// <summary>
    /// The test's whole JUnit classname, which Bitbucket keeps only between the suite and the name in
    /// <c>fully_qualified_name</c> (<see cref="PipelineTestCaseDto"/>), or its last segment when that
    /// name is not built as expected.
    /// </summary>
    internal static string? WholeClassName(PipelineTestCaseDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        if (dto is { FullyQualifiedName: { } full, SuiteName: { Length: > 0 } suite, Name: { Length: > 0 } name }
            && full.Length > suite.Length + name.Length + 2
            && full.StartsWith(suite + ".", StringComparison.Ordinal)
            && full.EndsWith("." + name, StringComparison.Ordinal))
        {
            return full[(suite.Length + 1)..^(name.Length + 1)];
        }

        return dto.ClassName;
    }

    /// <summary>A failure's message, cut to <see cref="FailedTestMessageLength"/> with a marker.</summary>
    internal static string CutFailureMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.Length <= FailedTestMessageLength)
        {
            return message;
        }

        var head = LogReducer.Slice(message, 0, FailedTestMessageLength);

        return head + string.Create(
            CultureInfo.InvariantCulture,
            $"... [cut: the first {head.Length:N0} of {message.Length:N0} characters shown]");
    }

    /// <summary>
    /// A failure's stack trace, keeping its first <see cref="FailedTestStackTraceHead"/> and last
    /// <see cref="FailedTestStackTraceTail"/> characters, with a marker for what lies between.
    /// </summary>
    internal static string CutStackTrace(string stackTrace)
    {
        ArgumentNullException.ThrowIfNull(stackTrace);

        if (stackTrace.Length <= FailedTestStackTraceHead + FailedTestStackTraceTail)
        {
            return stackTrace;
        }

        var head = LogReducer.Slice(stackTrace, 0, FailedTestStackTraceHead);
        var tail = LogReducer.Slice(
            stackTrace, stackTrace.Length - FailedTestStackTraceTail, FailedTestStackTraceTail);
        var cut = stackTrace.Length - head.Length - tail.Length;

        return head
            + string.Create(CultureInfo.InvariantCulture, $"\n... [cut: {cut:N0} of {stackTrace.Length:N0} characters] ...\n")
            + tail;
    }

    /// <summary>A count, in the invariant culture.</summary>
    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Says, on a run whose failed step's test report could not be read, that there are no counts
    /// this time, and why.
    /// </summary>
    /// <param name="detail">The run, as <see cref="Pipeline"/> mapped it; it names the failed step.</param>
    /// <param name="reason">Why the report could not be read, from <see cref="FollowUpFailure.Describe"/>.</param>
    internal static PipelineDetail WithUnreadableTestReport(PipelineDetail detail, string reason)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var stepName = detail.Steps.FirstOrDefault(step => step.Uuid == detail.FailedStepUuid)?.Name;

        return detail with
        {
            Hint = Append(
                detail.Hint,
                $"The test report of step '{stepName}' could not be read ({reason}), so there are no test counts "
                + "this time; its log has the answer, or call getPipeline again."),
        };
    }

    /// <summary>Joins two hint sentences, either of which may be missing.</summary>
    private static string Append(string? hint, string sentence) =>
        hint is { Length: > 0 } ? hint + " " + sentence : sentence;

    /// <summary>Maps one step.</summary>
    private static PipelineStepSummary Step(PipelineStepDto dto)
    {
        var state = FlattenState(dto.State?.Name, dto.State?.Result?.Name, dto.State?.Stage?.Name);

        return new PipelineStepSummary
        {
            Uuid = dto.Uuid,
            Name = dto.Name,
            State = state,
            Completed = IsTerminal(state),
            ErrorKey = dto.State?.Result?.Error?.Key,
            ErrorMessage = dto.State?.Result?.Error?.Message,
            Image = dto.Image?.Name,
            DurationSeconds = dto.DurationInSeconds,
            StartedOn = dto.StartedOn,
            CompletedOn = dto.CompletedOn,
        };
    }

    /// <summary>
    /// Collapses Bitbucket's nested state into the one word that answers the question.
    /// </summary>
    /// <remarks>
    /// The shapes are <c>{name: COMPLETED, result: {name: FAILED}}</c>,
    /// <c>{name: IN_PROGRESS, stage: {name: RUNNING}}</c> and <c>{name: PENDING}</c>: the innermost
    /// name is always the informative one. An unrecognised shape falls through to the outer name
    /// rather than to null — Bitbucket's state union is open, and a future member must degrade to a
    /// word a reader can still act on.
    /// </remarks>
    internal static string? FlattenState(string? name, string? result, string? stage) =>
        result ?? stage ?? name;

    /// <summary>Whether a flattened state means the run or step is over.</summary>
    private static bool? IsTerminal(string? state) =>
        state is null ? null : Array.IndexOf(TerminalStates, state) >= 0;

    /// <summary>
    /// Whether a run needs no more waiting: it is over, or it is paused at a manual step, which goes
    /// on only when a person starts it.
    /// </summary>
    /// <remarks>
    /// The outer <c>COMPLETED</c> counts on its own, so that a result name Bitbucket adds later ends
    /// a wait instead of holding it for its whole budget.
    /// </remarks>
    internal static bool IsSettled(PipelineDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var state = FlattenState(dto.State?.Name, dto.State?.Result?.Name, dto.State?.Stage?.Name);

        return dto.State?.Name is "COMPLETED" || IsTerminal(state) == true || state is "PAUSED";
    }

    /// <summary>
    /// Composes the run's page on bitbucket.org.
    /// </summary>
    /// <remarks>
    /// Composed rather than read: a pipeline's <c>links</c> carries only <c>self</c> and
    /// <c>steps</c>, both API URLs, and no <c>html</c> link at all (verified against the live API on
    /// 2026-09-09). This is the same shape <c>listPullRequestStatuses</c> already returns as its
    /// <c>url</c> for a Pipelines build.
    /// </remarks>
    private static string? PipelineUrl(string workspace, string repositorySlug, int? buildNumber) =>
        buildNumber is { } number
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"https://bitbucket.org/{workspace}/{repositorySlug}/pipelines/results/{number}")
            : null;

    /// <summary>Names the call worth making next, when there is an obvious one.</summary>
    private static string? Next(PipelineStepSummary? failed, string? state, string? commit, bool moreSteps)
    {
        var overflow = StepOverflow(moreSteps);

        if (failed is null)
        {
            if (state is "SUCCESSFUL" or null)
            {
                return moreSteps ? overflow.TrimStart() : null;
            }

            if (state is "PAUSED")
            {
                return "The run is PAUSED at a manual step, which goes on only when someone starts it on "
                    + "bitbucket.org; waiting will not end it." + overflow;
            }

            return "No step reported a failure. If the run is still going, waitForPipeline waits for it to "
                + "finish; a STOPPED run was cancelled rather than broken." + overflow;
        }

        // An error message from Bitbucket usually is the diagnosis, so the log is offered as the
        // follow-up rather than as the first move.
        var opening = failed.ErrorMessage is { Length: > 0 }
            ? $"Step '{failed.Name}' failed: {failed.ErrorMessage}"
            : $"Step '{failed.Name}' failed.";

        var next = $" Read its log with getPipelineStepLog and stepUuid=\"{failed.Uuid}\".";

        var insights = commit is { Length: > 0 }
            ? $" listCodeInsights with commit=\"{commit}\" may name the failing file and line directly."
            : string.Empty;

        return opening + next + insights + overflow;
    }

    /// <summary>
    /// The sentence that says a run's steps were cut at one page, or nothing when they were not.
    /// </summary>
    /// <remarks>
    /// A pipeline can carry more steps than one page holds. Saying so is the same rule the diff tools
    /// follow: a truncated answer must never read like a complete one.
    /// </remarks>
    internal static string StepOverflow(bool moreSteps) => moreSteps
        ? $" This run has more than {ToolDefaults.MaxPageSize} steps and only the first "
          + $"{ToolDefaults.MaxPageSize} are listed."
        : string.Empty;

    /// <summary>Maps a reduced log into the tool's result.</summary>
    internal static PipelineStepLogResult StepLog(LogExcerpt excerpt)
    {
        ArgumentNullException.ThrowIfNull(excerpt);

        return new PipelineStepLogResult
        {
            Log = excerpt.Text,
            Truncated = excerpt.Truncated,
            LinesShown = excerpt.LinesShown,
            BytesShown = excerpt.BytesShown,
            TotalBytes = excerpt.TotalBytes,
            MatchCount = excerpt.MatchCount,
            Hint = excerpt.Hint,
        };
    }

    /// <summary>Maps one Code Insights report.</summary>
    internal static CodeInsightReport Report(CodeInsightsReportDto dto, int? annotationsShown)
    {
        ArgumentNullException.ThrowIfNull(dto);

        return new CodeInsightReport
        {
            // external_id is the reporter's own key and is the friendlier of the two to pass back,
            // but it is optional — the UUID is what always exists.
            ReportId = dto.Uuid ?? dto.ExternalId,
            Title = dto.Title,
            Details = dto.Details,
            Reporter = dto.Reporter,
            ReportType = dto.ReportType,
            Result = dto.Result,
            Url = dto.Link,
            CreatedOn = dto.CreatedOn,
            AnnotationsShown = annotationsShown,
        };
    }

    /// <summary>Maps one annotation, optionally tagged with the report it came from.</summary>
    internal static CodeInsightAnnotation Annotation(CodeInsightsAnnotationDto dto, string? reportTitle)
    {
        ArgumentNullException.ThrowIfNull(dto);

        return new CodeInsightAnnotation
        {
            Path = dto.Path,
            Line = dto.Line,
            Summary = dto.Summary,
            Details = dto.Details,
            AnnotationType = dto.AnnotationType,
            Result = dto.Result,
            Severity = dto.Severity,
            Url = dto.Link,
            ReportTitle = reportTitle,
        };
    }
}
