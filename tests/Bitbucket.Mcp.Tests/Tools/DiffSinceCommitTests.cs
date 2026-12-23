using System.Net;
using System.Text.Json;

using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Http;
using Bitbucket.Mcp.Tools;
using Bitbucket.Mcp.Tools.Models;

using ModelContextProtocol;

namespace Bitbucket.Mcp.Tests.Tools;

/// <summary>
/// <c>getPullRequestDiff</c> with <c>sinceCommit</c>: a re-review's view of a pull request, from a
/// commit already reviewed to the source commit the pull request stands at now.
/// </summary>
/// <remarks>
/// Every test runs the real <see cref="BitbucketApiClient"/> over a stub transport, so the three
/// requests a range costs — the pull request's source, the merge base, the diff — are asserted as
/// they go on the wire. The Bitbucket answers are the ones captured from the public
/// <c>atlassian/aws-s3-deploy</c> on 2026-11-28, and the commits are that repository's.
/// </remarks>
public class DiffSinceCommitTests
{
    private const string Workspace = "atlassian";
    private const string Repository = "aws-s3-deploy";

    /// <summary>The commit the caller reviewed last, abbreviated as a caller may write it.</summary>
    private const string Since = "fdd0efb";

    /// <summary>The merge base Bitbucket reports for it, in full — <see cref="Since"/> is its prefix.</summary>
    private const string SinceFull = "fdd0efb820730333c541a6828dcf06a944d9ae6f";

    /// <summary>
    /// The pull request's source commit now, <see cref="Since"/>'s child, abbreviated to the twelve
    /// characters a pull request object carries.
    /// </summary>
    private const string Head = "1bdbb7dbe014";

    /// <summary>The <c>{spec}</c> of the range from <see cref="Since"/> to <see cref="Head"/>: the newer side first.</summary>
    private const string Spec = Head + ".." + Since;

    /// <summary>A commit the repository has never had.</summary>
    private const string Unknown = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef";

    /// <summary>A commit the caller reviewed before the branch was rebased away from it.</summary>
    private const string DivergedSince = "6c70799";

    /// <summary>The source commit after that rebase; the two diverged at <c>f300028f</c>.</summary>
    private const string DivergedHead = "2910dbd1b3f2";

