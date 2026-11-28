using System.Net;
using System.Text;
using System.Text.Json;

using Bitbucket.Mcp.Http;
using Bitbucket.Mcp.Tests.Http;
using Bitbucket.Mcp.Tools;
using Bitbucket.Mcp.Tools.Models;

using ModelContextProtocol;


namespace Bitbucket.Mcp.Tests.Tools;

/// <summary>
/// The pipeline and build-diagnosis tools, over the stub transport.
/// </summary>
/// <remarks>
/// A sibling of <c>ToolBehaviourTests</c> rather than more of it: that file is already very large,
/// and the pipeline surface has its own set of traps worth keeping together — Bitbucket's two
/// disagreeing status vocabularies, a <c>next</c> link that drops <c>fields=</c>, and the first
/// endpoint in the server that redirects off the API host.
/// </remarks>
public sealed class PipelineToolTests
{
    private const string Workspace = "acme";
    private const string Repository = "widgets";

    /// <summary>The failing tests of the third live run, in the order Bitbucket sorts them by name.</summary>
    private static readonly string[] FourFailingTests =
        ["adds numbers handles negatives", "loadsRates", "roundsHalfUp", "totalsMatch"];

    [Test]
    public async Task ListingPipelinesFlattensEveryStateShape()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.PipelinePage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Pipelines.Count, Is.EqualTo(3));

        // {name: COMPLETED, result: {name: FAILED}} -> FAILED
        Assert.That(result.Pipelines[0].State, Is.EqualTo("FAILED"));
        Assert.That(result.Pipelines[0].Completed, Is.True);

        // {name: IN_PROGRESS, stage: {name: RUNNING}} -> RUNNING, and not finished
        Assert.That(result.Pipelines[1].State, Is.EqualTo("RUNNING"));
        Assert.That(result.Pipelines[1].Completed, Is.False);

        // {name: PENDING} -> PENDING
        Assert.That(result.Pipelines[2].State, Is.EqualTo("PENDING"));
        Assert.That(result.Pipelines[2].Completed, Is.False);
    }

    [Test]
    public async Task ListingPipelinesComposesTheQueryAndBuildsTheWebUrl()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.PipelinePage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            targetBranch: "refs/heads/feature/clamp",
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var uri = Expect.Single(handler.Requests).Uri!;

        Assert.That(uri.AbsolutePath, Does.Contain("/repositories/acme/widgets/pipelines"));
        Assert.That(uri.Query, Does.Contain("target.branch=feature%2Fclamp"));
        Assert.That(uri.Query, Does.Contain("sort=-created_on"));
        Assert.That(uri.Query, Does.Contain("fields="));

        // A pipeline carries no html link, so the page URL is composed from the build number.
        Assert.That(result.Pipelines[0].Url, Is.EqualTo("https://bitbucket.org/acme/widgets/pipelines/results/8173"));
    }

    /// <summary>
    /// Bitbucket's <c>status</c> filter does not speak the vocabulary its responses use:
    /// <c>SUCCESSFUL</c> in a result is <c>PASSED</c> in the filter, and asking for
    /// <c>status=SUCCESSFUL</c> matches nothing at all.
    /// </summary>
    [TestCase("SUCCESSFUL", "PASSED")]
    [TestCase("successful", "PASSED")]
    [TestCase("PASSED", "PASSED")]
    [TestCase("FAILED", "FAILED")]
    [TestCase("RUNNING", "BUILDING")]
    public async Task StatusIsTranslatedIntoBitbucketsFilterVocabulary(string given, string sent)
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.PipelinePage);

        using var client = ToolTestHost.CreateClient(handler);

        _ = await PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            status: given,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(Expect.Single(handler.Requests).Uri!.Query, Does.Contain($"status={sent}"));
    }

    /// <summary>
    /// Bitbucket answers an unrecognised status with 200 and an empty page, which reads exactly like
    /// "this repository has never run a pipeline". Refusing it here is the only way the caller finds
    /// out they asked the wrong question.
    /// </summary>
    [Test]
    public async Task AnUnknownStatusIsRefusedRatherThanSentAndSilentlyIgnored()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            status: "COMPLETED",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("SUCCESSFUL"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// The pipelines endpoint is the one that does <b>not</b> echo <c>fields=</c> into its
    /// <c>next</c> link. Following the cursor verbatim would return full objects — measured at
    /// 2,615 bytes each against 50 trimmed — so the field set is re-applied.
    /// </summary>
    [Test]
    public async Task APipelineCursorHasTheFieldSetReappliedToIt()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.PipelinePage);

        using var client = ToolTestHost.CreateClient(handler);

        var first = await PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(first.NextCursor, Is.Not.Null);

        handler.EnqueueJson(PipelineFixtures.PipelinePage);

        _ = await PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            cursor: first.NextCursor,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var second = handler.Requests[1].Uri!;

        Assert.That(second.Query, Does.Contain("page=2"));
        Assert.That(second.Query, Does.Contain("fields="));
    }

    [Test]
    public async Task GettingAPipelineMergesItsStepsAndNamesTheFailingOne()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(2));
        Assert.That(result.Steps.Count, Is.EqualTo(2));

        Assert.That(result.Steps[0].Name, Is.EqualTo("Test and Build"));
        Assert.That(result.Steps[0].State, Is.EqualTo("FAILED"));
        Assert.That(result.Steps[0].ErrorMessage, Is.EqualTo("The step timed out."));
        Assert.That(result.Steps[1].State, Is.EqualTo("NOT_RUN"));

        Assert.That(result.FailedStepUuid, Is.EqualTo("{951411fa-aa47-472c-80ce-4f4f4899d1b3}"));

        // The hint carries the error and the exact next call, so the log is a choice rather than a
        // reflex.
        Assert.That(result.Hint!, Does.Contain("The step timed out."));
        Assert.That(result.Hint!, Does.Contain("getPipelineStepLog"));
        Assert.That(result.Hint!, Does.Contain("{951411fa-aa47-472c-80ce-4f4f4899d1b3}"));
    }

    /// <summary>
    /// A run can carry more steps than one page holds, and a truncated step list must not read like
    /// a complete one — the same rule the diff tools follow.
    /// </summary>
    [Test]
    public async Task AStepListCutShortByPagingSaysSo()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPageWithMore);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Hint!, Does.Contain("only the first"));
    }

    [Test]
    public async Task WithoutIncludeTestReportNoTestReportIsRead()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(2));
        Assert.That(result.TestReport, Is.Null);
    }

    [Test]
    public async Task ARunWithNoFailedStepReadsNoTestReport()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.PassingStepPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(2));
        Assert.That(result.TestReport, Is.Null);
    }

    /// <summary>
    /// A step that left no JUnit-style XML behind answers <c>404</c> (the live body in the fixture),
    /// which means "no report" here, not a failed call.
    /// </summary>
    [Test]
    public async Task AFailedStepWithoutATestReportSaysSoInsteadOfFailing()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-not-found.json"), HttpStatusCode.NotFound);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(3));

        // Addressed by the run's uuid even though the caller passed its build number.
        Assert.That(
            handler.Requests[2].Uri!.AbsolutePath,
            Does.EndWith(
                "/pipelines/%7Bc1db2bb8-6168-4675-b85a-e95f450523f9%7D"
                + "/steps/%7B951411fa-aa47-472c-80ce-4f4f4899d1b3%7D/test_reports"));

        Assert.That(result.TestReport, Is.Null);
        Assert.That(result.Hint!, Does.Contain("published no test report"));

        // The step's own error and the log follow-up are still there.
        Assert.That(result.Hint!, Does.Contain("The step timed out."));
        Assert.That(result.Hint!, Does.Contain("getPipelineStepLog"));
    }

    /// <summary>
    /// A step can fail with every test green. The counts say so, and no case list is fetched.
    /// </summary>
    [Test]
    public async Task AFailedStepWhoseTestsAllPassedIsReportedWithoutReadingTheCases()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-all-passed.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(3));

        var report = result.TestReport!;
        Assert.That(report.StepUuid, Is.EqualTo("{951411fa-aa47-472c-80ce-4f4f4899d1b3}"));
        Assert.That(report.Total, Is.EqualTo(743));
        Assert.That(report.Passed, Is.EqualTo(741));
        Assert.That(report.Failed, Is.Zero);
        Assert.That(report.Errored, Is.Zero);
        Assert.That(report.Skipped, Is.EqualTo(2));

        Assert.That(result.Hint!, Does.Contain("Every one of the 743 tests"));
    }

    /// <summary>
    /// A step whose tests failed costs one more request, for its failing cases. The live capture of
    /// a run with a failure, an error, a skip and three passes: both failing tests are named, each
    /// with its whole JUnit classname, which Bitbucket keeps only inside fully_qualified_name.
    /// </summary>
    [Test]
    public async Task FailingTestsAreNamedWithTheirClassMessageAndStackTrace()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-two-failing.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-cases-two-failing.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(4));

        var cases = handler.Requests[3].Uri!;
        var query = System.Web.HttpUtility.ParseQueryString(cases.Query);
        Assert.That(
            cases.AbsolutePath,
            Does.EndWith(
                "/pipelines/%7Bc1db2bb8-6168-4675-b85a-e95f450523f9%7D"
                + "/steps/%7B951411fa-aa47-472c-80ce-4f4f4899d1b3%7D/test_reports/test_cases"));
        Assert.That(query["fields"], Is.EqualTo(FieldSets.PipelineTestCases));
        Assert.That(query["pagelen"], Is.EqualTo("20"));
        Assert.That(query["sort"], Is.EqualTo("name"));

        var report = result.TestReport!;
        Assert.That(report.Total, Is.EqualTo(6));
        Assert.That(report.Passed, Is.EqualTo(3));
        Assert.That(report.Failed, Is.EqualTo(1));
        Assert.That(report.Errored, Is.EqualTo(1));
        Assert.That(report.Skipped, Is.EqualTo(1));

        var failed = report.FailedTests!;
        Assert.That(failed.Count, Is.EqualTo(2));

        Assert.That(failed[0].Name, Is.EqualTo("DividesByZeroThrows"));
        Assert.That(failed[0].ClassName, Is.EqualTo("Calculator.Tests.ArithmeticTests"));
        Assert.That(failed[0].Suite, Is.EqualTo("Calculator.Tests"));
        Assert.That(failed[0].Status, Is.EqualTo("FAILED"));
        Assert.That(failed[0].Message, Is.EqualTo("Expected: DivideByZeroException\n  But was: no exception"));
        Assert.That(
            failed[0].StackTrace,
            Is.EqualTo("at Calculator.Tests.ArithmeticTests.DividesByZeroThrows() in /src/Calculator.Tests/ArithmeticTests.cs:line 42"));

        Assert.That(failed[1].Name, Is.EqualTo("IssuesMoreThanInStock"));
        Assert.That(failed[1].ClassName, Is.EqualTo("Inventory.Tests.StockTests"));
        Assert.That(failed[1].Status, Is.EqualTo("ERROR"));

        Assert.That(result.Hint!, Does.Contain("2 of the 6 tests in step 'Test and Build' failed or errored. failedTests names them"));
        Assert.That(result.Hint!, Does.Not.Contain("read only"));

        // What the run says on its own is still there.
        Assert.That(result.Hint!, Does.Contain("The step timed out."));
    }

    /// <summary>
    /// The live capture of a report whose suites are not the classes' namespaces, a JUnit 5 trace,
    /// a Jest failure with no message, an error with no message and a 930-character message.
    /// </summary>
    [Test]
    public async Task FailingTestsKeepWhatEachFrameworkSaidAndCutALongMessage()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-four-failing.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-cases-four-failing.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var failed = result.TestReport!.FailedTests!;
        Assert.That(failed.Select(test => test.Name), Is.EqualTo(FourFailingTests));

        // Jest: the describe block is the class, the file is the suite, the output is the trace.
        Assert.That(failed[0].ClassName, Is.EqualTo("adds numbers"));
        Assert.That(failed[0].Suite, Is.EqualTo("math.test.js"));
        Assert.That(failed[0].Message, Is.Null);
        Assert.That(failed[0].StackTrace, Does.Contain("(/src/math.test.js:9:21)"));

        Assert.That(failed[1].ClassName, Is.EqualTo("com.example.billing.TaxTest"));
        Assert.That(failed[1].Suite, Is.EqualTo("integration-suite"));
        Assert.That(failed[1].Status, Is.EqualTo("ERROR"));
        Assert.That(failed[1].Message, Is.Null);
        Assert.That(failed[1].StackTrace, Does.StartWith("java.io.FileNotFoundException: rates.csv"));

        // A 559-character trace is kept whole, the test's own frame with it.
        Assert.That(failed[2].ClassName, Is.EqualTo("com.example.billing.InvoiceTest"));
        Assert.That(failed[2].StackTrace, Does.Contain("at com.example.billing.InvoiceTest.roundsHalfUp(InvoiceTest.java:31)"));
        Assert.That(failed[2].StackTrace, Does.Not.Contain("[cut:"));

        Assert.That(failed[3].Message, Does.StartWith("Expected the totals to match. xxx"));
        Assert.That(failed[3].Message, Does.EndWith("x... [cut: the first 500 of 930 characters shown]"));

        Assert.That(result.Hint!, Does.Contain("4 of the 6 tests in step 'Test and Build' failed or errored. failedTests names them"));
    }

    /// <summary>
    /// The live capture of 65 failing tests: the first 20 by name are named, and the hint says the
    /// log search finds the rest.
    /// </summary>
    [Test]
    public async Task OnlyTheFirstTwentyFailingTestsAreNamed()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-sixty-five-failing.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-cases-first-twenty.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var failed = result.TestReport!.FailedTests!;
        Assert.That(failed.Count, Is.EqualTo(20));
        Assert.That(failed[0].Name, Is.EqualTo("Errors1"));
        Assert.That(failed[0].ClassName, Is.EqualTo("Bulk.Tests.ManyErrors"));

        Assert.That(result.Hint!, Does.Contain("65 of the 75 tests in step 'Test and Build' failed or errored."));
        Assert.That(result.Hint!, Does.Contain("failedTests names the first 20, sorted by name"));
        Assert.That(result.Hint!, Does.Contain("find the rest with getPipelineStepLog"));
        Assert.That(result.Hint!, Does.Contain("getPipelineStepLog and a pattern"));
        Assert.That(result.Hint!, Does.Not.Contain("read only"));
    }

    /// <summary>
    /// Bitbucket lists a step's failing cases only once it has read them out of the report, in the
    /// minute or so after the step ends, while the counts already stand. The live capture of that
    /// moment: three cases of four.
    /// </summary>
    [Test]
    public async Task FailingTestsBitbucketHasNotReadYetAreSaidToBeMissing()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-four-failing.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-cases-three-of-four.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.TestReport!.FailedTests!.Count, Is.EqualTo(3));
        Assert.That(result.Hint!, Does.Contain("failedTests names them"));
        Assert.That(
            result.Hint!,
            Does.Contain("Bitbucket has read only 3 of the 4 out of the report so far")
                .And.Contain("call getPipeline again shortly for the rest"));
    }

    /// <summary>
    /// A report that counts an erroring test while its case list is empty (the live capture of run
    /// #1960, read anonymously): the counts, and the log search for the names.
    /// </summary>
    [Test]
    public async Task FailingTestsBitbucketListsNoneOfPointAtTheLogSearch()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-one-error.json"));
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-cases-not-listed.json"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(4));

        var report = result.TestReport!;
        Assert.That(report.Total, Is.EqualTo(185));
        Assert.That(report.Passed, Is.EqualTo(184));
        Assert.That(report.Errored, Is.EqualTo(1));
        Assert.That(report.FailedTests, Is.Null);

        Assert.That(result.Hint!, Does.Contain("1 of the 185 tests in step 'Test and Build' failed or errored."));
        Assert.That(result.Hint!, Does.Contain("Bitbucket lists none of them yet"));
        Assert.That(result.Hint!, Does.Contain("getPipelineStepLog and a pattern"));
    }

    /// <summary>
    /// The counts are in hand when the case list fails; they stay, and the hint says why there are
    /// no names (D32).
    /// </summary>
    [Test]
    public async Task FailingTestsThatCannotBeListedLeaveTheCounts()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.EnqueueJson(HttpFixtures.Read("http-pipeline-test-report-two-failing.json"));
        handler.Enqueue(HttpStatusCode.InternalServerError, "{}");

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var report = result.TestReport!;
        Assert.That(report.Failed, Is.EqualTo(1));
        Assert.That(report.Errored, Is.EqualTo(1));
        Assert.That(report.FailedTests, Is.Null);
        Assert.That(
            result.Hint!,
            Does.Contain("They could not be listed (Bitbucket answered 500): find them with getPipelineStepLog and a pattern"));
    }

    /// <summary>A long stack trace keeps its start, where most frameworks name the test, and its end, where pytest does.</summary>
    [Test]
    public void ALongStackTraceKeepsItsStartAndItsEnd()
    {
        var trace = new string('a', 700) + new string('b', 500) + new string('c', 300);

        var cut = ResultMapper.CutStackTrace(trace);

        Assert.That(cut, Does.StartWith(new string('a', 600) + "\n... [cut: 700 of 1,500 characters] ...\n"));
        Assert.That(cut, Does.EndWith("\n" + new string('c', 200)));
        Assert.That(ResultMapper.CutStackTrace(new string('a', 800)), Is.EqualTo(new string('a', 800)));
    }

    /// <summary>A cut never splits a surrogate pair: half an emoji is not text.</summary>
    [Test]
    public void ACutMessageDoesNotSplitACharacter()
    {
        var message = new string('a', 499) + "😀" + new string('b', 100);

        var cut = ResultMapper.CutFailureMessage(message);

        Assert.That(cut, Does.StartWith(new string('a', 499) + "... [cut: the first 499 of 601 characters shown]"));
    }

    /// <summary>
    /// The whole classname is read out of fully_qualified_name only when that name is the suite,
    /// the classname and the name joined; otherwise Bitbucket's class_name stands.
    /// </summary>
    [TestCase("Suite.Pkg.Class.test", "Suite", "test", "Pkg.Class")]
    [TestCase("Other.Pkg.Class.test", "Suite", "test", "Class")]
    [TestCase("Suite.test", "Suite", "test", "Class")]
    [TestCase(null, "Suite", "test", "Class")]
    [TestCase("Pkg.Class.test", null, "test", "Class")]
    public void TheWholeClassNameComesFromTheFullyQualifiedName(string? fullyQualified, string? suite, string name, string expected)
    {
        var dto = new Bitbucket.Mcp.Http.Models.PipelineTestCaseDto
        {
            FullyQualifiedName = fullyQualified,
            SuiteName = suite,
            Name = name,
            ClassName = "Class",
        };

        Assert.That(ResultMapper.WholeClassName(dto), Is.EqualTo(expected));
    }

    /// <summary>
    /// The run and its steps are the answer; a test report that cannot be read leaves it whole,
    /// and says why there are no counts (D32).
    /// </summary>
    [Test]
    public async Task AnUnreadableTestReportLeavesTheRunAndSaysWhy()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);
        handler.Enqueue(HttpStatusCode.InternalServerError, """{"type":"error","error":{"message":"Something went wrong."}}""");

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "8173", Workspace, includeTestReport: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(3));
        Assert.That(result.TestReport, Is.Null);
        Assert.That(result.FailedStepUuid, Is.EqualTo("{951411fa-aa47-472c-80ce-4f4f4899d1b3}"));
        Assert.That(result.Steps.Count, Is.EqualTo(2));
        Assert.That(
            result.Hint!,
            Does.Contain("The test report of step 'Test and Build' could not be read (Bitbucket answered 500)"));

        // What the run says on its own is still there.
        Assert.That(result.Hint!, Does.Contain("The step timed out."));
    }

    [TestCase("8173", "/pipelines/8173")]
    [TestCase("#8173", "/pipelines/8173")]
    [TestCase("{c1db2bb8-6168-4675-b85a-e95f450523f9}", "/pipelines/%7Bc1db2bb8-6168-4675-b85a-e95f450523f9%7D")]
    [TestCase("c1db2bb8-6168-4675-b85a-e95f450523f9", "/pipelines/%7Bc1db2bb8-6168-4675-b85a-e95f450523f9%7D")]
    public async Task APipelineIsAddressableByBuildNumberOrUuid(string pipeline, string expectedPath)
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);

        using var client = ToolTestHost.CreateClient(handler);

        _ = await PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, pipeline, Workspace, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests[0].Uri!.AbsolutePath, Does.Contain(expectedPath));
    }

    [Test]
    public async Task ABranchNameIsNotAPipelineIdentifier()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.GetPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, "main", Workspace, cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("listPipelines"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>
    /// The regression test for D16 on an <b>off-host</b> redirect, which nothing covered before:
    /// the log 307s to presigned storage, the <c>Range</c> header has to survive the hop, and the
    /// credential must not — a presigned URL carries its signature in the query string and storage
    /// rejects a request that also presents an <c>Authorization</c> header.
    /// </summary>
    [Test]
    public async Task TheLogRedirectCarriesTheRangeToStorageButNotTheCredential()
    {
        using var handler = new StubHttpMessageHandler();

        handler.Enqueue(_ => StubHttpMessageHandler.CreateRedirect(
            HttpStatusCode.TemporaryRedirect,
            "https://micros--prod-east--bitbucketci-file-service--files.s3.amazonaws.com/log/x?X-Amz-Signature=abc"));

        handler.Enqueue(_ => PartialContent("first partial line\nsecond\nthird\n", from: 900, total: 1000));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(2));

        var api = handler.Requests[0];
        var storage = handler.Requests[1];

        Assert.That(api.Uri!.Host, Is.EqualTo("api.bitbucket.org"));
        Assert.That(api.Headers.ContainsKey("Authorization"), Is.True);

        Assert.That(storage.Uri!.Host, Does.EndWith("s3.amazonaws.com"));
        Assert.That(storage.Headers.ContainsKey("Authorization"), Is.False);
        Assert.That(storage.Headers["Range"], Does.Contain("bytes="));

        // The ranged body began mid-line, so the half line is dropped rather than reported whole.
        Assert.That(result.Log, Does.Not.Contain("first partial line"));
        Assert.That(result.Log, Does.Contain("second"));
        Assert.That(result.Truncated, Is.True);
        Assert.That(result.TotalBytes, Is.EqualTo(1000));
    }

    /// <summary>
    /// The log endpoint serves <c>application/octet-stream</c> and answers <b>406</b> to an
    /// <c>Accept</c> that offers only <c>text/plain</c> — unlike the diff endpoint, which is where
    /// that header was copied from. Found against the live API, not by a stub, because a stub does
    /// no content negotiation.
    /// </summary>
    [Test]
    public async Task TheLogRequestAcceptsAnOctetStream()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, "one line", "text/plain"));

        using var client = ToolTestHost.CreateClient(handler);

        _ = await PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var accept = Expect.Single(handler.Requests).Headers["Accept"];

        Assert.That(accept, Does.Contain("application/octet-stream"));
        Assert.That(accept, Does.Not.Contain("application/json"));
    }

    /// <summary>Storage may ignore <c>Range</c> and send the whole log; the tail still comes back.</summary>
    [Test]
    public async Task AnUnrangedLogResponseIsStillReducedToItsTail()
    {
        var builder = new StringBuilder();

        for (var i = 0; i < 500; i++)
        {
            builder.Append("line ").Append(i).Append('\n');
        }

        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, builder.ToString(), "text/plain"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            maxLines: 5,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.LinesShown, Is.EqualTo(5));
        Assert.That(result.Log, Does.Contain("line 499"));
        Assert.That(result.Truncated, Is.True);
    }

    /// <summary>A 416 means the range was refused outright; one unranged retry recovers.</summary>
    [Test]
    public async Task ARefusedRangeIsRetriedOnceWithoutTheHeader()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, "only\nlines\n", "text/plain"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(2));
        Assert.That(handler.Requests[0].Headers.ContainsKey("Range"), Is.True);
        Assert.That(handler.Requests[1].Headers.ContainsKey("Range"), Is.False);
        Assert.That(result.Log, Is.EqualTo("only\nlines\n"));
    }

    [Test]
    public async Task SearchingALogSendsNoRangeAndReportsTheMatchCount()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.OK, "quiet\nERROR: boom\nquiet\nERROR: bang\n", "text/plain"));

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            pattern: "error",
            contextLines: 0,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        // A grep has to see every line, so this one is deliberately not ranged.
        Assert.That(Expect.Single(handler.Requests).Headers.ContainsKey("Range"), Is.False);

        Assert.That(result.MatchCount, Is.EqualTo(2));
        Assert.That(result.Log, Does.Contain("ERROR: boom"));
        Assert.That(result.Log, Does.Not.Contain("quiet"));
    }

    [Test]
    public async Task AModeThatContradictsPatternIsRefused()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            mode: "tail",
            pattern: "boom",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("contradicts pattern"));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task SearchModeWithoutAPatternIsRefused()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.GetPipelineStepLogAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
            Workspace,
            mode: "search",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("needs pattern"));
    }

    /// <summary>
    /// A pipeline 403 must name the scope that is actually missing. A credential created before
    /// these tools existed has every pull-request scope and still cannot read a pipeline.
    /// </summary>
    [Test]
    public async Task APipelineForbiddenNamesThePipelineScopeAndTheReLoginStep()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Forbidden, """{"type":"error","error":{"message":"Access denied."}}""");

        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListPipelinesAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("read:pipeline:bitbucket"));
        Assert.That(exception.Message, Does.Contain("bitbucket-mcp logout"));
        Assert.That(exception.Message, Does.Contain("listCodeInsights"));

        // It must not recite the pull-request scopes, which are not the problem here.
        Assert.That(exception.Message, Does.Not.Contain("write:pullrequest:bitbucket"));
    }

    /// <summary>
    /// listCodeInsights runs on the repository scope every credential already holds, so it must not
    /// tell anyone to add a pipeline scope it does not need.
    /// </summary>
    [Test]
    public async Task ACodeInsightsForbiddenDoesNotAskForThePipelineScope()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Forbidden, """{"type":"error","error":{"message":"Access denied."}}""");

        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListCodeInsightsAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "cbdb1c937854dda0367163e91df93f55356e79cd",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Not.Contain("read:pipeline:bitbucket"));
    }

    [Test]
    public async Task CodeInsightsExpandsOnlyTheFailingReport()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.ReportPage);
        handler.EnqueueJson(PipelineFixtures.AnnotationPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListCodeInsightsAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "cbdb1c937854dda0367163e91df93f55356e79cd",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        // Two reports, but only the FAILED one costs a second request.
        Assert.That(handler.Requests.Count, Is.EqualTo(2));
        Assert.That(result.Reports.Count, Is.EqualTo(2));

        var annotation = Expect.Single(result.Annotations);

        Assert.That(annotation.Path, Is.EqualTo("src/Api/Retry.cs"));
        Assert.That(annotation.Line, Is.EqualTo(42));
        Assert.That(annotation.Severity, Is.EqualTo("HIGH"));
        Assert.That(annotation.ReportTitle, Is.EqualTo("Static analysis"));
    }

    /// <summary>
    /// Reports come from third parties. One whose annotations cannot be read is listed unexpanded
    /// and named in the hint, and the others are answered as before (D32).
    /// </summary>
    [Test]
    public async Task OneReportsUnreadableAnnotationsDoNotTakeTheOtherReportsWithThem()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.TwoFailedReportsPage);
        handler.Enqueue(HttpStatusCode.InternalServerError, """{"type":"error","error":{"message":"Something went wrong."}}""");
        handler.EnqueueJson(PipelineFixtures.AnnotationPage);

        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListCodeInsightsAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            PipelineFixtures.Commit,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(handler.Requests.Count, Is.EqualTo(3));
        Assert.That(result.Reports.Select(report => report.Title), Is.EqualTo(BothFailedReportTitles));
        Assert.That(result.Reports[0].AnnotationsShown, Is.Null);
        Assert.That(result.Reports[1].AnnotationsShown, Is.EqualTo(1));
        Assert.That(Expect.Single(result.Annotations).ReportTitle, Is.EqualTo("Static analysis"));
        Assert.That(
            result.Hint!,
            Does.Contain("'Security scan' (reportId=\"{report-0000-0000-0000-000000000003}\", Bitbucket answered 500) could not be read"));
    }

    /// <summary>The titles of <see cref="PipelineFixtures.TwoFailedReportsPage"/>, in its order.</summary>
    private static readonly string[] BothFailedReportTitles = ["Security scan", "Static analysis"];

    /// <summary>A refusal of the credential is not an unreadable extra: the call fails as it always did.</summary>
    [Test]
    public async Task AForbiddenAnnotationReadStillFailsTheCall()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.ReportPage);
        handler.Enqueue(HttpStatusCode.Forbidden, """{"type":"error","error":{"message":"Access denied."}}""");

        using var client = ToolTestHost.CreateClient(handler);

        _ = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListCodeInsightsAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            PipelineFixtures.Commit,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken));
    }

    [Test]
    public async Task ACodeInsightsCursorWithoutAReportIdIsRefused()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListCodeInsightsAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "cbdb1c937854dda0367163e91df93f55356e79cd",
            Workspace,
            cursor: "whatever",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("reportId"));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task ABranchNameIsNotACommit()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListCodeInsightsAsync(
            client, ToolTestHost.CreateOptions(), Repository, "main", Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.Contain("commit hash"));
    }

    /// <summary>
    /// A run that has already finished is answered at once, in exactly the shape getPipeline gives —
    /// the wait adds nothing but the waiting.
    /// </summary>
    [Test]
    public async Task WaitingForAFinishedRunAnswersAtOnceWithWhatGetPipelineAnswers()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.Pipeline);
        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var waited = await PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var read = await PipelineReadTools.GetPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            "8173",
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(Serialize(waited), Is.EqualTo(Serialize(read)));
        Assert.That(clock.Delays, Is.Empty);
        Assert.That(handler.Requests.Select(request => RequestUrl.Path(request.Uri)), Is.EqualTo(FinishedRunReads));
    }

    /// <summary>The wait, then getPipeline: each reads the run once and then its steps.</summary>
    private static readonly string[] FinishedRunReads =
    [
        "/2.0/repositories/acme/widgets/pipelines/8173",
        "/2.0/repositories/acme/widgets/pipelines/8173/steps",
        "/2.0/repositories/acme/widgets/pipelines/8173",
        "/2.0/repositories/acme/widgets/pipelines/8173/steps",
    ];

    /// <summary>
    /// Called without the Tasks extension — directly, here — the wait is cut short after the
    /// synchronous budget, and the run comes back as it stands with what to do about it.
    /// </summary>
    [Test]
    public async Task ASynchronousWaitStopsAtItsBudgetAndSaysTheRunIsStillGoing()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline);
        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var progress = new RecordingProgress();

        var result = await PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            progress: progress,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var schedule = PollSchedule.Backoff(TaskExecution.SynchronousBudget);

        Assert.That(result.State, Is.EqualTo("RUNNING"));
        Assert.That(result.Completed, Is.False);
        Assert.That(result.Hint, Does.Contain("Still RUNNING after waiting 25 seconds"));
        Assert.That(result.Hint, Does.Contain("call waitForPipeline again with pipeline=\"8173\""));

        Assert.That(clock.Delays, Is.EqualTo(schedule));

        // One look per delay plus the first, then the steps once.
        Assert.That(handler.Requests.Count, Is.EqualTo(schedule.Length + 2));

        Assert.That(progress.Values.Select(value => value.Progress), Is.EqualTo(Enumerable.Range(1, schedule.Length).Select(n => (float) n)));
        Assert.That(progress.Values.Select(value => value.Total), Is.All.EqualTo((float) schedule.Length));
        Assert.That(progress.Values[0].Message, Is.EqualTo("Pipeline 8173 is RUNNING."));
    }

    /// <summary>
    /// The run goes on whether or not one look at it could be read: a failed look counts, and the
    /// next one finds the run finished (D32).
    /// </summary>
    [Test]
    public async Task OneLookThatCannotBeReadDoesNotEndTheWait()
    {
        using var handler = LooksAnswering(
            _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.RunningPipeline),
            _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.InternalServerError, """{"type":"error","error":{"message":"Something went wrong."}}"""),
            _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.Pipeline));

        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var result = await PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.State, Is.EqualTo("FAILED"));
        Assert.That(result.Completed, Is.True);
        Assert.That(clock.Delays.Count, Is.EqualTo(2));
    }

    /// <summary>A wait that never read the run has nothing to answer with, and fails as before.</summary>
    [Test]
    public async Task AWaitThatNeverReadsTheRunStillFails()
    {
        using var handler = LooksAnswering(
            _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.InternalServerError, """{"type":"error","error":{"message":"Something went wrong."}}"""));

        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        _ = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        // Every scheduled look was made before giving up.
        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.SynchronousBudget)));
    }

    /// <summary>
    /// A stub whose looks at the run answer in turn, the last answer repeating, and whose step list
    /// is always <see cref="PipelineFixtures.StepPage"/>.
    /// </summary>
    private static StubHttpMessageHandler LooksAnswering(params Func<HttpRequestMessage, HttpResponseMessage>[] looks)
    {
        var handler = new StubHttpMessageHandler();
        var made = 0;

        handler.Fallback = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/steps", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.StepPage);
            }

            var look = Interlocked.Increment(ref made) - 1;
            return looks[Math.Min(look, looks.Length - 1)](request);
        };

        return handler;
    }

    /// <summary>
    /// A run stopped at a manual step waits for a person, not for time: waiting it out would spend an
    /// hour of polls on an answer that is already known.
    /// </summary>
    [Test]
    public async Task APausedRunEndsTheWait()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.PausedPipeline);
        handler.EnqueueJson(PipelineFixtures.PausedStepPage);

        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var result = await PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.State, Is.EqualTo("PAUSED"));
        Assert.That(result.Hint, Does.Contain("manual step"));
        Assert.That(clock.Delays, Is.Empty);
    }

    /// <summary>The 12 characters getPullRequest reports as sourceCommit, which is how pull requests spell it.</summary>
    private const string ShortCommit = "cbdb1c937854";

    /// <summary>
    /// A Bitbucket that filters pipelines the way the live one does: by the full hash only, a
    /// shorter one answering an empty page (verified 2026-11-28). It expands <see cref="ShortCommit"/>
    /// at <c>/commit/{hash}</c>, and has no other commit.
    /// </summary>
    /// <param name="runs">The page a full-hash filter answers.</param>
    /// <param name="emptyLooks">How many full-hash filters answer an empty page first, as right after a push.</param>
    private static StubHttpMessageHandler FiltersByFullHashOnly(string runs, int emptyLooks = 0)
    {
        var lists = 0;

        return new()
        {
            Fallback = request =>
            {
                var path = request.RequestUri!.AbsolutePath;

                if (path.EndsWith($"/commit/{ShortCommit}", StringComparison.Ordinal))
                {
                    return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, $$"""{"hash": "{{PipelineFixtures.Commit}}"}""");
                }

                if (path.Contains("/commit/", StringComparison.Ordinal))
                {
                    return StubHttpMessageHandler.CreateResponse(
                        HttpStatusCode.NotFound,
                        """{"type": "error", "error": {"message": "Commit not found", "data": {"shas": ["deadbeefdead"]}}}""");
                }

                if (path.EndsWith("/steps", StringComparison.Ordinal))
                {
                    return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.StepPage);
                }

                if (path.EndsWith("/pipelines", StringComparison.Ordinal))
                {
                    var filter = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["target.commit.hash"];

                    var found = filter == PipelineFixtures.Commit && Interlocked.Increment(ref lists) > emptyLooks;

                    return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, found ? runs : PipelineFixtures.EmptyPipelinePage);
                }

                return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.Pipeline);
            },
        };
    }

    /// <summary>
    /// The 12-character hash a pull request reports finds its runs: it is expanded first, because
    /// Bitbucket's filter matches the full hash only.
    /// </summary>
    [Test]
    public async Task AShortCommitIsExpandedBeforeItFiltersThePipelines()
    {
        using var handler = FiltersByFullHashOnly(PipelineFixtures.PipelinePage);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListPipelinesAsync(
            client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: ShortCommit,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Pipelines, Is.Not.Empty);

        var requests = handler.Requests;
        Assert.That(requests.Count, Is.EqualTo(2));
        Assert.That(RequestUrl.Path(requests[0].Uri), Is.EqualTo($"/2.0/repositories/acme/widgets/commit/{ShortCommit}"));
        Assert.That(RequestUrl.QueryValue(requests[0].Uri, "fields"), Is.EqualTo(FieldSets.Commit));
        Assert.That(RequestUrl.QueryValue(requests[1].Uri, "target.commit.hash"), Is.EqualTo(PipelineFixtures.Commit));
    }

    /// <summary>A full hash is already what the filter wants, and costs no request of its own.</summary>
    [Test]
    public async Task AFullCommitFiltersThePipelinesWithoutBeingExpanded()
    {
        using var handler = FiltersByFullHashOnly(PipelineFixtures.PipelinePage);
        using var client = ToolTestHost.CreateClient(handler);

        var result = await PipelineReadTools.ListPipelinesAsync(
            client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: PipelineFixtures.Commit,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Pipelines, Is.Not.Empty);
        Assert.That(RequestUrl.Path(Expect.Single(handler.Requests).Uri), Is.EqualTo("/2.0/repositories/acme/widgets/pipelines"));
    }

    /// <summary>
    /// A wait by a short commit finds the run, and expands the hash once, not once per look. Before,
    /// every look filtered by the short hash and found nothing, though the run had finished.
    /// </summary>
    [Test]
    public async Task AWaitByAShortCommitExpandsItOnceAndFindsTheRun()
    {
        using var handler = FiltersByFullHashOnly(PipelineFixtures.PageOf(PipelineFixtures.Pipeline), emptyLooks: 2);
        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var result = await PipelineReadTools.WaitForPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: ShortCommit,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.State, Is.EqualTo("FAILED"));
        Assert.That(result.CommitHash, Is.EqualTo(PipelineFixtures.Commit));
        Assert.That(handler.Requests.Count(request => request.Uri!.AbsolutePath.Contains("/commit/", StringComparison.Ordinal)), Is.EqualTo(1));

        // Three looks, the first two before the run appears, each filtering by the full hash.
        var looks = handler.Requests.Where(request => request.Uri!.AbsolutePath.EndsWith("/pipelines", StringComparison.Ordinal)).ToList();
        Assert.That(looks.Count, Is.EqualTo(3));
        Assert.That(looks.Select(look => RequestUrl.QueryValue(look.Uri, "target.commit.hash")), Is.All.EqualTo(PipelineFixtures.Commit));
        Assert.That(clock.Delays.Count, Is.EqualTo(2));
    }

    /// <summary>
    /// A hash the repository does not have is a wrong hash, not a run that has not started: the wait
    /// does not spend its budget on it, and neither tool reads as an empty answer.
    /// </summary>
    [TestCase("listPipelines")]
    [TestCase("waitForPipeline")]
    public async Task AnUnknownShortCommitIsReportedAsAnUnknownCommit(string tool)
    {
        using var handler = FiltersByFullHashOnly(PipelineFixtures.PipelinePage);
        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);
        var token = TestContext.CurrentContext.CancellationToken;

        var exception = await Expect.ThrowsAsync<McpException>(() => tool == "listPipelines"
            ? PipelineReadTools.ListPipelinesAsync(client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: "deadbeefdead", cancellationToken: token)
            : PipelineReadTools.WaitForPipelineAsync(client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: "deadbeefdead", cancellationToken: token));

        Assert.That(exception.Message, Does.StartWith("Commit deadbeefdead is not in acme/widgets (404 Not Found).\nBitbucket said: Commit not found\n"));
        Assert.That(exception.Message, Does.Not.Contain("No pipeline run has appeared"));
        Assert.That(Expect.Single(handler.Requests).Uri!.AbsolutePath, Does.EndWith("/commit/deadbeefdead"));
        Assert.That(clock.Delays, Is.Empty);
    }

    /// <summary>
    /// Right after a push a commit has no run yet. The wait looks for one until it appears, then
    /// follows that run — by its uuid, so a newer run cannot change what is being waited for.
    /// </summary>
    [Test]
    public async Task WaitingForACommitFollowsItsNewestRunOnceItAppears()
    {
        using var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(PipelineFixtures.EmptyPipelinePage);
        handler.EnqueueJson(PipelineFixtures.PageOf(PipelineFixtures.RunningPipeline));
        handler.EnqueueJson(PipelineFixtures.Pipeline);
        handler.EnqueueJson(PipelineFixtures.StepPage);

        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var result = await PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            commit: PipelineFixtures.Commit,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.State, Is.EqualTo("FAILED"));
        Assert.That(result.CommitHash, Is.EqualTo(PipelineFixtures.Commit));

        var requests = handler.Requests;
        Assert.That(requests.Count, Is.EqualTo(4));

        foreach (var list in requests.Take(2))
        {
            Assert.That(RequestUrl.Path(list.Uri), Is.EqualTo("/2.0/repositories/acme/widgets/pipelines"));
            Assert.That(list.Uri!.Query, Does.Contain($"target.commit.hash={PipelineFixtures.Commit}"));
            Assert.That(list.Uri.Query, Does.Contain("sort=-created_on"));
            Assert.That(list.Uri.Query, Does.Contain("pagelen=1"));
        }

        Assert.That(RequestUrl.Path(requests[2].Uri), Is.EqualTo("/2.0/repositories/acme/widgets/pipelines/%7Bc1db2bb8-6168-4675-b85a-e95f450523f9%7D"));
        Assert.That(clock.Delays, Is.EqualTo(PollSchedule.Backoff(TaskExecution.SynchronousBudget)[..2]));
    }

    /// <summary>
    /// A commit that never gets a run is not a build that is taking long: it is a repository with
    /// no matching pipeline, or without Pipelines at all, and the answer has to say so.
    /// </summary>
    [Test]
    public async Task ACommitWhoseRunNeverAppearsIsAnsweredWithWhy()
    {
        using var handler = new StubHttpMessageHandler
        {
            Fallback = _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, PipelineFixtures.EmptyPipelinePage),
        };

        var clock = new ManualTimeProvider();
        using var client = ToolTestHost.CreateClient(handler, timeProvider: clock);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            commit: PipelineFixtures.Commit,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.StartWith($"No pipeline run has appeared for commit {PipelineFixtures.Commit} after waiting 25 seconds."));
        Assert.That(exception.Message, Does.Contain("bitbucket-pipelines.yml"));
        Assert.That(exception.Message, Does.Contain("Pipelines is not enabled"));
        Assert.That(handler.Requests.Count, Is.EqualTo(PollSchedule.Backoff(TaskExecution.SynchronousBudget).Length + 1));
    }

    [Test]
    public async Task WaitingNeedsAPipelineOrACommit()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.StartWith("waitForPipeline needs pipeline or commit"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>A branch name is not a commit: the wait refuses it in the words listPipelines uses.</summary>
    [Test]
    public async Task WaitingForABranchNameAsACommitIsRefusedAsListPipelinesRefusesIt()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var waiting = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.WaitForPipelineAsync(
            client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: "main",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        var listing = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.ListPipelinesAsync(
            client, ToolTestHost.CreateOptions(), Repository, Workspace, commit: "main",
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(waiting.Message, Is.EqualTo(listing.Message));
        Assert.That(waiting.Message, Does.StartWith("commit 'main' is not a commit hash."));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task WaitingRefusesAPipelineAndACommitTogether()
    {
        using var handler = new StubHttpMessageHandler();
        using var client = ToolTestHost.CreateClient(handler);

        var exception = await Expect.ThrowsAsync<McpException>(() => PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            commit: PipelineFixtures.Commit,
            cancellationToken: TestContext.CurrentContext.CancellationToken));

        Assert.That(exception.Message, Does.StartWith("Pass pipeline or commit, not both"));
        Assert.That(handler.Requests, Is.Empty);
    }

    /// <summary>The caller's cancellation ends the wait where it stands, as cancellation and not as an error.</summary>
    [Test]
    public async Task CancellingAWaitStopsItAsCancellation()
    {
        using var handler = PipelineFixtures.RunInStates(PipelineFixtures.RunningPipeline);
        using var client = ToolTestHost.CreateClient(handler, timeProvider: new StalledTimeProvider());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);

        var waiting = PipelineReadTools.WaitForPipelineAsync(
            client,
            ToolTestHost.CreateOptions(),
            Repository,
            Workspace,
            pipeline: "8173",
            cancellationToken: cancellation.Token);

        for (var attempt = 0; attempt < 500 && handler.Requests.Count == 0; attempt++)
        {
            await Task.Delay(10, TestContext.CurrentContext.CancellationToken);
        }

        await cancellation.CancelAsync();

        _ = await Expect.CatchAsync<OperationCanceledException>(() => waiting);
        Assert.That(handler.Requests, Has.Exactly(1).Items);
    }

    private static string Serialize(PipelineDetail detail) =>
        JsonSerializer.Serialize(detail, BitbucketToolJsonContext.Default.PipelineDetail);

    /// <summary>Records progress synchronously, unlike <see cref="Progress{T}"/>, which posts to the thread pool.</summary>
    private sealed class RecordingProgress : IProgress<ProgressNotificationValue>
    {
        internal List<ProgressNotificationValue> Values { get; } = [];

        public void Report(ProgressNotificationValue value) => Values.Add(value);
    }

    private static HttpResponseMessage PartialContent(string body, long from, long total)
    {
        var response = StubHttpMessageHandler.CreateResponse(HttpStatusCode.PartialContent, body, "text/plain");

        response.Content.Headers.ContentRange =
            new System.Net.Http.Headers.ContentRangeHeaderValue(from, from + body.Length - 1, total);

        return response;
    }
}

