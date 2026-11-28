using System.Text.Json.Serialization;

namespace Bitbucket.Mcp.Http.Models;

/// <summary>
/// The test report Bitbucket parsed out of the JUnit-style XML a pipeline step left behind: one
/// count per outcome.
/// </summary>
/// <remarks>
/// Bitbucket's OpenAPI document declares these endpoints without a response body, so every field
/// here comes from live captures (2026-11-28), not from the schema. A step that published no
/// report answers <c>404</c> with the error key <c>report-service.test-report.not-found</c> rather
/// than an empty report. The failing cases themselves come from the neighbouring
/// <c>test_cases</c> endpoint, one <see cref="PipelineTestCaseDto"/> each (D30).
/// </remarks>
internal sealed record PipelineTestReportDto
{
    /// <summary>The report's own UUID, in braced form.</summary>
    [JsonPropertyName("uuid")]
    public string? Uuid { get; init; }

    /// <summary>The step the report belongs to, in braced form.</summary>
    [JsonPropertyName("step_uuid")]
    public string? StepUuid { get; init; }

    /// <summary>Every test case the report holds.</summary>
    [JsonPropertyName("number_of_test_cases")]
    public int? TestCases { get; init; }

    /// <summary>The ones that passed.</summary>
    [JsonPropertyName("number_of_successful_test_cases")]
    public int? SuccessfulTestCases { get; init; }

    /// <summary>The ones whose assertions failed.</summary>
    [JsonPropertyName("number_of_failed_test_cases")]
    public int? FailedTestCases { get; init; }

    /// <summary>The ones that threw before an assertion could decide them.</summary>
    [JsonPropertyName("number_of_error_test_cases")]
    public int? ErrorTestCases { get; init; }

    /// <summary>The ones that were skipped.</summary>
    [JsonPropertyName("number_of_skipped_test_cases")]
    public int? SkippedTestCases { get; init; }
}

/// <summary>
/// One failing case of a step's test report, as <c>…/test_reports/test_cases</c> lists it.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint lists the <c>FAILED</c> and <c>ERROR</c> cases only, and only once Bitbucket has
/// read them out of the report, which it does in the minute or so after the step ends: the list
/// grows while the counts already stand (verified live on 2026-11-28, from 29 to 65 cases of 65).
/// </para>
/// <para>
/// How the JUnit XML maps onto it, read off three live runs: <c>name</c> is the
/// <c>&lt;testcase&gt;</c>'s name; <c>class_name</c> keeps only the last dotted segment of its
/// <c>classname</c>; <c>suite_name</c> (and <c>package_name</c>, the same in every capture) is the
/// <c>&lt;testsuite&gt;</c>'s name; and <c>fully_qualified_name</c> is the three joined by dots,
/// suite, then the whole <c>classname</c>, then the name. The whole classname is therefore found
/// only inside <c>fully_qualified_name</c>.
/// </para>
/// </remarks>
internal sealed record PipelineTestCaseDto
{
    /// <summary>The test's name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>The last dotted segment of the test's JUnit <c>classname</c>.</summary>
    [JsonPropertyName("class_name")]
    public string? ClassName { get; init; }

    /// <summary>The name of the <c>&lt;testsuite&gt;</c> the test ran in.</summary>
    [JsonPropertyName("suite_name")]
    public string? SuiteName { get; init; }

    /// <summary>The suite, the whole classname and the name, joined by dots.</summary>
    [JsonPropertyName("fully_qualified_name")]
    public string? FullyQualifiedName { get; init; }

    /// <summary><c>FAILED</c> or <c>ERROR</c>.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    /// <summary>What the <c>&lt;failure&gt;</c> or <c>&lt;error&gt;</c> element said.</summary>
    [JsonPropertyName("reason")]
    public PipelineTestCaseReasonDto? Reason { get; init; }
}

/// <summary>Why one test case failed.</summary>
internal sealed record PipelineTestCaseReasonDto
{
    /// <summary>The element's <c>message</c> attribute; absent when it had none.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>The element's text: a stack trace, or whatever the test framework printed there.</summary>
    [JsonPropertyName("stack_trace")]
    public string? StackTrace { get; init; }
}
