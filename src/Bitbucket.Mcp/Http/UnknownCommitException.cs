namespace Bitbucket.Mcp.Http;

/// <summary>
/// A commit hash passed to filter a repository's pipelines names no commit the repository has.
/// </summary>
/// <remarks>
/// Distinct from the <c>404</c> it wraps because the advice differs: the repository exists and was
/// read, and it is the hash that is wrong, so "check the slugs" would point the caller at the wrong
/// argument. Without this a mistyped hash used to read as a run that had not started yet.
/// </remarks>
internal sealed class UnknownCommitException : Exception
{
    /// <param name="commit">The hash as the caller passed it.</param>
    /// <param name="inner">Bitbucket's <c>404</c> for that hash.</param>
    internal UnknownCommitException(string commit, BitbucketApiException inner)
        : base($"The repository has no commit {commit}.", inner)
    {
        Commit = commit;
    }

    /// <summary>The hash as the caller passed it.</summary>
    internal string Commit { get; }

    /// <summary>Bitbucket's answer for the hash.</summary>
    internal BitbucketApiException Answer => (BitbucketApiException) InnerException!;
}
