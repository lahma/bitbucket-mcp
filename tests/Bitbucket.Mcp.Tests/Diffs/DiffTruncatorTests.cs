using System.Globalization;

using Bitbucket.Mcp.Diffs;


namespace Bitbucket.Mcp.Tests.Diffs;

/// <summary>
/// Budget arithmetic and marker text of <see cref="DiffTruncator"/>.
/// </summary>
/// <remarks>
/// Body-line counts of <c>Fixtures/diff-multi-file.diff</c>, counted by hand from the fixture (a
/// file's body starts at its first <c>@@</c> or binary notice; headers are neither counted nor
/// truncated):
/// <code>
/// files[0] "(unknown)"          preamble, no body                   0
/// files[1] src/Calculator.cs    2 hunk headers + 15 content lines   17
/// files[2] docs/new notes.md    1 hunk header  +  4 content lines    5
/// files[3] scripts/legacy.sh    1 hunk header  +  3 removed lines    4
/// files[4] src/Version.txt      1 hunk header  +  2 added + "\ No"   4
/// files[5] assets/logo.png      1 binary notice                      1
/// files[6] assets/icon.ico      1 binary notice                      1
///                                                          total    32
/// </code>
/// </remarks>
public sealed class DiffTruncatorTests
{
    /// <summary>A character budget no fixture comes near, for the tests about the line budgets.</summary>
    private const int NoCharacterBudget = int.MaxValue;