/// <summary>
/// Golden Bitbucket responses for the pipeline tools, trimmed exactly the way the field sets ask
/// for them. Shapes taken from the live API on 2026-09-09.
/// </summary>
internal static class PipelineFixtures
{
    internal const string PipelinePage = """
        {
          "size": 3,
          "next": "https://api.bitbucket.org/2.0/repositories/%7Bb2919ebc%7D/%7B55c162b8%7D/pipelines/?page=2&pagelen=10",
          "values": [
            {
              "uuid": "{c1db2bb8-6168-4675-b85a-e95f450523f9}",
              "build_number": 8173,
              "created_on": "2026-09-08T23:55:57.826992388Z",
              "completed_on": "2026-09-08T23:57:09.127136647Z",
              "duration_in_seconds": 53,
              "state": { "name": "COMPLETED", "result": { "name": "FAILED" } },
              "target": {
                "ref_type": "branch",
                "ref_name": "master",
                "commit": { "hash": "cbdb1c937854dda0367163e91df93f55356e79cd" },
                "selector": { "type": "branches", "pattern": "master" }
              },
              "trigger": { "name": "PUSH" },
              "creator": { "display_name": "Ada Lovelace", "uuid": "{11111111-2222-3333-4444-555555555555}" }
            },
            {
              "uuid": "{aaaaaaaa-0000-0000-0000-000000000001}",
              "build_number": 8174,
              "state": { "name": "IN_PROGRESS", "stage": { "name": "RUNNING" } },
              "target": { "ref_type": "branch", "ref_name": "master" },
              "trigger": { "name": "MANUAL" }
            },
            {
              "uuid": "{aaaaaaaa-0000-0000-0000-000000000002}",
              "build_number": 8175,
              "state": { "name": "PENDING" },
              "target": { "ref_type": "branch", "ref_name": "master" },
              "trigger": { "name": "SCHEDULED" }
            }
          ]
        }
        """;

