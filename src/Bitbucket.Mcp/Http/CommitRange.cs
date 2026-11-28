namespace Bitbucket.Mcp.Http;

/// <summary>
/// Two commits of one repository, for its diff, diffstat and merge-base endpoints: the change from
/// <see cref="From"/> to <see cref="To"/>.
/// </summary>
/// <param name="From">The commit the change starts from — for a re-review, the one already reviewed.</param>
/// <param name="To">The commit the change ends at — for a re-review, the pull request's source commit.</param>
internal readonly record struct CommitRange(string From, string To)
{
    /// <summary>
    /// The <c>{spec}</c> path segment the endpoints take: <c>{To}..{From}</c>, the newer side first.
    /// </summary>
    /// <remarks>
    /// Bitbucket's order, and the reverse of git's <c>From..To</c>: its own pull request diff
    /// redirects to a spec with the source commit before the destination, and its <c>topic</c>
    /// parameter calls the first commit the source.
    /// </remarks>
    internal string Spec => string.Concat(To, "..", From);
}
