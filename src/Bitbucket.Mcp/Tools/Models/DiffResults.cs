namespace Bitbucket.Mcp.Tools.Models;

/// <summary>One changed file as diffstat describes it: what happened, and how much.</summary>
internal sealed record DiffStatFile
{
    /// <summary>
    /// Repository-relative path — the new path when there is one, otherwise the old one. Feed this
    /// back verbatim as an entry of <c>paths</c>.
    /// </summary>
    public string? Path { get; init; }

    /// <summary><c>added</c>, <c>removed</c>, <c>modified</c>, <c>renamed</c> or a merge-conflict marker.</summary>
    public string? Status { get; init; }

    /// <summary>Lines added. Zero for a binary file.</summary>
    public int? LinesAdded { get; init; }

    /// <summary>Lines removed. Zero for a binary file.</summary>
    public int? LinesRemoved { get; init; }
}

/// <summary>
/// The file list of a pull request's diff. This is the first call of any diff workflow: it is
/// paginated, cheap, and still works on pull requests whose full diff Bitbucket refuses to build.
/// </summary>
internal sealed record DiffStatResult
{
    /// <summary>The changed files on this page.</summary>
    public IReadOnlyList<DiffStatFile> Files { get; init; } = [];

    /// <summary>Cursor for the next page of files, or absent when there are no more.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Total changed files, when Bitbucket reported a count.</summary>
    public int? TotalFiles { get; init; }
}

/// <summary>One file's unified diff, and an honest account of how much of it is here.</summary>
internal sealed record DiffFileDiff
{
    /// <summary>Repository-relative path — the new path when there is one, otherwise the old one.</summary>
    public string? Path { get; init; }

    /// <summary><c>modified</c>, <c>added</c>, <c>removed</c>, <c>renamed</c> or <c>binary</c>.</summary>
    public string? Status { get; init; }

    /// <summary>
    /// The unified diff for this file, including any truncation marker. Copy a line out of here
    /// verbatim to use as <c>codeSnippet</c> when commenting.
    /// </summary>
    public string? Diff { get; init; }

    /// <summary>Whether this file's diff was cut short.</summary>
    public bool Truncated { get; init; }

    /// <summary>Diff lines included for this file.</summary>
    public int LinesShown { get; init; }

    /// <summary>Diff lines this file has in total.</summary>
    public int LinesTotal { get; init; }
}

/// <summary>The requested files' diffs, truncated to the configured budgets.</summary>
/// <remarks>
/// Truncation is never silent: <see cref="Truncated"/> says that something was cut, a cut file ends
/// in a marker line inside <see cref="DiffFileDiff.Diff"/> that says how to see the rest of it, and
/// <see cref="Hint"/> points at those markers and counts the files left out whole.
/// </remarks>
internal sealed record DiffResult
{
    /// <summary>The files included in this response, in diff order.</summary>
    public IReadOnlyList<DiffFileDiff> Files { get; init; } = [];

    /// <summary>Whether anything was left out — a file's tail, whole files, or both.</summary>
    public bool Truncated { get; init; }

    /// <summary>How to see what was left out. Absent when nothing was.</summary>
    public string? Hint { get; init; }
}

/// <summary>The two commits a <c>sinceCommit</c> diff spans.</summary>
internal sealed record DiffRange
{
    /// <summary>Where the diff starts: <c>sinceCommit</c>, as given.</summary>
    public string? From { get; init; }

    /// <summary>
    /// Where it ends: the pull request's source commit when the call was made — the
    /// <c>sinceCommit</c> of the next re-review.
    /// </summary>
    public string? To { get; init; }

    /// <summary>
    /// Why the diff may not read as the author's work since <see cref="From"/>: nothing has changed,
    /// or <see cref="From"/> is not an ancestor of <see cref="To"/>. Absent when it reads as it should.
    /// </summary>
    public string? Hint { get; init; }
}

/// <summary>
/// The result of <c>getPullRequestDiff</c> in either of its modes.
/// </summary>
/// <remarks>
/// One tool, two shapes: <see cref="Mode"/> says which one arrived, and exactly one of
/// <see cref="Diffstat"/> and <see cref="Diff"/> is present (nulls are omitted from the JSON). A
/// single result type is what lets the tool advertise one output schema while still keeping the
/// file list and the file contents as the two distinct things they are. <see cref="Range"/> is
/// present beside either when the call diffed from <c>sinceCommit</c> rather than the whole pull
/// request.
/// </remarks>
internal sealed record PullRequestDiffResult
{
    /// <summary><c>diffstat</c> or <c>diff</c> — which of the two payloads below is present.</summary>
    public string? Mode { get; init; }

    /// <summary>The changed-file list. Present when <see cref="Mode"/> is <c>diffstat</c>.</summary>
    public DiffStatResult? Diffstat { get; init; }

    /// <summary>The file diffs. Present when <see cref="Mode"/> is <c>diff</c>.</summary>
    public DiffResult? Diff { get; init; }

    /// <summary>
    /// The commits diffed. Present on a first page diffed from <c>sinceCommit</c>; a page a cursor
    /// continues belongs to the range the first one reported.
    /// </summary>
    public DiffRange? Range { get; init; }
}