    internal const string Pipeline = """
        {
          "uuid": "{c1db2bb8-6168-4675-b85a-e95f450523f9}",
          "build_number": 8173,
          "created_on": "2026-09-08T23:55:57.826992388Z",
          "completed_on": "2026-09-08T23:57:09.127136647Z",
          "duration_in_seconds": 53,
          "state": { "name": "COMPLETED", "result": { "name": "FAILED" } },
          "target": {
            "ref_type": "branch",
            "ref_name": "master",
            "commit": { "hash": "cbdb1c937854dda0367163e91df93f55356e79cd" },
            "selector": { "type": "branches", "pattern": "master" }
          },
          "trigger": { "name": "PUSH" },
          "creator": { "display_name": "Ada Lovelace", "uuid": "{11111111-2222-3333-4444-555555555555}" }
        }
        """;

    internal const string StepPage = """
        {
          "size": 2,
          "values": [
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
              "name": "Test and Build",
              "started_on": "2026-09-08T23:56:15.975066468Z",
              "completed_on": "2026-09-08T23:57:08.874950599Z",
              "duration_in_seconds": 53,
              "image": { "name": "python:3.11" },
              "state": {
                "name": "COMPLETED",
                "result": { "name": "FAILED", "error": { "key": "step-timeout", "message": "The step timed out." } }
              }
            },
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b4}",
              "name": "Deploy",
              "state": { "name": "COMPLETED", "result": { "name": "NOT_RUN" } }
            }
          ]
        }
        """;

