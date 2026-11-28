using System.Globalization;
using System.Text;

namespace Bitbucket.Mcp.Diffs;

/// <summary>
/// Cuts a parsed diff down to a per-file line budget and two whole-response budgets, one in lines
/// and one in characters.
/// </summary>
/// <remarks>
/// <para>
/// The one rule this type exists to enforce: <b>truncation is always visible</b>. A model that
/// silently receives half a file will review the half it can see and report the file as fine, so
/// every cut leaves exactly one marker line saying what was dropped and which call would fetch it.
/// </para>
/// <para>
/// The line budgets are spent on body lines only (see <see cref="TruncatedDiff"/>). The character
/// budget is the size of the text, so headers and markers pay for it too, each line at its length
/// plus a newline. A marker is appended even when nothing is left to pay for it, because a cut
/// nobody can see is the one thing worse than a slightly larger response.
/// </para>
/// <para>
/// Files are emitted in diff order until a response budget runs out; the rest are named only by
/// count, because listing them is what <c>mode="diffstat"</c> is for. A file is never started
/// without its whole header, except the first, which is always started: a response with no file
/// in it would send the caller round the same call for ever.
/// </para>
/// <para>
/// A marker names the call that shows more, and that call has to exist. A file cut by its own
/// line budget, or one that shared the response with others, gets a re-run with just its path and
/// a larger <c>maxLinesPerFile</c>. The first file cut by a response budget gets neither: no call
/// returns more of it than this one did, so its marker says so instead of suggesting a re-run that
/// would come back with the same cut and the same suggestion.
/// </para>
/// </remarks>
internal static class DiffTruncator
{
    /// <summary>
    /// Granularity of the suggested <c>maxLinesPerFile</c> in a marker. A round number reads as a
    /// knob to turn rather than as a magic constant.
    /// </summary>
    private const int SuggestionStep = 100;

    /// <summary>Renders <paramref name="files"/> within all three budgets.</summary>
    /// <param name="files">The parsed diff, in order.</param>
    /// <param name="maxLinesPerFile">Body lines allowed per file. Negative is treated as zero.</param>
    /// <param name="maxTotalLines">Body lines allowed across the whole response. Negative is treated as zero.</param>
    /// <param name="maxTotalChars">
    /// Characters of text allowed across the whole response, each line counted with its newline.
    /// Negative is treated as zero.
    /// </param>
    internal static TruncatedDiff Truncate(
        IReadOnlyList<DiffFile> files,
        int maxLinesPerFile,
        int maxTotalLines,
        int maxTotalChars)
    {
        ArgumentNullException.ThrowIfNull(files);

        var perFile = Math.Max(0, maxLinesPerFile);
        var lineBudget = Math.Max(0, maxTotalLines);
        var charBudget = Math.Max(0, maxTotalChars);
        var remaining = lineBudget;
        var remainingChars = (long) charBudget;

        var entries = new List<TruncatedDiffFile>(files.Count);
        var text = new StringBuilder();
        var linesShown = 0;
        var truncated = false;

        for (var f = 0; f < files.Count; f++)
        {
            if (remaining <= 0)
            {
                break;
            }

            var file = files[f];
            var headerChars = Cost(file.Header);

            if (entries.Count > 0 && headerChars > remainingChars)
            {
                break;
            }

            var total = file.Body.Count;
            var lineCap = Math.Min(Math.Min(perFile, remaining), total);

            var rendered = new StringBuilder();

            for (var i = 0; i < file.Header.Count; i++)
            {
                AppendLine(rendered, file.Header[i]);
            }

            remainingChars -= headerChars;

            var shown = 0;

            while (shown < lineCap && file.Body[shown].Length + 1 <= remainingChars)
            {
                AppendLine(rendered, file.Body[shown]);
                remainingChars -= file.Body[shown].Length + 1;
                shown++;
            }

            var fileTruncated = shown < total;

            if (fileTruncated)
            {
                // Which budget cut decides which call can show more. Only the per-file one is
                // the caller's to raise, and only a file that shared the response gains room by
                // being asked for on its own.
                var cutByCharacters = shown < lineCap;
                var cutByOwnBudget = !cutByCharacters && perFile < remaining;

                var marker = cutByOwnBudget || entries.Count > 0
                    ? FileMarker(file.Path, shown, total)
                    : LimitMarker(file.Path, shown, total, cutByCharacters
                        ? string.Create(CultureInfo.InvariantCulture, $"{charBudget} characters")
                        : string.Create(CultureInfo.InvariantCulture, $"{lineBudget} lines"));

                AppendLine(rendered, marker);
                remainingChars -= marker.Length + 1;
                truncated = true;
            }

            var fileText = rendered.ToString();

            entries.Add(new TruncatedDiffFile
            {
                Path = file.Path,
                Status = file.Status,
                Text = fileText,
                Truncated = fileTruncated,
                LinesShown = shown,
                LinesTotal = total,
            });

            AppendLine(text, fileText);
            linesShown += shown;
            remaining -= shown;
        }

        string? notice = null;

        if (entries.Count < files.Count)
        {
            notice = FilesMarker(entries.Count, files.Count);
            AppendLine(text, notice);
            truncated = true;
        }

        return new TruncatedDiff
        {
            Text = text.ToString(),
            Truncated = truncated,
            FilesShown = entries.Count,
            FilesTotal = files.Count,
            LinesShown = linesShown,
            FilesOmittedNotice = notice,
            Files = entries,
        };
    }

    private static void AppendLine(StringBuilder builder, string line)
    {
        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(line);
    }

    private static string FileMarker(string path, int shown, int total) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"… [truncated: {shown} of {total} lines shown for {path} — re-run getPullRequestDiff with paths=[\"{path}\"] and maxLinesPerFile={SuggestLimit(total)}]");

    private static string LimitMarker(string path, int shown, int total, string limit) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"… [truncated: {shown} of {total} lines shown for {path} — the file is larger than one response holds ({limit}), so a re-run shows no more of it; read the rest in a local checkout with git diff]");

    private static string FilesMarker(int filesShown, int filesTotal) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"… [truncated: {filesShown} of {filesTotal} files shown — re-run getPullRequestDiff with mode=\"diffstat\" to list all files, then request specific paths]");

    /// <summary>What <paramref name="lines"/> cost against the character budget: each line and its newline.</summary>
    private static long Cost(IReadOnlyList<string> lines)
    {
        var cost = 0L;

        for (var i = 0; i < lines.Count; i++)
        {
            cost += lines[i].Length + 1;
        }

        return cost;
    }

    /// <summary>The smallest multiple of <see cref="SuggestionStep"/> that would fit the whole file.</summary>
    private static int SuggestLimit(int totalLines)
    {
        var steps = (totalLines + SuggestionStep - 1) / SuggestionStep;
        return Math.Max(1, steps) * SuggestionStep;
    }
}
