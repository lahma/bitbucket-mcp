using System.Text.Json.Serialization;

namespace Bitbucket.Mcp.Http.Models;

/// <summary>
/// The test report Bitbucket parsed out of the JUnit-style XML a pipeline step left behind: one
/// count per outcome.
/// </summary>
/// <remarks>
/// Bitbucket's OpenAPI document declares these endpoints without a response body, so every field
/// here comes from a live capture of a public repository's run (2026-11-28), not from the schema.
/// A step that published no report answers <c>404</c> with the error key
/// <c>report-service.test-report.not-found</c> rather than an empty report.
/// <para>
/// Only the counts are read. The neighbouring <c>test_reports/test_cases</c> endpoint answered
/// empty pages (<c>{"page":1,"values":[],"size":0,"pagelen":0}</c>) for a report that counts a
/// failing case, with and without <c>fields</c>, <c>status</c>, <c>q</c> and <c>pagelen</c>, so it
/// cannot be relied on to name the failing tests (D30).
/// </para>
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