    /// <summary>A step page on which every step succeeded.</summary>
    internal const string PassingStepPage = """
        {
          "size": 1,
          "values": [
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
              "name": "Test and Build",
              "state": { "name": "COMPLETED", "result": { "name": "SUCCESSFUL" } }
            }
          ]
        }
        """;

    /// <summary>A step page that reports a continuation, so the list is knowingly incomplete.</summary>
    internal const string StepPageWithMore = """
        {
          "size": 120,
          "next": "https://api.bitbucket.org/2.0/repositories/acme/widgets/pipelines/8173/steps?page=2",
          "values": [
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
              "name": "Test and Build",
              "state": { "name": "COMPLETED", "result": { "name": "SUCCESSFUL" } }
            }
          ]
        }
        """;

    internal const string ReportPage = """
        {
          "size": 2,
          "values": [
            {
              "uuid": "{report-0000-0000-0000-000000000001}",
              "title": "Static analysis",
              "details": "12 rules evaluated",
              "reporter": "analyzer",
              "report_type": "BUG",
              "result": "FAILED",
              "link": "https://example.invalid/report/1",
              "created_on": "2026-09-08T23:57:00Z"
            },
            {
              "uuid": "{report-0000-0000-0000-000000000002}",
              "title": "Coverage",
              "reporter": "coverage-tool",
              "report_type": "COVERAGE",
              "result": "PASSED"
            }
          ]
        }
        """;