    [Test]
    public async Task SinceCommitListsOnlyTheFilesChangedSinceThatCommit()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource());
        handler.EnqueueJson(HttpFixtures.Read("http-merge-base.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-diffstat-range.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: Since);

        Assert.That(handler.Requests, Has.Count.EqualTo(3));

        var pullRequest = handler.Requests[0];
        Assert.That(RequestUrl.Path(pullRequest.Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/pullrequests/42"));
        Assert.That(RequestUrl.QueryValue(pullRequest.Uri, "fields"), Is.EqualTo(FieldSets.PullRequestSource));

        Assert.That(RequestUrl.Path(handler.Requests[1].Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/merge-base/" + Spec));

        var diffstat = handler.Requests[2];
        Assert.That(RequestUrl.Path(diffstat.Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/diffstat/" + Spec));
        Assert.That(RequestUrl.QueryValue(diffstat.Uri, "topic"), Is.EqualTo("false"));
        Assert.That(RequestUrl.QueryValue(diffstat.Uri, "fields"), Is.EqualTo(FieldSets.DiffStat));

        Assert.That(result.Mode, Is.EqualTo("diffstat"));
        Assert.That(result.Diff, Is.Null);

        var file = Expect.Single(result.Diffstat!.Files);
        Assert.That(file.Path, Is.EqualTo(".changes/2.1.0.json"));
        Assert.That(file.Status, Is.EqualTo("added"));
        Assert.That(result.Diffstat.NextCursor, Is.Not.Null);

        Assert.That(result.Range!.From, Is.EqualTo(Since));
        Assert.That(result.Range.To, Is.EqualTo(Head));
        Assert.That(result.Range.Hint, Is.Null);
    }

    [Test]
    public async Task SinceCommitWithPathsDiffsOnlyThoseFilesAcrossTheRange()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource());
        handler.EnqueueJson(HttpFixtures.Read("http-merge-base.json"));
        handler.Enqueue(HttpStatusCode.OK, HttpFixtures.Read("http-diff-range.diff"), "text/plain");

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: Since, paths: ["pipe.yml"], ignoreWhitespace: true);

        var diff = handler.Requests[2];
        Assert.That(RequestUrl.Path(diff.Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/diff/" + Spec));
        Assert.That(Expect.Single(RequestUrl.QueryValues(diff.Uri, "path")), Is.EqualTo("pipe.yml"));
        Assert.That(RequestUrl.QueryValue(diff.Uri, "topic"), Is.EqualTo("false"));
        Assert.That(RequestUrl.QueryValue(diff.Uri, "context"), Is.EqualTo("3"));
        Assert.That(RequestUrl.QueryValue(diff.Uri, "ignore_whitespace"), Is.EqualTo("true"));
        Assert.That(diff.Headers["Accept"], Is.EqualTo("text/plain"));

        Assert.That(result.Mode, Is.EqualTo("diff"));
        Assert.That(result.Diffstat, Is.Null);
        Assert.That(Expect.Single(result.Diff!.Files).Diff!, Does.Contain("+image: bitbucketpipelines/aws-s3-deploy:2.1.0"));
        Assert.That(result.Range!.From, Is.EqualTo(Since));
        Assert.That(result.Range.To, Is.EqualTo(Head));
    }

    /// <summary>
    /// The range lives on the result only when one was asked for: a whole-pull-request diff says
    /// nothing new, and pays nothing for the field.
    /// </summary>
    [Test]
    public async Task AWholePullRequestDiffCarriesNoRange()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(ToolFixtures.DiffStatPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client);

        Assert.That(result.Range, Is.Null);

        var json = JsonSerializer.Serialize(result, BitbucketToolJsonContext.Default.PullRequestDiffResult);
        Assert.That(json, Does.Not.Contain("\"range\""));
    }

    [TestCase("main")]
    [TestCase("feature/clamp")]
    [TestCase("HEAD~1")]
    [TestCase("1a2b3c")]
    [TestCase("1a2b3c4g")]
    [TestCase("1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1")]
    public async Task ASinceCommitThatIsNotAHashIsRefusedBeforeAnyRequest(string sinceCommit)
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => GetDiffAsync(client, sinceCommit: sinceCommit));

        Assert.That(exception.Message, Does.Contain("sinceCommit"));
        Assert.That(exception.Message, Does.Contain("7 to 40 hexadecimal"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>A blank sinceCommit is no sinceCommit: the whole pull request, as before.</summary>
    [Test]
    public async Task ABlankSinceCommitDiffsTheWholePullRequest()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(ToolFixtures.DiffStatPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: "  ");

        Assert.That(RequestUrl.Path(Expect.Single(handler.Requests).Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/pullrequests/42/diffstat"));
        Assert.That(result.Range, Is.Null);
    }

    /// <summary>
    /// A force-push can take the reviewed commit with it. The answer has to say that, and name the
    /// way back to a review — not recite the generic advice about slugs a 404 otherwise gets.
    /// </summary>
    [Test]
    public async Task AnUnknownSinceCommitSaysAForcePushMayHaveDiscardedIt()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource());
        handler.EnqueueJson(HttpFixtures.Read("http-error-commit-not-found.json"), HttpStatusCode.NotFound);

        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => GetDiffAsync(client, sinceCommit: Unknown));

        Assert.That(exception.Message, Does.Contain("sinceCommit " + Unknown + " is not a commit of atlassian/aws-s3-deploy"));
        Assert.That(exception.Message, Does.Contain("The source or destination could not be found"));
        Assert.That(exception.Message, Does.Contain("force-push"));
        Assert.That(exception.Message, Does.Contain("Omit sinceCommit"));
        Assert.That(exception.Message, Does.Not.Contain("display names"));

        // Nothing is diffed once the range is known not to exist.
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// After a rebase the reviewed commit is no longer an ancestor of the source commit, and a plain
    /// diff of the two trees also carries everything the new base brought in. The diff is still
    /// returned — it is the right answer to "what does the code look like now" — with a hint that
    /// says why some of it may not be the author's.
    /// </summary>
    [Test]
    public async Task ASinceCommitTheSourceNoLongerDescendsFromComesWithAHint()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource(head: DivergedHead));
        handler.EnqueueJson(HttpFixtures.Read("http-merge-base-diverged.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-diffstat-range-diverged.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: DivergedSince);

        Assert.That(RequestUrl.Path(handler.Requests[2].Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/diffstat/" + DivergedHead + ".." + DivergedSince));

        // The plain diff of the two commits: git diff 6c70799 2910dbd1, which topic=true would not be.
        var pipe = result.Diffstat!.Files.Single(file => file.Path == "pipe/pipe.sh");
        Assert.That(pipe.LinesAdded, Is.EqualTo(35));
        Assert.That(pipe.LinesRemoved, Is.EqualTo(4));

        Assert.That(result.Range!.From, Is.EqualTo(DivergedSince));
        Assert.That(result.Range.To, Is.EqualTo(DivergedHead));
        Assert.That(result.Range.Hint, Does.Contain("not an ancestor"));
        Assert.That(result.Range.Hint, Does.Contain("rebased or force-pushed"));
        Assert.That(result.Range.Hint, Does.Contain("master"));
    }

    /// <summary>Nothing has happened since the commit already reviewed, and no diff is needed to say so.</summary>
    [Test]
    public async Task ASinceCommitThatIsTheSourceCommitAnswersWithoutDiffing()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource(head: SinceFull[..12]));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: SinceFull);

        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(result.Mode, Is.EqualTo("diffstat"));
        Assert.That(result.Diffstat!.Files, Is.Empty);
        Assert.That(result.Range!.To, Is.EqualTo(SinceFull[..12]));
        Assert.That(result.Range.Hint, Does.Contain("nothing has changed"));
    }

    /// <summary>
    /// A fork's pull request has its commits in the fork, which is where the range is diffed.
    /// </summary>
    [Test]
    public async Task APullRequestFromAForkIsDiffedInTheForkThatHoldsItsCommits()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource(repository: "ada/aws-s3-deploy"));
        handler.EnqueueJson(HttpFixtures.Read("http-merge-base.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-diffstat-range.json"));

        using var client = ToolTestHost.CreateClient(handler);

        _ = await GetDiffAsync(client, sinceCommit: Since);

        Assert.That(RequestUrl.Path(handler.Requests[0].Uri), Is.EqualTo("/2.0/repositories/atlassian/aws-s3-deploy/pullrequests/42"));
        Assert.That(RequestUrl.Path(handler.Requests[1].Uri), Is.EqualTo("/2.0/repositories/ada/aws-s3-deploy/merge-base/" + Spec));
        Assert.That(RequestUrl.Path(handler.Requests[2].Uri), Is.EqualTo("/2.0/repositories/ada/aws-s3-deploy/diffstat/" + Spec));
    }

    /// <summary>
    /// The cursor already encodes the range, so the next page is one request — and the source
    /// commit is not read again, since it may have moved on since the first page.
    /// </summary>
    [Test]
    public async Task ACursorContinuesTheRangeWithoutReadingThePullRequestAgain()
    {
        using var first = JsonDocument.Parse(HttpFixtures.Read("http-diffstat-range.json"));
        var next = first.RootElement.GetProperty("next").GetString()!;

        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpFixtures.Read("http-diffstat-range.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: Since, cursor: BitbucketCursor.Encode(next));

        Assert.That(Expect.Single(handler.Requests).Uri!.AbsoluteUri, Is.EqualTo(next));
        Assert.That(result.Mode, Is.EqualTo("diffstat"));
    }

    /// <summary>
    /// A marker names a call without sinceCommit, which would show the whole pull request's version
    /// of the file instead of more of this one, so the hint has to say to keep the range.
    /// </summary>
    [Test]
    public async Task ATruncatedRangeDiffSaysToKeepSinceCommit()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PullRequestSource());
        handler.EnqueueJson(HttpFixtures.Read("http-merge-base.json"));
        handler.Enqueue(HttpStatusCode.OK, HttpFixtures.Read("http-diff-range.diff"), "text/plain");

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, sinceCommit: Since, paths: ["pipe.yml"], maxLinesPerFile: 2);

        Assert.That(result.Diff!.Truncated, Is.True);
        Assert.That(result.Diff.Hint, Does.Contain("sinceCommit"));
    }

    [Test]
    public async Task AWholePullRequestTruncationHintDoesNotMentionSinceCommit()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, ToolFixtures.SingleFileDiff, "text/plain");

        using var client = ToolTestHost.CreateClient(handler);

        var result = await GetDiffAsync(client, paths: ["src/Widget.cs"], maxLinesPerFile: 2);

        Assert.That(result.Diff!.Hint, Does.Not.Contain("sinceCommit"));
    }

    /// <summary>What the pull request read answers with <see cref="FieldSets.PullRequestSource"/>.</summary>
    private static string PullRequestSource(string head = Head, string repository = "atlassian/aws-s3-deploy") => $$"""
        {
          "source": { "commit": { "hash": "{{head}}" }, "repository": { "full_name": "{{repository}}" } },
          "destination": { "branch": { "name": "master" } }
        }
        """;

    private static Task<PullRequestDiffResult> GetDiffAsync(
        BitbucketApiClient client,
        string? sinceCommit = null,
        string[]? paths = null,
        bool ignoreWhitespace = false,
        int? maxLinesPerFile = null,
        string? cursor = null) =>
        PullRequestReadTools.GetPullRequestDiffAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            42,
            Workspace,
            paths: paths,
            sinceCommit: sinceCommit,
            ignoreWhitespace: ignoreWhitespace,
            maxLinesPerFile: maxLinesPerFile,
            cursor: cursor,
            cancellationToken: TestContext.CurrentContext.CancellationToken);
}