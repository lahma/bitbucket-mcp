using System.Globalization;
using System.Text;

namespace Bitbucket.Mcp.Pipelines;

/// <summary>
/// Cuts a pipeline step's log down to something a model can read, without ever holding the whole
/// log in memory.
/// </summary>
/// <remarks>
/// <para>
/// A Pipelines step runs under <c>set -e</c>: the last thing printed is the thing that broke, which
/// is why <see cref="TailAsync"/> is the default and why the tail is what the byte budget is spent
/// on. <see cref="SearchAsync"/> is the escape hatch for a failure that is not at the end.
/// </para>
/// <para>
/// <b>Memory is bounded by the budget, not by the log.</b> Bitbucket's own documentation calls
/// these files "potentially very large", and the tail path is reached with a whole log on the wire
/// whenever storage declines the <c>Range</c> header. Every method here therefore streams and keeps
/// at most a fixed ring; nothing reads to the end into a string. A search reads a line at a time,
/// and keeps at most <see cref="SearchedLineLength"/> characters of one, however long it is.
/// </para>
/// <para>
/// The one rule, shared with <see cref="Diffs.DiffTruncator"/>: <b>truncation is always visible</b>.
/// Every cut leaves a marker in the text saying what was dropped and which call would fetch it.
/// </para>
/// <para>
/// <b>What is returned is bounded twice</b>: by a line count the caller can raise, and by a
/// character budget the caller cannot, each line counted with its newline (D27). Build output is
/// where lines run long, so the line cap alone does not bound the size. Whole lines are dropped to
/// fit — from the front for a tail, from the back otherwise — and a cut the character budget made
/// says that a larger <c>maxLines</c> would come back the same.
/// </para>
/// <para>
/// <b>A result is never empty for want of room.</b> The last line of a tail, the first line of a
/// head and the first match of a search always come back: a minified bundle, a JSON dump or a
/// progress bar with no newline is one line, and it is often the one that matters. When that line
/// alone is over the budget it is cut inside, keeping its end for a tail, its start for a head and
/// the text around the match for a search, and a marker next to it says how much of it is shown.
/// </para>
/// </remarks>
internal static class LogReducer
{
    /// <summary>The escape character that introduces every ANSI sequence.</summary>
    private const char Escape = '\u001b';

    /// <summary>Bytes read from the network at a time. Unrelated to the budget.</summary>
    private const int ReadChunk = 16 * 1024;

    /// <summary>
    /// The most of one line a search reads, in characters. A line longer than this is searched in
    /// its first 1,048,576 characters only, and the result says so: a build step that echoes a
    /// minified bundle or a base64 artefact can print a single line of many megabytes.
    /// </summary>
    internal const int SearchedLineLength = 1024 * 1024;

    /// <summary>Reads the end of <paramref name="stream"/>, keeping at most the given budgets.</summary>
    /// <param name="stream">The log body. Consumed to the end — that is what makes the tail the tail.</param>
    /// <param name="maxLines">How many trailing lines to keep.</param>
    /// <param name="maxChars">How many characters of trailing lines to keep.</param>
    /// <param name="byteBudget">The ring size; the most that is ever held in memory.</param>
    /// <param name="rangeStart">
    /// The offset the body starts at, from <c>Content-Range</c>. Non-zero means the first line
    /// arrived cut in half and is dropped.
    /// </param>
    /// <param name="totalBytes">The log's full size when the server reported one.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal static async Task<LogExcerpt> TailAsync(
        Stream stream,
        int maxLines,
        int maxChars,
        long byteBudget,
        long rangeStart,
        long? totalBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var capacity = (int) Math.Clamp(byteBudget, 1, int.MaxValue);
        var ring = new byte[capacity];
        var written = 0L;
        var next = 0;

        var buffer = new byte[ReadChunk];
        int read;

        while ((read = await stream.ReadAsync(buffer.AsMemory(0, ReadChunk), cancellationToken).ConfigureAwait(false)) > 0)
        {
            // Only the last `capacity` bytes of a chunk can survive, so a chunk larger than the ring
            // is trimmed before it is copied rather than wrapping around several times.
            var offset = Math.Max(0, read - capacity);
            var count = read - offset;

            for (var i = 0; i < count; i++)
            {
                ring[next] = buffer[offset + i];
                next = next + 1 == capacity ? 0 : next + 1;
            }

            written += read;
        }