    /// <summary>Two failed reports, so that each costs a request of its own.</summary>
    internal const string TwoFailedReportsPage = """
        {
          "size": 2,
          "values": [
            {
              "uuid": "{report-0000-0000-0000-000000000003}",
              "title": "Security scan",
              "reporter": "scanner",
              "report_type": "SECURITY",
              "result": "FAILED"
            },
            {
              "uuid": "{report-0000-0000-0000-000000000001}",
              "title": "Static analysis",
              "reporter": "analyzer",
              "report_type": "BUG",
              "result": "FAILED"
            }
          ]
        }
        """;

    internal const string AnnotationPage = """
        {
          "size": 1,
          "values": [
            {
              "uuid": "{annot-0000-0000-0000-000000000001}",
              "path": "src/Api/Retry.cs",
              "line": 42,
              "summary": "Retry-After is ignored.",
              "details": "The handler sleeps a fixed delay instead of honouring the header.",
              "annotation_type": "BUG",
              "result": "FAILED",
              "severity": "HIGH",
              "link": "https://example.invalid/report/1/1"
            }
          ]
        }
        """;

    /// <summary>The commit <see cref="Pipeline"/> and its earlier states ran on.</summary>
    internal const string Commit = "cbdb1c937854dda0367163e91df93f55356e79cd";

