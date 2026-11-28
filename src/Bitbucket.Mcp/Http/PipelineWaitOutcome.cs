using Bitbucket.Mcp.Http.Models;

namespace Bitbucket.Mcp.Http;

/// <summary>
/// What a wait in <see cref="BitbucketApiClient.WaitForPipelineAsync"/> came to: the run as the
/// last look read it, and whether it had settled by then.
/// </summary>
internal sealed record PipelineWaitOutcome
{
    /// <summary>
    /// The run as last read; <see langword="null"/> when the wait was for a commit that no run
    /// appeared for.
    /// </summary>
    public PipelineDto? Pipeline { get; init; }

    /// <summary>
    /// The identifier the wait followed the run by, and so the one its steps are read by: the one
    /// asked for, or the uuid of the commit's newest run.
    /// </summary>
    public string? PipelineId { get; init; }

    /// <summary>Whether the run settled before the schedule ran out.</summary>
    public bool Settled { get; init; }
}

/// <summary>One look at a run that found it unsettled, reported while the client keeps waiting.</summary>
/// <param name="Attempt">The look just taken, from 1.</param>
/// <param name="Attempts">How many looks the wait takes before it returns the run as it stands.</param>
/// <param name="Pipeline">The run as read; <see langword="null"/> while a commit still has none.</param>
internal readonly record struct PipelineWait(int Attempt, int Attempts, PipelineDto? Pipeline);