        var overflowed = written > capacity;
        var kept = (int) Math.Min(written, capacity);
        var ordered = new byte[kept];

        if (overflowed)
        {
            var start = next;

            for (var i = 0; i < kept; i++)
            {
                ordered[i] = ring[start];
                start = start + 1 == capacity ? 0 : start + 1;
            }
        }
        else
        {
            Array.Copy(ring, 0, ordered, 0, kept);
        }

        var lines = SplitLines(StripAnsi(Encoding.UTF8.GetString(ordered)));

        // The body began mid-line if the range started past zero, or if the ring dropped a prefix.
        var partialFirstLine = (rangeStart > 0 || overflowed) && lines.Count > 0;

        // A partial line is dropped only when a whole one follows it. When it is all there is — one
        // line longer than the ring — it is the end of the log, so it stays, marked as cut.
        var onlyLineIsPartial = partialFirstLine && lines.Count == 1;

        if (partialFirstLine && !onlyLineIsPartial)
        {
            lines.RemoveAt(0);
        }

        var droppedForLineCap = Math.Max(0, lines.Count - maxLines);

        if (droppedForLineCap > 0)
        {
            lines.RemoveRange(0, droppedForLineCap);
        }

        var (droppedForSize, lineCut) = FitToCharacters(lines, maxChars, keepEnd: true, lengthKnown: !onlyLineIsPartial);
        var cutForSize = droppedForSize > 0 || lineCut is not null;

        if (onlyLineIsPartial && lineCut is null)
        {
            lineCut = "... [line cut: the last " + Characters(lines[0].Length) + " shown]";
        }

        var truncated = partialFirstLine || droppedForLineCap > 0 || cutForSize;
        var total = totalBytes ?? (rangeStart == 0 ? written : null);

        var builder = new StringBuilder();

        if (truncated)
        {
            builder.Append("... [showing the last ").Append(Count(lines.Count, "line", "lines")).Append(" of this step's log");

            if (total is { } size)
            {
                builder.Append(" — ").Append(Bytes(ordered.LongLength)).Append(" of ").Append(Bytes(size));
            }

            builder.Append(']').Append('\n');
        }

        if (lineCut is not null)
        {
            builder.Append(lineCut).Append('\n');
        }

        for (var i = 0; i < lines.Count; i++)
        {
            builder.Append(lines[i]).Append('\n');
        }