    /// <summary><see cref="Pipeline"/> while it is still running.</summary>
    internal const string RunningPipeline = """
        {
          "uuid": "{c1db2bb8-6168-4675-b85a-e95f450523f9}",
          "build_number": 8173,
          "created_on": "2026-09-08T23:55:57.826992388Z",
          "state": { "name": "IN_PROGRESS", "stage": { "name": "RUNNING" } },
          "target": { "ref_type": "branch", "ref_name": "master", "commit": { "hash": "cbdb1c937854dda0367163e91df93f55356e79cd" } },
          "trigger": { "name": "PUSH" }
        }
        """;

    /// <summary><see cref="Pipeline"/> stopped at a manual step, which only a person can start.</summary>
    internal const string PausedPipeline = """
        {
          "uuid": "{c1db2bb8-6168-4675-b85a-e95f450523f9}",
          "build_number": 8173,
          "created_on": "2026-09-08T23:55:57.826992388Z",
          "state": { "name": "IN_PROGRESS", "stage": { "name": "PAUSED" } },
          "target": { "ref_type": "branch", "ref_name": "master", "commit": { "hash": "cbdb1c937854dda0367163e91df93f55356e79cd" } },
          "trigger": { "name": "PUSH" }
        }
        """;

    /// <summary>The steps of <see cref="PausedPipeline"/>: one passed, and the manual one nobody has started.</summary>
    internal const string PausedStepPage = """
        {
          "size": 2,
          "values": [
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b3}",
              "name": "Test and Build",
              "state": { "name": "COMPLETED", "result": { "name": "SUCCESSFUL" } }
            },
            {
              "uuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b4}",
              "name": "Deploy",
              "state": { "name": "PENDING" }
            }
          ]
        }
        """;

    /// <summary>A commit with no run, as the list answers right after a push.</summary>
    internal const string EmptyPipelinePage = """{ "size": 0, "values": [] }""";

    /// <summary>One run, as the list answers when it is filtered to a commit.</summary>
    internal static string PageOf(string pipeline) => $$"""{ "size": 1, "values": [ {{pipeline}} ] }""";

    /// <summary>
    /// A transport for a wait: each read of the run answers the next of <paramref name="states"/>,
    /// the last one for good, and a read of its steps answers <see cref="StepPage"/>.
    /// </summary>
    internal static StubHttpMessageHandler RunInStates(params string[] states)
    {
        var handler = new StubHttpMessageHandler();
        var looks = 0;

        handler.Fallback = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/steps", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, StepPage);
            }

            var look = Interlocked.Increment(ref looks) - 1;
            return StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, states[Math.Min(look, states.Length - 1)]);
        };

        return handler;
    }
}
