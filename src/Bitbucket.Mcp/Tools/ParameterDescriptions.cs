namespace Bitbucket.Mcp.Tools;

/// <summary>
/// The parameter descriptions most tools share, written once.
/// </summary>
/// <remarks>
/// Every tool that takes one of these repeats its description in <c>tools/list</c>, so each
/// character here is paid up to twenty-three times by every session that attaches the server. They
/// stay short by leaning on <see cref="ServerInstructions"/>, which states the rules once: what a
/// slug is and that a display name never is one, and that a cursor is opaque.
/// </remarks>
internal static class ParameterDescriptions
{
    /// <summary>The <c>workspace</c> parameter of every tool.</summary>
    internal const string Workspace = "Workspace slug. Optional when BITBUCKET_DEFAULT_WORKSPACE is set.";

    /// <summary>The <c>repository</c> parameter of every tool.</summary>
    internal const string Repository = "Repository slug.";

    /// <summary>The <c>pullRequestId</c> parameter of every pull request tool.</summary>
    internal const string PullRequestId = "Pull request number, as in its URL.";

    /// <summary>The <c>cursor</c> parameter of every paginated tool; some add a sentence of their own.</summary>
    internal const string Cursor = "A previous page's nextCursor, verbatim. Omit for the first page.";
}
