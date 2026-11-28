using System.Net;
using System.Text;
using System.Text.Json;

using Bitbucket.Mcp.Configuration;
using Bitbucket.Mcp.Tools;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Bitbucket.Mcp.Tests.Tools;

/// <summary>
/// The text block of a tool result, measured as a client receives it: through a real
/// <c>McpClient</c>, over the server's own registration (D27).
/// </summary>
/// <remarks>
/// <para>
/// A structured result carries its JSON twice: as <c>structuredContent</c>, and as the text of one
/// content block. Codex, Cursor, Gemini CLI, VS Code and most other clients hand the model the text
/// block, so for them its escaping decides what a call costs. Claude Code hands the model the
/// <c>structuredContent</c> instead, which the escaping of the text block does not touch.
/// </para>
/// <para>
/// Size matters in Claude Code too: it moves a result over 50,000 characters into a file and hands
/// the model a path instead (code.claude.com/docs/en/mcp, "MCP output limits and warnings"). The
/// serialized <c>structuredContent</c> is about the size of the relaxed text block, so the text
/// block is the measure of that limit as well.
/// </para>
/// </remarks>
public sealed class ToolResultTextTests
{
    /// <summary>The size above which Claude Code stops putting a tool result in the context.</summary>
    private const int ClaudeCodeInlineLimit = 50_000;

    private const string StepUuid = "{951411fa-aa47-472c-80ce-4f4f4899d1b3}";

    /// <summary>
    /// A diff full of the characters the default encoder escapes: every added line starts with
    /// <c>+</c>, and code is made of <c>&lt; &gt; ' "</c>.
    /// </summary>
    private const string EscapeHeavyDiff =
        "diff --git a/src/Widget.cs b/src/Widget.cs\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/src/Widget.cs\n" +
        "+++ b/src/Widget.cs\n" +
        "@@ -1,3 +1,3 @@\n" +
        " // Größe — the widget's size\n" +
        "-    if (size < 0 && size > Max) return \"too big\";\n" +
        "+    if (size < 0 || size > Max) return $\"'{size}' is out of range\";\n";