    [Test]
    public void NullFileListIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => DiffTruncator.Truncate(null!, 400, 4000, NoCharacterBudget));

    [Test]
    public void EmptyDiffRendersToNothingAtAll()
    {
        var result = DiffTruncator.Truncate([], 400, 4000, NoCharacterBudget);

        Assert.That(result.Text, Is.EqualTo(string.Empty));
        Assert.That(result.Truncated, Is.False);
        Assert.That(result.FilesShown, Is.EqualTo(0));
        Assert.That(result.FilesTotal, Is.EqualTo(0));
        Assert.That(result.LinesShown, Is.EqualTo(0));
        Assert.That(result.FilesOmittedNotice, Is.Null);
        Assert.That(result.Files, Is.Empty);
    }

    [Test]
    public void GenerousBudgetsReproduceTheDiffVerbatimWithNoMarkers()
    {
        var raw = DiffFixtures.Read(DiffFixtures.MultiFile);
        var result = DiffTruncator.Truncate(UnifiedDiffParser.Split(raw), 1000, 10000, NoCharacterBudget);

        Assert.That(result.Truncated, Is.False);
        Assert.That(result.FilesShown, Is.EqualTo(7));
        Assert.That(result.FilesTotal, Is.EqualTo(7));
        Assert.That(result.LinesShown, Is.EqualTo(32)); // see the table in the class remarks
        Assert.That(result.FilesOmittedNotice, Is.Null);
        Assert.That(CountOccurrences(result.Text, "[truncated:"), Is.EqualTo(0));

        // Nothing is dropped and nothing is reordered: the rendering is the fixture itself, minus
        // only its trailing newline (files are joined with, not terminated by, a newline).
        Assert.That(result.Text, Is.EqualTo(raw[..^1]));
    }

    /// <summary>
    /// The one place the per-file marker is spelled out character for character. 4201 body lines
    /// (one <c>@@</c> header + 4200 added lines), capped at 400; the suggested re-run limit is the
    /// smallest multiple of 100 that would fit the whole file, so ceil(4201/100)*100 = 4300.
    /// </summary>
    [Test]
    public void PerFileMarkerTextIsExact()
    {
        var files = DiffFixtures.Split(DiffFixtures.LargeFile);
        var result = DiffTruncator.Truncate(files, 400, 4000, NoCharacterBudget);

        var file = Expect.Single(result.Files);

        Assert.That(file.Truncated, Is.True);
        Assert.That(file.LinesShown, Is.EqualTo(400));
        Assert.That(file.LinesTotal, Is.EqualTo(4201));
        Assert.That(file.Path, Is.EqualTo("src/Generated/BigTable.cs"));
        Assert.That(file.Status, Is.EqualTo(DiffFileStatus.Added));

        Assert.That(LastLine(file.Text), Is.EqualTo("… [truncated: 400 of 4201 lines shown for src/Generated/BigTable.cs — re-run getPullRequestDiff with paths=[\"src/Generated/BigTable.cs\"] and maxLinesPerFile=4300]"));

        // Exactly one marker, for exactly the one file that was cut.
        Assert.That(CountOccurrences(file.Text, "[truncated:"), Is.EqualTo(1));
        Assert.That(CountOccurrences(result.Text, "[truncated:"), Is.EqualTo(1));

        Assert.That(result.Truncated, Is.True);
        Assert.That(result.LinesShown, Is.EqualTo(400));
        Assert.That(result.FilesShown, Is.EqualTo(1));
        Assert.That(result.FilesTotal, Is.EqualTo(1));
        Assert.That(result.FilesOmittedNotice, Is.Null); // every file was emitted; only its tail was cut
    }

    [Test]
    public void HeadersAreExemptFromTheBudgetAndFromTruncation()
    {
        var calculator = DiffFixtures.Split(DiffFixtures.MultiFile)[1];
        var result = DiffTruncator.Truncate([calculator], 0, 4000, NoCharacterBudget);

        var file = Expect.Single(result.Files);
        var lines = file.Text.Split('\n');

        // 4 header lines survive a zero-line budget, followed by the marker and nothing else.
        Assert.That(lines.Length, Is.EqualTo(5));
        Assert.That(lines[..4], Is.EqualTo(calculator.Header.ToArray()));
        Assert.That(lines[4], Is.EqualTo(ExpectedFileMarker("src/Calculator.cs", 0, 17, 100)));
        Assert.That(result.LinesShown, Is.EqualTo(0));
        Assert.That(file.LinesShown, Is.EqualTo(0));
        Assert.That(file.LinesTotal, Is.EqualTo(17));
    }

    /// <summary>
    /// The response budget cut the only file, so no re-run of this tool can show more of it, and the
    /// marker says so. Suggesting a larger maxLinesPerFile here would send the caller round in a
    /// loop: the same call, the same 4000 lines, the same suggestion.
    /// </summary>
    [Test]
    public void GlobalBudgetAlsoCutsInsideAFile()
    {
        // Per-file budget 5000 would fit all 4201 lines; the 4000-line response budget does not.
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.LargeFile), 5000, 4000, NoCharacterBudget);

        var file = Expect.Single(result.Files);

        Assert.That(file.Truncated, Is.True);
        Assert.That(file.LinesShown, Is.EqualTo(4000));
        Assert.That(result.LinesShown, Is.EqualTo(4000));
        Assert.That(LastLine(file.Text), Is.EqualTo(ExpectedLimitMarker("src/Generated/BigTable.cs", 4000, 4201, "4000 lines")));
    }

    /// <summary>
    /// The character budget is filled line by line and never overshot by a body line: the cut lands
    /// where the next line would no longer fit. A line costs its length plus its newline, and the
    /// header is paid for like any other line — the budget is the size of the text.
    /// </summary>
    [Test]
    public void CharacterBudgetCutsAtTheLastLineThatFits()
    {
        const int Budget = 2_000;
        var file = DiffFixtures.Split(DiffFixtures.LargeFile)[0];

        var result = DiffTruncator.Truncate([file], 5000, 5000, Budget);

        var shown = Expect.Single(result.Files);
        var spent = shown.Text[..shown.Text.LastIndexOf('\n')].Length + 1;

        Assert.That(shown.Truncated, Is.True);
        Assert.That(shown.LinesShown, Is.GreaterThan(0));
        Assert.That(spent, Is.LessThanOrEqualTo(Budget));
        Assert.That(spent + file.Body[shown.LinesShown].Length + 1, Is.GreaterThan(Budget));
        Assert.That(result.LinesShown, Is.EqualTo(shown.LinesShown));
    }

    [Test]
    public void ACharacterBudgetCutInTheOnlyFileSaysARerunShowsNoMore()
    {
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.LargeFile), 5000, 5000, 2_000);

        var file = Expect.Single(result.Files);

        Assert.That(LastLine(file.Text), Is.EqualTo(ExpectedLimitMarker("src/Generated/BigTable.cs", file.LinesShown, 4201, "2000 characters")));
        Assert.That(CountOccurrences(result.Text, "[truncated:"), Is.EqualTo(1));
        Assert.That(result.Truncated, Is.True);
        Assert.That(result.FilesOmittedNotice, Is.Null);
    }

    /// <summary>
    /// A file that shared the response with others gets the room back on its own, so its marker
    /// sends it to a re-run with just its path — the same continuation as a per-file cut.
    /// </summary>
    [Test]
    public void ALaterFileCutByTheCharacterBudgetIsSentToARerunOnItsOwn()
    {
        var files = DiffFixtures.Split(DiffFixtures.MultiFile);

        // Room for files[0] and files[1] whole, then files[2]'s header and one of its body lines.
        var budget = Cost(files[0]) + Cost(files[1]) + Cost(files[2].Header) + files[2].Body[0].Length + 1;

        var result = DiffTruncator.Truncate(files, 100, 4000, budget);

        Assert.That(result.Files[1].Truncated, Is.False);
        Assert.That(result.Files[2].Truncated, Is.True);
        Assert.That(result.Files[2].LinesShown, Is.EqualTo(1));
        Assert.That(LastLine(result.Files[2].Text), Is.EqualTo(ExpectedFileMarker("docs/new notes.md", 1, 5, 100)));

        // Nothing is left for files[3], not even its header.
        Assert.That(result.FilesShown, Is.EqualTo(3));
        Assert.That(result.FilesOmittedNotice, Is.EqualTo("… [truncated: 3 of 7 files shown — re-run getPullRequestDiff with mode=\"diffstat\" to list all files, then request specific paths]"));
    }

    /// <summary>
    /// Headers are never cut, so a file whose header no longer fits is not started: it is left to
    /// the files marker whole rather than shown as a header with nothing under it.
    /// </summary>
    [Test]
    public void AFileWhoseHeaderDoesNotFitIsLeftToTheFilesMarker()
    {
        var files = DiffFixtures.Split(DiffFixtures.MultiFile);
        var budget = Cost(files[0]) + Cost(files[1]) + Cost(files[2].Header) - 1;

        var result = DiffTruncator.Truncate(files, 100, 4000, budget);

        Assert.That(result.FilesShown, Is.EqualTo(2));
        Assert.That(result.Files[1].Truncated, Is.False);
        Assert.That(result.LinesShown, Is.EqualTo(17));
        Assert.That(result.FilesOmittedNotice, Is.EqualTo("… [truncated: 2 of 7 files shown — re-run getPullRequestDiff with mode=\"diffstat\" to list all files, then request specific paths]"));
    }

    /// <summary>
    /// The first file is always started, whatever the budget: a response with no file in it would
    /// send the caller back to diffstat, and from there to the same call, for ever.
    /// </summary>
    [Test]
    public void TheFirstFileIsShownEvenWhenItsHeaderAloneIsOverTheCharacterBudget()
    {
        var file = DiffFixtures.Split(DiffFixtures.LargeFile)[0];

        var result = DiffTruncator.Truncate([file], 400, 4000, 10);

        var shown = Expect.Single(result.Files);

        Assert.That(shown.Text.Split('\n')[..^1], Is.EqualTo(file.Header.ToArray()));
        Assert.That(shown.LinesShown, Is.EqualTo(0));
        Assert.That(LastLine(shown.Text), Is.EqualTo(ExpectedLimitMarker("src/Generated/BigTable.cs", 0, 4201, "10 characters")));
    }

    /// <summary>
    /// The one place the whole-response marker is spelled out character for character.
    /// </summary>
    /// <remarks>
    /// With a 20-line response budget over the multi-file fixture: files[0] spends 0 (no body),
    /// files[1] spends all 17 of its lines, files[2] gets the remaining 3 of its 5 and is cut, and
    /// the budget is gone before files[3] — so 3 of 7 files are shown and 20 lines emitted.
    /// </remarks>
    [Test]
    public void GlobalMarkerTextIsExactWhenFilesAreDroppedEntirely()
    {
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.MultiFile), 100, 20, NoCharacterBudget);

        Assert.That(result.Truncated, Is.True);
        Assert.That(result.FilesShown, Is.EqualTo(3));
        Assert.That(result.FilesTotal, Is.EqualTo(7));
        Assert.That(result.LinesShown, Is.EqualTo(20));
        Assert.That(result.Files.Count, Is.EqualTo(3));

        Assert.That(result.FilesOmittedNotice, Is.EqualTo("… [truncated: 3 of 7 files shown — re-run getPullRequestDiff with mode=\"diffstat\" to list all files, then request specific paths]"));
        Assert.That(LastLine(result.Text), Is.EqualTo(result.FilesOmittedNotice));
    }

    [Test]
    public void OnlyTheCutFileCarriesAMarkerAndItCarriesExactlyOne()
    {
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.MultiFile), 100, 20, NoCharacterBudget);

        Assert.That(result.Files[0].Truncated, Is.False); // preamble: no body to cut
        Assert.That(CountOccurrences(result.Files[0].Text, "[truncated:"), Is.EqualTo(0));

        Assert.That(result.Files[1].Truncated, Is.False); // all 17 lines fitted
        Assert.That(result.Files[1].LinesShown, Is.EqualTo(17));
        Assert.That(CountOccurrences(result.Files[1].Text, "[truncated:"), Is.EqualTo(0));

        Assert.That(result.Files[2].Truncated, Is.True);
        Assert.That(result.Files[2].LinesShown, Is.EqualTo(3));
        Assert.That(result.Files[2].LinesTotal, Is.EqualTo(5));
        Assert.That(CountOccurrences(result.Files[2].Text, "[truncated:"), Is.EqualTo(1));
        Assert.That(LastLine(result.Files[2].Text), Is.EqualTo(ExpectedFileMarker("docs/new notes.md", 3, 5, 100)));

        // One per-file marker plus the one whole-response notice, and no others.
        Assert.That(CountOccurrences(result.Text, "[truncated:"), Is.EqualTo(2));
    }

    [Test]
    public void TextIsTheFileTextsAndTheNoticeJoinedByNewlines()
    {
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.MultiFile), 100, 20, NoCharacterBudget);

        var parts = result.Files.Select(static file => file.Text).ToList();

        Assert.That(result.FilesOmittedNotice, Is.Not.Null);
        parts.Add(result.FilesOmittedNotice);

        Assert.That(result.Text, Is.EqualTo(string.Join('\n', parts)));
    }

    [Test]
    public void BinaryPatchBodyIsTruncatedLikeAnyOtherBody()
    {
        // The "GIT binary patch" line and its 304 followers are body, so the cap reaches them.
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.BinaryPatch), 50, 4000, NoCharacterBudget);

        var file = Expect.Single(result.Files);

        Assert.That(file.Truncated, Is.True);
        Assert.That(file.LinesShown, Is.EqualTo(50));
        Assert.That(file.LinesTotal, Is.EqualTo(305));
        Assert.That(LastLine(file.Text), Is.EqualTo(ExpectedFileMarker("assets/sprite.bin", 50, 305, 400)));
    }

    [Test]
    public void NegativeBudgetsAreTreatedAsZero()
    {
        var result = DiffTruncator.Truncate(DiffFixtures.Split(DiffFixtures.MultiFile), -5, -5, NoCharacterBudget);

        Assert.That(result.Truncated, Is.True);
        Assert.That(result.Files, Is.Empty);
        Assert.That(result.FilesShown, Is.EqualTo(0));
        Assert.That(result.FilesTotal, Is.EqualTo(7));
        Assert.That(result.LinesShown, Is.EqualTo(0));
        Assert.That(result.FilesOmittedNotice, Is.EqualTo("… [truncated: 0 of 7 files shown — re-run getPullRequestDiff with mode=\"diffstat\" to list all files, then request specific paths]"));
        Assert.That(result.Text, Is.EqualTo(result.FilesOmittedNotice));
    }

    /// <summary>
    /// The suggested <c>maxLinesPerFile</c> is always the smallest multiple of 100 that covers the
    /// whole file: 17 -&gt; 100, 305 -&gt; 400, 4201 -&gt; 4300.
    /// </summary>
    [TestCase(DiffFixtures.MultiFile, 1, "src/Calculator.cs", 17, 100)]
    [TestCase(DiffFixtures.BinaryPatch, 0, "assets/sprite.bin", 305, 400)]
    [TestCase(DiffFixtures.LargeFile, 0, "src/Generated/BigTable.cs", 4201, 4300)]
    public void SuggestedLimitRoundsUpToTheNextHundred(
        string fixture,
        int index,
        string path,
        int totalLines,
        int expectedSuggestion)
    {
        var file = DiffFixtures.Split(fixture)[index];
        var result = DiffTruncator.Truncate([file], 1, 4000, NoCharacterBudget);

        Assert.That(result.Files[0].Path, Is.EqualTo(path));
        Assert.That(result.Files[0].LinesTotal, Is.EqualTo(totalLines));
        Assert.That(LastLine(result.Files[0].Text), Is.EqualTo(ExpectedFileMarker(path, 1, totalLines, expectedSuggestion)));
    }

    private static string ExpectedFileMarker(string path, int shown, int total, int suggestion) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"… [truncated: {shown} of {total} lines shown for {path} — re-run getPullRequestDiff with paths=[\"{path}\"] and maxLinesPerFile={suggestion}]");

    private static string ExpectedLimitMarker(string path, int shown, int total, string limit) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"… [truncated: {shown} of {total} lines shown for {path} — the file is larger than one response holds ({limit}), so a re-run shows no more of it; read the rest in a local checkout with git diff]");

    /// <summary>What a file's lines cost against the character budget: each line and its newline.</summary>
    private static int Cost(IEnumerable<string> lines) => lines.Sum(static line => line.Length + 1);

    private static int Cost(DiffFile file) => Cost(file.Header) + Cost(file.Body);

    private static string LastLine(string text) => text.Split('\n')[^1];

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);

        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