        return new LogExcerpt
        {
            Text = builder.ToString(),
            Truncated = truncated,
            LinesShown = lines.Count,
            BytesShown = ordered.LongLength,
            TotalBytes = total,
            Hint = cutForSize
                ? "Earlier output was left out, and this is as much of the end as one call returns, so a larger "
                  + "maxLines shows no more. Pass pattern=\"...\" to search the whole log for the failing text."
                : truncated
                    ? "Earlier output was left out. Raise maxLines for more of the end, or pass pattern=\"...\" to "
                      + "search the whole log for the failing text."
                    : null,
        };
    }

    /// <summary>Reads the beginning of <paramref name="stream"/> — for a step that died on startup.</summary>
    internal static async Task<LogExcerpt> HeadAsync(
        Stream stream,
        int maxLines,
        int maxChars,
        long byteBudget,
        long? totalBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var capacity = (int) Math.Clamp(byteBudget, 1, int.MaxValue);
        var collected = new byte[capacity];
        var filled = 0;

        var buffer = new byte[ReadChunk];
        int read;

        while (filled < capacity
               && (read = await stream.ReadAsync(buffer.AsMemory(0, ReadChunk), cancellationToken).ConfigureAwait(false)) > 0)
        {
            var count = Math.Min(read, capacity - filled);
            Array.Copy(buffer, 0, collected, filled, count);
            filled += count;
        }

        var text = Encoding.UTF8.GetString(collected, 0, filled);
        var lines = SplitLines(StripAnsi(text));
        var more = lines.Count > maxLines || filled == capacity;

        // A read that filled the buffer without one newline holds the start of a line whose length
        // nobody knows yet.
        var onlyLineIsPartial = filled == capacity && lines.Count == 1 && !text.EndsWith('\n');

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
        }

        var (droppedForSize, lineCut) = FitToCharacters(lines, maxChars, keepEnd: false, lengthKnown: !onlyLineIsPartial);
        var cutForSize = droppedForSize > 0 || lineCut is not null;
        more |= cutForSize;

        var builder = new StringBuilder();

        for (var i = 0; i < lines.Count; i++)
        {
            builder.Append(lines[i]).Append('\n');
        }

        if (lineCut is not null)
        {
            builder.Append(lineCut).Append('\n');
        }

        if (more)
        {
            builder.Append("... [truncated: showing the first ")
                .Append(Count(lines.Count, "line", "lines"))
                .Append(" of this step's log]")
                .Append('\n');
        }

        return new LogExcerpt
        {
            Text = builder.ToString(),
            Truncated = more,
            LinesShown = lines.Count,
            BytesShown = filled,
            TotalBytes = totalBytes,
            Hint = cutForSize
                ? "Only the start of the log is shown, as much of it as one call returns, so a larger maxLines "
                  + "shows no more. Omit mode to read the end, where a failing step usually reports why."
                : more
                    ? "Only the start of the log is shown. Raise maxLines, or omit mode to read the end, where a "
                      + "failing step usually reports why."
                    : null,
        };
    }

    /// <summary>
    /// Streams the whole log and keeps only the lines containing <paramref name="pattern"/>, with
    /// surrounding context.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="pattern"/> is matched as a literal, case-insensitive substring and never as a
    /// regular expression: the argument arrives from a model, and an unbounded backtracking pattern
    /// over a multi-megabyte log is a denial of service against the server that fetched it.
    /// </para>
    /// <para>
    /// Lines end at LF, CR or CRLF, as <see cref="StreamReader.ReadLineAsync(CancellationToken)"/>
    /// has them. Each is read up to <see cref="SearchedLineLength"/> characters, and a context line
    /// held for the next match is kept only up to the character budget: one longer than that cannot
    /// be shown anyway, and keeping it whole would make the memory the context costs depend on the log.
    /// </para>
    /// </remarks>
    internal static async Task<LogExcerpt> SearchAsync(
        Stream stream,
        string pattern,
        int contextLines,
        int maxLines,
        int maxChars,
        long? totalBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var lines = new LineReader(reader, SearchedLineLength);

        var before = contextLines > 0 ? new string[contextLines] : [];
        var buffered = 0;
        var beforeNext = 0;

        var builder = new StringBuilder();
        var emitted = 0;
        var matches = 0;
        var after = 0;
        var lineNumber = 0;
        var lastEmittedLine = 0;
        var bytes = 0L;
        var capped = false;
        var cappedBySize = false;
        var cutForSize = false;
        var matchesShown = 0;
        var searchedInPart = 0;
        var charBudget = (long) Math.Max(0, maxChars);

        while (await lines.ReadAsync(cancellationToken).ConfigureAwait(false) is { } next)
        {
            lineNumber++;
            bytes += next.Length + 1;

            var line = StripAnsi(next.Text);
            var readInPart = next.Length > next.Text.Length;
            var lineLength = readInPart ? next.Length : line.Length;
            var isMatch = line.Contains(pattern, StringComparison.OrdinalIgnoreCase);

            if (isMatch)
            {
                matches++;
            }
            else if (readInPart)
            {
                searchedInPart++;
            }

            // Counting continues past the cap so the marker can say how many matches there really
            // were — "50 of 312" is actionable in a way that "50, and possibly more" is not.
            if (capped)
            {
                continue;
            }

            if (isMatch)
            {
                var first = matchesShown == 0;

                // The first match is always shown, so when it and its context do not both fit, the
                // context gives way — visibly, as the same marker a gap between matches leaves.
                if (first && buffered > 0 && ContextCost(before, beforeNext, buffered) + line.Length + 1 > charBudget)
                {
                    builder.Append("... [").Append(Count(buffered, "line", "lines")).Append(" skipped]").Append('\n');
                    buffered = 0;
                    cutForSize = true;
                }

                var contextStart = lineNumber - buffered;

                if (lastEmittedLine != 0 && contextStart > lastEmittedLine + 1)
                {
                    var gap = "... [" + Count(contextStart - lastEmittedLine - 1, "line", "lines") + " skipped]";

                    if (!Fits(builder, gap, charBudget))
                    {
                        capped = cappedBySize = true;
                        continue;
                    }

                    builder.Append(gap).Append('\n');
                }

                for (var i = 0; i < buffered && !capped; i++)
                {
                    var context = before[(beforeNext - buffered + i + before.Length) % before.Length];

                    if (Fits(builder, context, charBudget))
                    {
                        builder.Append(context).Append('\n');
                        emitted++;
                    }
                    else
                    {
                        capped = cappedBySize = true;
                    }
                }

                buffered = 0;

                if (capped || (!first && !Fits(builder, line, charBudget)))
                {
                    capped = cappedBySize = true;
                    continue;
                }

                if (Fits(builder, line, charBudget))
                {
                    builder.Append(line).Append('\n');

                    // Only a budget larger than SearchedLineLength lets a line read in part fit.
                    if (readInPart)
                    {
                        builder.Append("... [line cut: the first ").Append(Characters(line.Length, lineLength))
                            .Append(" shown]").Append('\n');
                        cutForSize = true;
                    }
                }
                else
                {
                    var room = (int) Math.Max(1, charBudget - builder.Length - 1);
                    var cut = CutAround(line, pattern, room);

                    builder.Append(cut).Append('\n')
                        .Append("... [line cut: ").Append(Characters(cut.Length, lineLength))
                        .Append(" shown, around the match]").Append('\n');
                    cutForSize = true;
                }

                emitted++;
                matchesShown++;
                lastEmittedLine = lineNumber;
                after = contextLines;
            }
            else if (after > 0)
            {
                if (!Fits(builder, line, charBudget))
                {
                    capped = cappedBySize = true;
                    continue;
                }

                builder.Append(line).Append('\n');
                emitted++;
                lastEmittedLine = lineNumber;
                after--;
            }
            else if (before.Length > 0)
            {
                // Cut to one character over the budget, which still does not fit, so the context
                // behaves as the whole line would.
                before[beforeNext] = line.Length > charBudget ? line[..((int) charBudget + 1)] : line;
                beforeNext = beforeNext + 1 == before.Length ? 0 : beforeNext + 1;
                buffered = Math.Min(buffered + 1, before.Length);
            }

            if (emitted >= maxLines)
            {
                capped = true;
            }
        }

        if (capped)
        {
            builder.Append("... [truncated: ")
                .Append(Count(emitted, "line", "lines"))
                .Append(" shown of ")
                .Append(Count(matches, "match", "matches"))
                .Append(cappedBySize ? "; narrow pattern]" : "; narrow pattern or raise maxLines]")
                .Append('\n');
        }
        else if (matches == 0)
        {
            builder.Append("[no line of this step's log contains \"").Append(pattern).Append('"')
                .Append(searchedInPart > 0 ? " in the part searched]" : "]").Append('\n');
        }

        if (searchedInPart > 0)
        {
            builder.Append("... [").Append(Count(searchedInPart, "line", "lines"))
                .Append(" longer than ").Append(Characters(SearchedLineLength))
                .Append(searchedInPart == 1 ? " was" : " were")
                .Append(" searched in the first ").Append(Characters(SearchedLineLength)).Append(" only]")
                .Append('\n');
        }

        return new LogExcerpt
        {
            Text = builder.ToString(),
            Truncated = capped || cutForSize || searchedInPart > 0,
            LinesShown = emitted,
            BytesShown = bytes,
            TotalBytes = totalBytes ?? bytes,
            MatchCount = matches,
            Hint = (cappedBySize, cutForSize, capped, matches) switch
            {
                (true, _, _, _) =>
                    "More lines matched than one call returns, so a larger maxLines shows no more. Narrow pattern.",
                (_, true, _, _) =>
                    "Part of the output was cut to fit one call, as the markers in the text say, so a larger "
                    + "maxLines shows no more.",
                (_, _, true, _) => "More lines matched than were shown. Narrow pattern, or raise maxLines.",
                (_, _, _, 0) =>
                    "Nothing matched. Omit pattern to read the end of the log, which is where a failing step "
                    + "usually reports why.",
                _ => null,
            },
        };
    }

    /// <summary>
    /// Reads a log a line at a time, ending a line at LF, CR or CRLF as
    /// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/> does, but keeping at most
    /// <paramref name="limit"/> characters of each: a line longer than that costs no more memory than
    /// one that fits.
    /// </summary>
    private sealed class LineReader(TextReader reader, int limit)
    {
        private readonly char[] _buffer = new char[ReadChunk];
        private readonly StringBuilder _line = new();
        private int _position;
        private int _filled;
        private bool _skipLineFeed;

        /// <returns>
        /// The kept start of the next line and the length of all of it, or <see langword="null"/>
        /// at the end of the log.
        /// </returns>
        internal async ValueTask<(string Text, long Length)?> ReadAsync(CancellationToken cancellationToken)
        {
            _line.Clear();
            var length = 0L;
            var started = false;

            while (true)
            {
                if (_position == _filled)
                {
                    _filled = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    _position = 0;

                    if (_filled == 0)
                    {
                        return started ? Finish(length) : null;
                    }
                }

                // The LF of a CRLF that arrived in the next read.
                if (_skipLineFeed)
                {
                    _skipLineFeed = false;

                    if (_buffer[_position] == '\n')
                    {
                        _position++;
                        continue;
                    }
                }

                started = true;

                var rest = _buffer.AsSpan(_position, _filled - _position);
                var end = rest.IndexOfAny('\r', '\n');
                var segment = end < 0 ? rest : rest[..end];

                _ = _line.Append(segment[..Math.Min(segment.Length, Math.Max(0, limit - _line.Length))]);
                length += segment.Length;

                if (end < 0)
                {
                    _position = _filled;
                    continue;
                }

                _skipLineFeed = rest[end] == '\r';
                _position += end + 1;

                return Finish(length);
            }
        }

        private (string Text, long Length) Finish(long length)
        {
            // A line cut at the limit is not left ending in half a character.
            if (length > _line.Length && _line.Length > 0 && char.IsHighSurrogate(_line[^1]))
            {
                _line.Length--;
            }

            return (_line.ToString(), length);
        }
    }

    /// <summary>Removes ANSI escape sequences.</summary>
    /// <remarks>
    /// Build tools colour their output, and a log full of <c>ESC[1;31m</c> spends the model's
    /// context on bytes it cannot act on. Hand-scanned rather than matched with a regular
    /// expression: it runs over every line of every log, and it keeps
    /// <c>System.Text.RegularExpressions</c> out of an AOT binary that has no other use for it.
    /// </remarks>
    internal static string StripAnsi(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.IndexOf(Escape) < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != Escape || i + 1 >= value.Length)
            {
                builder.Append(value[i]);
                continue;
            }

            var next = value[i + 1];

            if (next == '[')
            {
                // CSI: ESC [ parameter bytes (0x30-0x3F) intermediates (0x20-0x2F) final (0x40-0x7E).
                var j = i + 2;

                while (j < value.Length && value[j] is >= ' ' and <= '?')
                {
                    j++;
                }

                if (j < value.Length && value[j] is >= '@' and <= '~')
                {
                    i = j;
                    continue;
                }

                // Unterminated: not an escape sequence after all, so keep the character as it is.
                builder.Append(value[i]);
                continue;
            }

            if (next == ']')
            {
                // OSC: ESC ] … terminated by BEL or by ESC \.
                var j = i + 2;

                while (j < value.Length)
                {
                    if (value[j] == '\a')
                    {
                        break;
                    }

                    if (value[j] == Escape && j + 1 < value.Length && value[j + 1] == '\\')
                    {
                        j++;
                        break;
                    }

                    j++;
                }

                i = Math.Min(j, value.Length - 1);
                continue;
            }

            // A two-character escape (ESC c, ESC =, …). Drop both.
            i++;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Drops whole lines from one end of <paramref name="lines"/> until the rest, each line with its
    /// newline, fits in <paramref name="maxChars"/> — but never the last one standing, which is cut
    /// inside instead.
    /// </summary>
    /// <param name="lines">The lines, cut in place.</param>
    /// <param name="maxChars">The character budget. Negative is treated as zero.</param>
    /// <param name="keepEnd">Keep the last lines (a tail) rather than the first.</param>
    /// <param name="lengthKnown">
    /// Whether the line that may be cut is whole, so that its marker can say how long it was.
    /// </param>
    /// <returns>How many lines were dropped, and the marker for a line that was cut, if one was.</returns>
    private static (int Dropped, string? LineCut) FitToCharacters(
        List<string> lines,
        int maxChars,
        bool keepEnd,
        bool lengthKnown)
    {
        var budget = (long) Math.Max(0, maxChars);
        var spent = 0L;
        var kept = 0;

        while (kept < lines.Count)
        {
            var line = keepEnd ? lines[lines.Count - 1 - kept] : lines[kept];

            if (spent + line.Length + 1 > budget)
            {
                break;
            }

            spent += line.Length + 1;
            kept++;
        }

        if (kept == 0 && lines.Count > 0)
        {
            var line = keepEnd ? lines[^1] : lines[0];
            var room = (int) Math.Max(1, budget - 1);
            var cut = keepEnd ? Slice(line, line.Length - room, room) : Slice(line, 0, room);
            var shown = lengthKnown ? Characters(cut.Length, line.Length) : Characters(cut.Length);
            var dropped = lines.Count - 1;

            lines.Clear();
            lines.Add(cut);

            return (dropped, "... [line cut: the " + (keepEnd ? "last " : "first ") + shown + " shown]");
        }

        var removed = lines.Count - kept;

        if (removed > 0)
        {
            lines.RemoveRange(keepEnd ? 0 : kept, removed);
        }

        return (removed, null);
    }

    /// <summary>
    /// The <paramref name="room"/> characters of <paramref name="line"/> centred on the first
    /// occurrence of <paramref name="pattern"/>, so that a search hit stays visible however far into
    /// a long line it is.
    /// </summary>
    private static string CutAround(string line, string pattern, int room)
    {
        var hit = Math.Max(0, line.IndexOf(pattern, StringComparison.OrdinalIgnoreCase));
        var start = Math.Clamp(hit - ((room - pattern.Length) / 2), 0, Math.Max(0, line.Length - room));

        return Slice(line, start, room);
    }

    /// <summary>
    /// <paramref name="length"/> characters of <paramref name="line"/> from <paramref name="start"/>,
    /// moved inward rather than splitting a surrogate pair: half a character is not text, and the
    /// encoder would write it as an escape.
    /// </summary>
    internal static string Slice(string line, int start, int length)
    {
        start = Math.Clamp(start, 0, line.Length);
        var end = Math.Min(line.Length, start + Math.Max(0, length));

        if (start > 0 && start < end && char.IsLowSurrogate(line[start]))
        {
            start++;
        }

        if (end < line.Length && end > start && char.IsHighSurrogate(line[end - 1]))
        {
            end--;
        }

        return line[start..end];
    }

    /// <summary>What the context lines held back for the next match cost against the budget.</summary>
    private static long ContextCost(string[] before, int beforeNext, int buffered)
    {
        var cost = 0L;

        for (var i = 0; i < buffered; i++)
        {
            cost += before[(beforeNext - buffered + i + before.Length) % before.Length].Length + 1;
        }

        return cost;
    }

    /// <summary>Whether <paramref name="line"/> and its newline still fit in <paramref name="budget"/>.</summary>
    private static bool Fits(StringBuilder builder, string line, long budget) =>
        builder.Length + line.Length + 1 <= budget;

    /// <summary>"40,000 characters", for a line-cut marker whose whole length is unknown.</summary>
    private static string Characters(int shown) =>
        string.Create(CultureInfo.InvariantCulture, $"{shown:N0} characters");

    /// <summary>"40,000 of 250,000 characters", for a line-cut marker.</summary>
    private static string Characters(int shown, long total) =>
        string.Create(CultureInfo.InvariantCulture, $"{shown:N0} of {total:N0} characters");

    /// <summary>Splits on LF, tolerating CRLF, and drops the empty tail a trailing newline leaves.</summary>
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
            {
                continue;
            }

            var end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            lines.Add(text[start..end]);
            start = i + 1;
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }

    /// <summary>
    /// "1 line" / "1,234 lines". The plural is spelled out rather than derived, because the nouns
    /// this is called with do not all take a bare "s" — "matchs" is how a marker stops reading like
    /// a sentence someone wrote.
    /// </summary>
    private static string Count(int value, string singular, string plural) =>
        value == 1
            ? string.Create(CultureInfo.InvariantCulture, $"1 {singular}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:N0} {plural}");

    private static string Bytes(long value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value:N0} bytes");
}