    /// <summary>
    /// Every character of the diff comes back as itself. Under the default encoder the added line
    /// alone carries seven six-character escapes — its plus sign, both angle brackets, both
    /// apostrophes and both quotes — where one character each would do, in a line the model has
    /// to copy back out verbatim as a <c>codeSnippet</c>.
    /// </summary>
    [Test]
    public async Task DiffTextComesBackVerbatimInTheTextBlock()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, EscapeHeavyDiff, "text/plain");
        await using var server = await InMemoryServer.StartAsync(handler);

        var result = await server.CallAsync(
            "getPullRequestDiff",
            ("repository", "\"widgets\""),
            ("pullRequestId", "42"),
            ("workspace", "\"acme\""),
            ("paths", "[\"src/Widget.cs\"]"));

        Assert.That(result.IsError, Is.Not.True);

        var text = Expect.Single(result.Content.OfType<TextContentBlock>()).Text;

        // Inside a JSON string a quote is still \" and a newline \n; nothing else is escaped.
        Assert.That(text, Does.Contain("""+    if (size < 0 || size > Max) return $\"'{size}' is out of range\";"""));
        Assert.That(text, Does.Contain("// Größe — the widget's size"));
        Assert.That(text, Does.Not.Contain("\\u"));

        // And it is still JSON that decodes to exactly the diff that was sent.
        using var document = JsonDocument.Parse(text);
        var file = document.RootElement.GetProperty("diff").GetProperty("files")[0];
        Assert.That(file.GetProperty("diff").GetString(), Is.EqualTo(EscapeHeavyDiff[..^1]));
    }

    /// <summary>
    /// The text block is the tool's result serialized with the options the tools are registered
    /// with, not with the SDK's protocol options — which is what makes the encoder set in
    /// <see cref="McpServerSetup.CreateToolSerializerOptions"/> the one that decides it.
    /// </summary>
    [Test]
    public async Task TheTextBlockIsBuiltWithTheToolSerializerOptions()
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, EscapeHeavyDiff, "text/plain");
        await using var server = await InMemoryServer.StartAsync(handler);

        var result = await server.CallAsync(
            "getPullRequestDiff",
            ("repository", "\"widgets\""),
            ("pullRequestId", "42"),
            ("workspace", "\"acme\""),
            ("paths", "[\"src/Widget.cs\"]"));

        using var directHandler = new StubHttpMessageHandler();
        directHandler.Enqueue(HttpStatusCode.OK, EscapeHeavyDiff, "text/plain");
        using var client = ToolTestHost.CreateClient(directHandler);

        var direct = await PullRequestReadTools.GetPullRequestDiffAsync(
            client,
            ToolTestHost.CreateOptions(),
            "widgets",
            42,
            "acme",
            paths: ["src/Widget.cs"],
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        var text = Expect.Single(result.Content.OfType<TextContentBlock>()).Text;

        Assert.That(text, Is.EqualTo(JsonSerializer.Serialize(direct, ToolTestHost.SerializerOptions)));

        // Not a vacuous comparison: the SDK's own options escape every one of these.
        Assert.That(
            JsonSerializer.Serialize("+<>'\"", McpJsonUtilities.DefaultOptions),
            Is.EqualTo("\"\\u002B\\u003C\\u003E\\u0027\\u0022\""));
    }

    /// <summary>
    /// A diff far past every budget, read with the server's defaults: the line budgets alone would
    /// let 3,200 lines through, about 170,000 characters, so the character budget is what holds the
    /// result under the inline limit — and the result still says that it was cut.
    /// </summary>
    [Test]
    public async Task ADefaultDiffResultStaysInlineAndSaysItWasCut()
    {
        const int Files = 8;

        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LargeDiff(Files, linesPerFile: 1_000), "text/plain");
        await using var server = await InMemoryServer.StartAsync(handler);

        var paths = string.Join(',', Enumerable.Range(0, Files).Select(static f => $"\"{TablePath(f)}\""));

        var result = await server.CallAsync(
            "getPullRequestDiff",
            ("repository", "\"widgets\""),
            ("pullRequestId", "42"),
            ("workspace", "\"acme\""),
            ("paths", $"[{paths}]"));

        Assert.That(result.IsError, Is.Not.True);

        var text = Expect.Single(result.Content.OfType<TextContentBlock>()).Text;

        Assert.That(text.Length, Is.LessThan(ClaudeCodeInlineLimit));

        // Spent, not wasted: most of the budget carries diff.
        Assert.That(text.Length, Is.GreaterThan(BitbucketMcpOptions.DefaultMaxDiffChars * 3 / 4));

        using var document = JsonDocument.Parse(text);
        var diff = document.RootElement.GetProperty("diff");

        Assert.That(diff.GetProperty("truncated").GetBoolean(), Is.True);
        Assert.That(diff.GetProperty("hint").GetString(), Is.Not.Empty);
        Assert.That(text, Does.Contain("[truncated:"));
    }

    /// <summary>
    /// Build logs are where lines get long — a Maven download line, a compiler command line — and
    /// the line cap alone lets 200 of them through, which at 600 characters each is 120,000. Every
    /// mode is bounded, because a search can match every line as easily as a tail can end on them.
    /// </summary>
    [TestCase(null, null)]
    [TestCase("head", null)]
    [TestCase(null, "Downloading")]
    public async Task ADefaultLogResultStaysInlineAndSaysItWasCut(string? mode, string? pattern)
    {
        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, LongLineLog(lines: 1_000), "text/plain"));
        await using var server = await InMemoryServer.StartAsync(handler);

        var arguments = new List<(string, string)>
        {
            ("repository", "\"widgets\""),
            ("pipeline", "\"8173\""),
            ("stepUuid", $"\"{StepUuid}\""),
            ("workspace", "\"acme\""),
        };

        if (mode is not null)
        {
            arguments.Add(("mode", $"\"{mode}\""));
        }

        if (pattern is not null)
        {
            arguments.Add(("pattern", $"\"{pattern}\""));
        }

        var result = await server.CallAsync("getPipelineStepLog", [.. arguments]);

        Assert.That(result.IsError, Is.Not.True);

        var text = Expect.Single(result.Content.OfType<TextContentBlock>()).Text;

        Assert.That(text.Length, Is.LessThan(ClaudeCodeInlineLimit));

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        Assert.That(root.GetProperty("truncated").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("hint").GetString(), Does.Contain("maxLines shows no more"));
        Assert.That(root.GetProperty("linesShown").GetInt32(), Is.GreaterThan(0));
    }

    /// <summary>
    /// A step whose last line is a minified bundle longer than the read itself: the tail comes back as
    /// the end of that line, cut and marked, inside the inline limit — not as an empty log.
    /// </summary>
    [Test]
    public async Task ALogLineLongerThanTheBudgetIsCutRatherThanDropped()
    {
        var bundle = "!function(){" + new string('x', 120_000) + "}(); // ERROR: bundle failed";

        using var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, "step started\n" + bundle + "\n", "text/plain"));
        await using var server = await InMemoryServer.StartAsync(handler);

        var result = await server.CallAsync(
            "getPipelineStepLog",
            ("repository", "\"widgets\""),
            ("pipeline", "\"8173\""),
            ("stepUuid", $"\"{StepUuid}\""),
            ("workspace", "\"acme\""));

        Assert.That(result.IsError, Is.Not.True);

        var text = Expect.Single(result.Content.OfType<TextContentBlock>()).Text;

        Assert.That(text.Length, Is.LessThan(ClaudeCodeInlineLimit));

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var log = root.GetProperty("log").GetString();

        Assert.That(root.GetProperty("linesShown").GetInt32(), Is.EqualTo(1));
        Assert.That(root.GetProperty("truncated").GetBoolean(), Is.True);
        Assert.That(log, Does.Contain("[line cut: the last "));
        Assert.That(log, Does.EndWith("// ERROR: bundle failed\n"));
    }

    /// <summary>One <c>new file</c> diff per table, every line of it added.</summary>
    private static string LargeDiff(int files, int linesPerFile)
    {
        var builder = new StringBuilder();

        for (var f = 0; f < files; f++)
        {
            var path = TablePath(f);

            builder.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n')
                .Append("new file mode 100644\n")
                .Append("index 0000000..1111111\n")
                .Append("--- /dev/null\n")
                .Append("+++ b/").Append(path).Append('\n')
                .Append("@@ -0,0 +1,").Append(linesPerFile).Append(" @@\n");

            for (var i = 0; i < linesPerFile; i++)
            {
                builder.Append("+    [\"row-").Append(i).Append("\"] = new Entry<int>(").Append(i)
                    .Append(", \"it's <").Append(i).Append(">\"),\n");
            }
        }

        return builder.ToString();
    }

    private static string TablePath(int file) => $"src/Generated/Table{file:00}.cs";

    /// <summary>A log whose every line is about 600 characters long.</summary>
    private static string LongLineLog(int lines)
    {
        var artifact = new string('x', 520);
        var builder = new StringBuilder();

        for (var i = 0; i < lines; i++)
        {
            builder.Append("[INFO] Downloading from central: https://repo.maven.apache.org/maven2/org/example/")
                .Append(artifact).Append('/').Append(i).Append('\n');
        }

        return builder.ToString();
    }
}
