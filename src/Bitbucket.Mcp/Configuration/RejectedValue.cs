namespace Bitbucket.Mcp.Configuration;

/// <summary>
/// A variable whose value the server could not use: what it was set to, what it takes, and what is
/// used instead.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BitbucketMcpOptions.FromEnvironment()"/> records these rather than logging them,
/// because the options exist before the logging pipeline does, and the level that pipeline logs at
/// is one of them. <c>McpServerSetup</c> logs one warning for each as soon as a logger exists, and
/// <c>status</c> lists them. Before, a typo such as <c>BITBUCKET_MCP_MAX_DIFF_CHARS=40k</c> fell back
/// to the default and left no trace.
/// </para>
/// <para>
/// <b>A rejected value is echoed</b>, to stderr and by <c>status</c>, so only a variable the server
/// parses can be rejected: the numbers, the two flags and the log level. A credential, the
/// workspace, the callback host and the token file path are taken as they are and never validated,
/// so none of them ever appears here.
/// </para>
/// </remarks>
/// <param name="Variable">
/// The variable the value was read from: the plugin's <c>CLAUDE_PLUGIN_OPTION_</c> name when that is
/// the one that supplied it, because that is the one to change.
/// </param>
/// <param name="Value">The value as read, trimmed.</param>
/// <param name="Expected">What the variable takes, phrased to follow "which is not".</param>
/// <param name="Fallback">The value used instead.</param>
internal sealed record RejectedValue(string Variable, string Value, string Expected, string Fallback)
{
    /// <summary>The one sentence the log and <c>status</c> both print.</summary>
    internal string Message =>
        $"{Variable} was set to '{Value}', which is not {Expected}; it was ignored, and the default {Fallback} is used instead.";
}
