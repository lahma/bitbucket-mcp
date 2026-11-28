using System.Text;

using Bitbucket.Mcp.Pipelines;


namespace Bitbucket.Mcp.Tests.Pipelines;

/// <summary>
/// The log reducers, driven straight off a <see cref="MemoryStream"/>. Nothing here touches HTTP:
/// the byte ring, the partial-line rule and every marker string are decidable without a transport,
/// and they are the only genuinely novel logic in the pipeline surface.
/// </summary>
public sealed class LogReducerTests
{
    private const string Esc = "\u001b";

    /// <summary>A character budget no test log comes near, for the tests about the other budgets.</summary>
    private const int NoCharacterBudget = int.MaxValue;

    [Test]
    public async Task TailKeepsTheLastLinesWhenTheWholeLogFitsTheRing()
    {
        using var stream = Stream("alpha\nbravo\ncharlie\ndelta\n");

        var excerpt = await LogReducer.TailAsync(
            stream,
            maxLines: 2, maxChars: NoCharacterBudget,
            byteBudget: 4096,
            rangeStart: 0,
            totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(2));
        Assert.That(excerpt.Text, Does.Contain("charlie"));
        Assert.That(excerpt.Text, Does.Contain("delta"));
        Assert.That(excerpt.Text, Does.Not.Contain("alpha"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Is.Not.Null);
    }

    [Test]
    public async Task TailOfAShortLogIsNotReportedAsTruncated()
    {
        using var stream = Stream("only\ntwo\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 50, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Truncated, Is.False);
        Assert.That(excerpt.Hint, Is.Null);
        Assert.That(excerpt.LinesShown, Is.EqualTo(2));
        Assert.That(excerpt.TotalBytes, Is.EqualTo(9));
    }

    /// <summary>
    /// The 200 path: storage ignored <c>Range</c> and sent the whole log. The ring must still bound
    /// memory and still yield the tail — this is the branch a very large log actually takes.
    /// </summary>
    [Test]
    public async Task TailStreamsALogFarLargerThanTheRingAndStillEndsAtTheEnd()
    {
        var builder = new StringBuilder();

        for (var i = 0; i < 20_000; i++)
        {
            builder.Append("line ").Append(i).Append('\n');
        }

        using var stream = Stream(builder.ToString());

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 3, maxChars: NoCharacterBudget, byteBudget: 512, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(3));
        Assert.That(excerpt.Text, Does.Contain("line 19999"));
        Assert.That(excerpt.Text, Does.Not.Contain("line 0\n"));
        Assert.That(excerpt.Truncated, Is.True);

        // The ring is the memory bound, and the reported total is the whole stream.
        Assert.That(excerpt.BytesShown, Is.EqualTo(512));
        Assert.That(excerpt.TotalBytes, Is.EqualTo(builder.Length));
    }

    /// <summary>
    /// A ranged read starts mid-line, so the first line is half a line. Reporting it whole is how a
    /// model ends up diagnosing a build from a fragment.
    /// </summary>
    [Test]
    public async Task TailDropsThePartialFirstLineOfARangedRead()
    {
        using var stream = Stream("dle of a cut line\nsecond\nthird\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 50, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 900, totalBytes: 1000,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Text, Does.Not.Contain("dle of a cut line"));
        Assert.That(excerpt.Text, Does.Contain("second"));
        Assert.That(excerpt.LinesShown, Is.EqualTo(2));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.TotalBytes, Is.EqualTo(1000));
    }

    [Test]
    public async Task TailMarkerQuantifiesWhatWasLeftOut()
    {
        using var stream = Stream("one\ntwo\nthree\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 1, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 0, totalBytes: 14,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Text, Does.Contain("showing the last 1 line"));
        Assert.That(excerpt.Text, Does.Contain("14 bytes"));
    }

    [Test]
    public async Task HeadKeepsTheStartAndSaysSo()
    {
        using var stream = Stream("first\nsecond\nthird\nfourth\n");

        var excerpt = await LogReducer.HeadAsync(
            stream, maxLines: 2, maxChars: NoCharacterBudget, byteBudget: 4096, totalBytes: null, TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(2));
        Assert.That(excerpt.Text, Does.Contain("first"));
        Assert.That(excerpt.Text, Does.Not.Contain("third"));
        Assert.That(excerpt.Text, Does.Contain("showing the first 2 lines"));
        Assert.That(excerpt.Truncated, Is.True);
    }

    [Test]
    public async Task SearchEmitsMatchesWithContextOnEitherSide()
    {
        using var stream = Stream("a\nb\nBOOM here\nd\ne\n");

        var excerpt = await LogReducer.SearchAsync(
            stream, "boom", contextLines: 1, maxLines: 100, maxChars: NoCharacterBudget, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.MatchCount, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.Contain("b\n"));
        Assert.That(excerpt.Text, Does.Contain("BOOM here"));
        Assert.That(excerpt.Text, Does.Contain("d\n"));
        Assert.That(excerpt.Text, Does.Not.Contain("\ne\n"));
        Assert.That(excerpt.Truncated, Is.False);
    }

    [Test]
    public async Task SearchSeparatesNonAdjacentBlocksWithASkippedMarker()
    {
        var builder = new StringBuilder("ERROR one\n");

        for (var i = 0; i < 50; i++)
        {
            builder.Append("filler ").Append(i).Append('\n');
        }

        builder.Append("ERROR two\n");

        using var stream = Stream(builder.ToString());

        var excerpt = await LogReducer.SearchAsync(
            stream, "ERROR", contextLines: 0, maxLines: 100, maxChars: NoCharacterBudget, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.MatchCount, Is.EqualTo(2));
        Assert.That(excerpt.Text, Does.Contain("50 lines skipped"));
    }

    /// <summary>
    /// Counting continues past the cap so the marker can say how many matches there really were —
    /// "3 of 40" tells the caller to narrow the pattern; "3, and possibly more" does not.
    /// </summary>
    [Test]
    public async Task SearchCapsTheOutputButStillCountsEveryMatch()
    {
        var builder = new StringBuilder();

        for (var i = 0; i < 40; i++)
        {
            builder.Append("ERROR ").Append(i).Append('\n');
        }

        using var stream = Stream(builder.ToString());

        var excerpt = await LogReducer.SearchAsync(
            stream, "ERROR", contextLines: 0, maxLines: 3, maxChars: NoCharacterBudget, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.LinesShown, Is.EqualTo(3));
        Assert.That(excerpt.MatchCount, Is.EqualTo(40));
        Assert.That(excerpt.Text, Does.Contain("3 lines shown of 40 matches"));
    }

    [Test]
    public async Task SearchThatMatchesNothingSaysSoAndPointsAtTheTail()
    {
        using var stream = Stream("nothing to see\nhere at all\n");

        var excerpt = await LogReducer.SearchAsync(
            stream, "kaboom", contextLines: 2, maxLines: 100, maxChars: NoCharacterBudget, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.MatchCount, Is.EqualTo(0));
        Assert.That(excerpt.Truncated, Is.False);
        Assert.That(excerpt.Text, Does.Contain("no line of this step's log contains \"kaboom\""));
        Assert.That(excerpt.Hint!, Does.Contain("Omit pattern"));
    }

    /// <summary>
    /// A regex-shaped pattern is matched literally. This is the guarantee that keeps a
    /// model-supplied pattern from being an unbounded-backtracking denial of service.
    /// </summary>
    [Test]
    public async Task SearchTreatsThePatternAsALiteralSubstring()
    {
        using var stream = Stream("plain text\na+b+c\n");

        var excerpt = await LogReducer.SearchAsync(
            stream, "a+b+", contextLines: 0, maxLines: 100, maxChars: NoCharacterBudget, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.MatchCount, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.Contain("a+b+c"));
    }

    [TestCase(Esc + "[1;31mERROR" + Esc + "[0m", "ERROR")]
    [TestCase(Esc + "[0m", "")]
    [TestCase("no escapes here", "no escapes here")]
    [TestCase(Esc + "]0;window title\aafter", "after")]
    [TestCase("keep " + Esc + "[32mgreen" + Esc + "[39m text", "keep green text")]
    public void AnsiSequencesAreStripped(string input, string expected) =>
        Assert.That(LogReducer.StripAnsi(input), Is.EqualTo(expected));

    /// <summary>An unterminated escape is not a sequence, so it survives rather than eating the line.</summary>
    [Test]
    public void AnUnterminatedEscapeIsLeftAlone() =>
        Assert.That(LogReducer.StripAnsi(Esc + "[1;31"), Is.EqualTo(Esc + "[1;31"));

    [Test]
    public async Task ColouredOutputIsStrippedOnTheWayThroughTheTail()
    {
        using var stream = Stream(Esc + "[1;31mERROR: build failed" + Esc + "[0m\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Text, Is.EqualTo("ERROR: build failed\n"));
    }

    [Test]
    public async Task CarriageReturnsAreNotKeptAsPartOfTheLine()
    {
        using var stream = Stream("alpha\r\nbravo\r\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Text, Is.EqualTo("alpha\nbravo\n"));
    }

    [Test]
    public async Task AnEmptyLogIsNotAnError()
    {
        using var stream = Stream(string.Empty);

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: NoCharacterBudget, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.Truncated, Is.False);
        Assert.That(excerpt.LinesShown, Is.EqualTo(0));
        Assert.That(excerpt.Text, Is.Empty);
    }

    /// <summary>
    /// The character budget keeps the end: lines drop off the front until the rest fits. The hint
    /// says a larger maxLines would not help, because the cut is the response's size, not its count.
    /// </summary>
    [Test]
    public async Task TailKeepsOnlyAsMuchOfTheEndAsTheCharacterBudgetHolds()
    {
        using var stream = Stream(NumberedLines(50));

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 100, maxChars: 40, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        // "line 45\n" … "line 49\n": five lines of eight characters each.
        Assert.That(excerpt.LinesShown, Is.EqualTo(5));
        Assert.That(excerpt.Text, Does.EndWith("line 45\nline 46\nline 47\nline 48\nline 49\n"));
        Assert.That(excerpt.Text, Does.Not.Contain("line 44"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    [Test]
    public async Task HeadKeepsOnlyAsMuchOfTheStartAsTheCharacterBudgetHolds()
    {
        using var stream = Stream(NumberedLines(50));

        var excerpt = await LogReducer.HeadAsync(
            stream, maxLines: 100, maxChars: 40, byteBudget: 4096, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(5));
        Assert.That(excerpt.Text, Does.StartWith("line 00\nline 01\nline 02\nline 03\nline 04\n"));
        Assert.That(excerpt.Text, Does.Not.Contain("line 05"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    /// <summary>
    /// A search that matches every line is cut by size, and its marker tells the caller to narrow
    /// the pattern — not to raise maxLines, which would return the same text.
    /// </summary>
    [Test]
    public async Task SearchStopsAtTheCharacterBudgetAndStillCountsEveryMatch()
    {
        using var stream = Stream(NumberedLines(50));

        var excerpt = await LogReducer.SearchAsync(
            stream, "line", contextLines: 0, maxLines: 100, maxChars: 40, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(5));
        Assert.That(excerpt.MatchCount, Is.EqualTo(50));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Text, Does.Contain("[truncated: 5 lines shown of 50 matches; narrow pattern]"));
        Assert.That(excerpt.Text, Does.Not.Contain("raise maxLines"));
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    /// <summary>
    /// A last line longer than the whole budget — a minified bundle, a JSON dump — is cut inside, its
    /// end kept, rather than dropped: a tail with nothing in it answers "why did the build fail?"
    /// with nothing, and before the character budget that line came back whole.
    /// </summary>
    [Test]
    public async Task TailCutsALastLineLongerThanTheBudgetInsteadOfDroppingIt()
    {
        var huge = new string('a', 100) + "END";
        using var stream = Stream("short\n" + huge + "\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: 40, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.Contain("... [line cut: the last 39 of 103 characters shown]\n" + huge[^39..] + "\n"));
        Assert.That(excerpt.Text, Does.EndWith("END\n"));
        Assert.That(excerpt.Text, Does.Not.Contain("short"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    /// <summary>
    /// A log that is one line longer than the ring still has an end. The ring holds only the tail of
    /// that line, which used to be dropped as a partial first line and left the result empty.
    /// </summary>
    [Test]
    public async Task TailKeepsTheOnlyLineWhenItIsLongerThanTheRing()
    {
        using var stream = Stream(new string('x', 10_000) + "FAILED\n");

        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: NoCharacterBudget, byteBudget: 512, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        // 512 bytes of ring: 505 x's, FAILED and the newline. The line's full length is unknown.
        Assert.That(excerpt.LinesShown, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.Contain("... [line cut: the last 511 characters shown]\n"));
        Assert.That(excerpt.Text, Does.EndWith("FAILED\n"));
        Assert.That(excerpt.Truncated, Is.True);
    }

    [Test]
    public async Task HeadCutsAFirstLineLongerThanTheBudgetInsteadOfDroppingIt()
    {
        var huge = "BEGIN" + new string('a', 100);
        using var stream = Stream(huge + "\nnext\n");

        var excerpt = await LogReducer.HeadAsync(
            stream, maxLines: 10, maxChars: 40, byteBudget: 4096, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.StartWith(huge[..39] + "\n... [line cut: the first 39 of 105 characters shown]\n"));
        Assert.That(excerpt.Text, Does.Not.Contain("next"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    /// <summary>
    /// A search never reports matches it shows none of. The first match is cut around the hit, so
    /// the matched text stays in view however deep into the line it sits.
    /// </summary>
    [Test]
    public async Task SearchShowsTheFirstMatchCutAroundTheHitWhenItIsLongerThanTheBudget()
    {
        var huge = new string('x', 200) + "ERROR here" + new string('y', 200);
        using var stream = Stream("quiet\n" + huge + "\nERROR two\n");

        var excerpt = await LogReducer.SearchAsync(
            stream, "error", contextLines: 0, maxLines: 100, maxChars: 40, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        // 39 characters (the budget less a newline) centred on the hit at 200: from 183.
        Assert.That(excerpt.MatchCount, Is.EqualTo(2));
        Assert.That(excerpt.LinesShown, Is.EqualTo(1));
        Assert.That(excerpt.Text, Does.StartWith(huge[183..222] + "\n... [line cut: 39 of 410 characters shown, around the match]\n"));
        Assert.That(excerpt.Text, Does.Contain("ERROR here"));
        Assert.That(excerpt.Text, Does.Contain("[truncated: 1 line shown of 2 matches; narrow pattern]"));
        Assert.That(excerpt.Truncated, Is.True);
    }

    /// <summary>
    /// When the first match and its context do not both fit, the context gives way, and says so with
    /// the marker a gap between matches leaves.
    /// </summary>
    [Test]
    public async Task TheFirstMatchsContextGivesWayToIt()
    {
        using var stream = Stream(new string('c', 100) + "\nERROR short\n");

        var excerpt = await LogReducer.SearchAsync(
            stream, "error", contextLines: 1, maxLines: 100, maxChars: 40, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(excerpt.LinesShown, Is.EqualTo(1));
        Assert.That(excerpt.Text, Is.EqualTo("... [1 line skipped]\nERROR short\n"));
        Assert.That(excerpt.Truncated, Is.True);
        Assert.That(excerpt.Hint, Does.Contain("maxLines shows no more"));
    }

    /// <summary>
    /// A cut lands between characters, never inside a surrogate pair: half an emoji is not text, and
    /// the encoder would write it out as an escape.
    /// </summary>
    [Test]
    public async Task ACutNeverSplitsASurrogatePair()
    {
        var emoji = char.ConvertFromUtf32(0x1F600);
        var huge = string.Concat(Enumerable.Repeat(emoji, 50)) + "END";
        using var stream = Stream(huge + "\n");

        // Room for 38 characters would start the cut on the low half of a pair, at 65.
        var excerpt = await LogReducer.TailAsync(
            stream, maxLines: 10, maxChars: 39, byteBudget: 4096, rangeStart: 0, totalBytes: null,
            TestContext.CurrentContext.CancellationToken);

        var line = excerpt.Text.Split('\n')[^2];

        Assert.That(char.IsLowSurrogate(line[0]), Is.False);
        Assert.That(line, Is.EqualTo(huge[66..]));
        Assert.That(excerpt.Text, Does.Contain("[line cut: the last 37 of 103 characters shown]"));
    }

    /// <summary>"line 00\n" to "line NN\n", eight characters a line.</summary>
    private static string NumberedLines(int count)
    {
        var builder = new StringBuilder();

        for (var i = 0; i < count; i++)
        {
            builder.Append("line ").Append(i.ToString("00", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }

        return builder.ToString();
    }

    private static MemoryStream Stream(string content) => new(Encoding.UTF8.GetBytes(content));
}
