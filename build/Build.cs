using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

using Fallout.Common;
using Fallout.Common.CI;
using Fallout.Common.CI.GitHubActions;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Fallout.Common.Tools.DotNet;
using Fallout.Common.Utilities.Collections;
using Fallout.Components;
using Fallout.Solutions;

using Serilog;

using static Fallout.Common.Tools.DotNet.DotNetTasks;

/// <summary>
/// The Fallout orchestrator for bitbucket-mcp.
/// </summary>
/// <remarks>
/// Restore / Compile come from the Fallout.Components interfaces. Three targets are hand-written:
/// <c>Test</c>, because Fallout's <c>ITest</c> speaks only VSTest and the suite runs on
/// Microsoft.Testing.Platform (D11); and the two that are specific to shipping a Native AOT MCP
/// server, <c>PublishAot</c> (publish + archive per RID, held to the glibc floor on Linux) and
/// <c>SmokeTest</c> (real stdio JSON-RPC exchanges against the published binary, on both protocol
/// revisions). The NuGet targets, which drive the binaries inside the packages the same way, are in
/// Build.Publish.cs.
/// </remarks>
[ShutdownDotNetAfterServerBuild]
partial class Build : FalloutBuild,
    IHasSolution,
    IHasConfiguration,
    IHasArtifacts,
    IHasChangelog,
    IHasGitRepository,
    IRestore,
    ICompile,
    ICreateGitHubRelease
{
    public static int Main() => Execute<Build>(x => x.Test);

    /// <summary>The binary's product name; also the MCP <c>serverInfo.name</c> asserted by SmokeTest.</summary>
    const string ProductName = "bitbucket-mcp";

    /// <summary>
    /// The tool names <c>tools/list</c> must return, verbatim and complete. Grouped read-then-write
    /// to match the three tool classes; the comparison sorts both sides, so the order here is only
    /// for readers.
    /// </summary>
    static readonly string[] ExpectedToolNames =
    [
        // PullRequestReadTools
        "listPullRequests",
        "getPullRequest",
        "getPullRequestDiff",
        "getPullRequestComments",
        "listDefaultReviewers",
        "listPullRequestStatuses",
        "listPullRequestTasks",
        "getPullRequestMergeability",

        // PullRequestWriteTools
        "createPullRequest",
        "updatePullRequest",
        "addPullRequestComment",
        "updatePullRequestComment",
        "resolvePullRequestComment",
        "addPullRequestTask",
        "updatePullRequestTask",
        "setPullRequestReviewStatus",
        "mergePullRequest",
        "declinePullRequest",

        // PipelineReadTools
        "listPipelines",
        "getPipeline",
        "getPipelineStepLog",
        "listCodeInsights",
        "waitForPipeline",
    ];

    /// <summary>
    /// The newest glibc a Linux binary may need, which makes it the oldest Linux it starts on (glibc
    /// 2.34: Ubuntu 22.04, Debian 12, RHEL 9). Read off the v1.2.1 release binaries, both architectures.
    /// </summary>
    /// <remarks>
    /// The floor follows the image a binary is built on, not anything in this repository, so
    /// <see cref="AssertGlibcFloor"/> fails a binary that needs more. Raise it only on purpose, together
    /// with README.md's requirement.
    /// </remarks>
    static readonly System.Version MaxGlibc = new(2, 34);

    /// <summary>How long SmokeTest waits for one exchange's JSON-RPC responses before giving up.</summary>
    static readonly TimeSpan SmokeTestTimeout = TimeSpan.FromSeconds(30);

    [Parameter("Runtime identifier to publish for - defaults to the host RID")]
    readonly string Runtime = RuntimeInformation.RuntimeIdentifier;

    [Solution] readonly Solution Solution;
    Solution IHasSolution.Solution => Solution;

    public AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    AbsolutePath SourceDirectory => RootDirectory / "src";
    AbsolutePath TestsDirectory => RootDirectory / "tests";
    // Spelled out rather than derived from ProductName: on Linux the path is case-sensitive.
    AbsolutePath ServerProject => SourceDirectory / "Bitbucket.Mcp" / "Bitbucket.Mcp.csproj";
    AbsolutePath TestProject => TestsDirectory / "Bitbucket.Mcp.Tests" / "Bitbucket.Mcp.Tests.csproj";
    AbsolutePath TestResultsDirectory => ArtifactsDirectory / "test-results";
    AbsolutePath ChangelogPath => RootDirectory / "CHANGELOG.md";
    AbsolutePath PublishDirectory => ArtifactsDirectory / "publish" / Runtime;
    AbsolutePath StagingDirectory => ArtifactsDirectory / "staging" / Runtime;
    AbsolutePath ArchivesDirectory => ArtifactsDirectory / "archives";
    AbsolutePath ReleaseNotesFile => ArtifactsDirectory / "release-notes.md";

    bool IsWindowsRuntime => Runtime.StartsWith("win", StringComparison.OrdinalIgnoreCase);
    bool IsLinuxRuntime => Runtime.StartsWith("linux", StringComparison.OrdinalIgnoreCase);
    string ExecutableName => IsWindowsRuntime ? ProductName + ".exe" : ProductName;
    string ArchiveExtension => IsWindowsRuntime ? ".zip" : ".tar.gz";
    AbsolutePath PublishedExecutable => PublishDirectory / ExecutableName;
    AbsolutePath ArchiveFile => ArchivesDirectory / $"{ProductName}-{Version}-{Runtime}{ArchiveExtension}";

    /// <summary>The version parsed out of CHANGELOG.md - the single version authority.</summary>
    string Version { get; set; }

    ReleaseNotes LatestReleaseNotes { get; set; }

    /// <summary>True when this build is running for a <c>v*</c> tag - i.e. it is a release build.</summary>
    /// <remarks>
    /// Fallout's own repositories derive this from <c>GitRepository.Tags</c> because there the tag
    /// <em>is</em> the version. Here CHANGELOG.md is the version authority and the tag only has to
    /// agree with it, so on GitHub Actions the ref the run was triggered for is the authoritative
    /// answer: <c>GITHUB_REF_NAME</c> is the tag name on a tag push, and it is what
    /// <see cref="AssertReleaseTagMatchesChangelogVersion"/> compares against anyway. Off CI it
    /// falls back to a v* tag pointing at HEAD, so the gate can be exercised locally.
    /// </remarks>
    bool IsTaggedBuild => VersionTag != null;

    /// <summary>The <c>v*</c> tag this build is running for, or <c>null</c> if it is not a tag build.</summary>
    string VersionTag
    {
        get
        {
            if (GitHubActions.Instance == null)
            {
                return ((IHasGitRepository)this).GitRepository?.Tags.FirstOrDefault(IsVersionTag);
            }

            // GITHUB_REF_TYPE distinguishes a tag push from a branch push, but it is only consulted
            // when it is actually set, so the gate stays exercisable with GITHUB_REF_NAME alone.
            var refType = Environment.GetEnvironmentVariable("GITHUB_REF_TYPE");
            var refName = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

            return refType is null or "tag" && IsVersionTag(refName) ? refName : null;
        }
    }

    /// <summary>A version tag is <c>v</c> followed by a digit - so a <c>vnext</c> branch is not one.</summary>
    static bool IsVersionTag(string value) =>
        value?.StartsWith('v') == true && value.Length > 1 && char.IsAsciiDigit(value[1]);

    protected override void OnBuildInitialized()
    {
        base.OnBuildInitialized();

        // CHANGELOG.md is the version authority (never mutated by the build). Its first line must
        // parse as a version header - a "# Changelog" title would abort here.
        var changelog = new ReleaseNotesParser().Parse(File.ReadAllText(ChangelogPath));
        LatestReleaseNotes = changelog.FirstOrDefault()
            .NotNull($"{ChangelogPath} contains no parsable release section");

        Version = LatestReleaseNotes.SemVersion.ToString();
        Log.Information("Version from {Changelog}: {Version}", ChangelogPath, Version);
    }

    Target Clean => _ => _
        .Description("Deletes all build output and the artifacts directory")
        .Before<IRestore>()
        .Executes(() =>
        {
            SourceDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            TestsDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            ArtifactsDirectory.CreateOrCleanDirectory();
        });

    Configure<DotNetBuildSettings> ICompile.CompileSettings => _ => _
        .SetProperty("Version", Version);

    /// <remarks>
    /// D11: the suite is NUnit on Microsoft.Testing.Platform, selected by global.json, whose
    /// <c>dotnet test</c> is a different command line from VSTest's - <c>--project</c> instead of a
    /// positional path, and no <c>--logger</c>. Fallout's <c>ITest</c> generates only the VSTest one
    /// (Fallout-build/Fallout#674), so this target replaces it; switch back once Fallout speaks MTP.
    /// On GitHub Actions <c>--report-github</c> (GitHubActionsTestLogger) annotates each failing
    /// test and writes a job summary of the failures - passed and skipped tests are left out of it,
    /// or it lists all several hundred of them on every green run.
    /// </remarks>
    Target Test => _ => _
        .Description("Runs the NUnit suite on Microsoft.Testing.Platform")
        .DependsOn<ICompile>(x => x.Compile)
        .Executes(() =>
        {
            // MTP's telemetry extension comes with NUnit3TestAdapter; a build never reports usage.
            Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");

            var configuration = ((IHasConfiguration) this).Configuration;
            var reporting = GitHubActions.Instance == null
                ? string.Empty
                : "--report-github --report-github-summary-include-passed false --report-github-summary-include-skipped false";

            DotNet($"test --project {TestProject} --configuration {configuration} --no-build " +
                   $"--results-directory {TestResultsDirectory} {reporting:nq}");
        });

    Target PublishAot => _ => _
        .Description("Publishes a Native AOT binary for --runtime and archives it into artifacts/archives")
        .Produces(ArchivesDirectory / "*.zip")
        .Produces(ArchivesDirectory / "*.tar.gz")
        .Executes(() =>
        {
            // Deliberately independent of Compile: the AOT publish is a self-contained, per-RID
            // Release publish (D9 - the RID only ever reaches the SDK through -r).
            PublishDirectory.CreateOrCleanDirectory();

            DotNetPublish(_ => _
                .SetProject(ServerProject)
                .SetConfiguration(Configuration.Release)
                .SetRuntime(Runtime)
                .SetSelfContained(true)
                .SetOutput(PublishDirectory)
                .SetProperty("Version", Version));

            Assert.True(PublishedExecutable.FileExists(),
                $"Native AOT publish did not produce '{PublishedExecutable}'");

            var glibc = IsLinuxRuntime ? AssertGlibcFloor(PublishedExecutable) : null;

            // Archive exactly the three files a user needs, not the whole publish directory.
            StagingDirectory.CreateOrCleanDirectory();
            PublishedExecutable.CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "LICENSE").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "README.md").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);

            ArchivesDirectory.CreateDirectory();
            ArchiveFile.DeleteFile();

            if (IsWindowsRuntime)
            {
                StagingDirectory.ZipTo(ArchiveFile, fileMode: FileMode.Create);
            }
            else
            {
                // R2: the tar CLI, not CompressionExtensions.TarGZipTo. Up to Fallout 10.4.0 that helper
                // went through SharpZipLib, which hard-coded every entry's mode to 0700 - the binary came
                // out unreadable by anyone but the extracting user, and LICENSE/README.md executable.
                // 10.5.0 moved it to SharpCompress, unverified here; the tar CLI copies the real mode
                // (0755 for a published AOT binary), was verified on every released archive, and ships
                // on the GitHub runners and in Git Bash. Files are named explicitly so the archive is flat.
                ProcessTasks
                    .StartProcess("tar",
                        $"-czf {ArchiveFile} -C {StagingDirectory} {ExecutableName} LICENSE README.md")
                    .AssertWaitForExit()
                    .AssertZeroExitCode();
            }

            Log.Information("Created {Archive}", ArchiveFile);
            ReportSummary(_ => _
                .AddPair("Runtime", Runtime)
                .AddPair("Archive", ArchiveFile.Name)
                .AddPairWhenValueNotNull("Needs glibc", glibc));
        });

    /// <summary>
    /// Fails when a Linux binary needs a newer glibc than <see cref="MaxGlibc"/>, and returns the
    /// version it does need.
    /// </summary>
    /// <remarks>
    /// A Native AOT binary links against the glibc of the machine that built it and refuses to start
    /// on an older one, so the floor moves whenever a runner image does, with nothing in the repository
    /// changing. Read off the binary's dynamic symbols with <c>objdump -T</c>, which every Linux runner
    /// has; only Linux runtimes are checked, and those only build on Linux.
    /// </remarks>
    string AssertGlibcFloor(AbsolutePath executable)
    {
        var highest = ProcessTasks.StartProcess("objdump", $"-T {executable}", logOutput: false)
            .AssertWaitForExit()
            .AssertZeroExitCode()
            .Output
            .SelectMany(x => GlibcSymbolVersion().Matches(x.Text))
            .Select(x => System.Version.Parse(x.Groups[1].Value))
            .DefaultIfEmpty()
            .Max();

        if (highest == null)
        {
            Log.Information("{Executable} names no glibc version", executable);
            return null;
        }

        Assert.True(highest <= MaxGlibc,
            $"'{executable}' needs GLIBC_{highest}, newer than the floor GLIBC_{MaxGlibc}, so it would no longer " +
            "start on every Linux README.md promises. The build image has most likely moved: build on the older " +
            "one, or raise MaxGlibc in build/Build.cs and the README's requirement on purpose.");

        Log.Information("{Executable} needs glibc {Highest} or newer (floor {Floor})", executable, highest, MaxGlibc);
        return highest.ToString();
    }

    [GeneratedRegex(@"GLIBC_(\d+(?:\.\d+)+)")]
    private static partial Regex GlibcSymbolVersion();

    Target SmokeTest => _ => _
        .Description("Runs real stdio JSON-RPC exchanges, on both protocol revisions, against the published AOT binary")
        .DependsOn(PublishAot)
        .Executes(() =>
        {
            var answers = AssertServerAnswers(new ServerUnderTest(PublishedExecutable, string.Empty, PublishDirectory));

            ReportSummary(_ => _
                .AddPair("Server", ProductName)
                .AddPair("Tools", answers.Tools.ToString())
                .AddPair("tools/list bytes", answers.ToolsListBytes.ToString())
                .AddPair($"tools/list bytes ({PerRequestRevision})", answers.PerRequestToolsListBytes.ToString()));
        });

    /// <summary>How to start one server under test: a native binary, or <c>dotnet</c> with a framework-dependent dll.</summary>
    sealed record ServerUnderTest(string FileName, string Arguments, string WorkingDirectory);

    /// <summary>What <see cref="AssertServerAnswers"/> measured, once everything it asserts has held.</summary>
    /// <param name="Tools">How many tools <c>tools/list</c> returned.</param>
    /// <param name="ToolsListBytes">The size of the <c>tools/list</c> result after the 2025-06-18 handshake.</param>
    /// <param name="PerRequestToolsListBytes">The same on 2026-07-28, which adds its cache fields and <c>_meta</c>.</param>
    sealed record ServerAnswers(int Tools, int ToolsListBytes, int PerRequestToolsListBytes);

    /// <summary>
    /// Drives both exchanges against <paramref name="server"/> and asserts what every program this
    /// repository ships must answer before returning what it measured.
    /// </summary>
    /// <remarks>
    /// The 2025-06-18 exchange opens with <c>initialize</c>, as every client before 2026-07-28 does:
    /// the server has to give its own name and exactly <see cref="ExpectedToolNames"/>. The
    /// 2026-07-28 exchange has no handshake, and is the revision Claude Code loads MCP skills and runs
    /// MCP tasks over: <c>server/discover</c> has to declare the Skills (D26) and Tasks (D28)
    /// extensions and the resources capability, <c>tools/list</c> the same tools, <c>waitForPipeline</c>
    /// among them, <c>skills/list</c> the shipped skill, and a
    /// <c>tools/call</c> with a mis-cased argument has to be refused by name (D24) - the one call that
    /// needs no credentials, because it is answered before any tool runs.
    /// </remarks>
    ServerAnswers AssertServerAnswers(ServerUnderTest server)
    {
        var handshake = RunExchange(server, HandshakeRequests, [InitializeId, ToolsListId]);

        var serverName = Result(handshake, InitializeId, "initialize")
            .GetProperty("serverInfo").GetProperty("name").GetString();
        Assert.True(serverName == ProductName,
            $"initialize returned serverInfo.name '{serverName}', expected '{ProductName}'");

        var tools = AssertToolNames(Result(handshake, ToolsListId, "tools/list"), "tools/list");

        var perRequest = RunExchange(server, PerRequestRequests, [DiscoverId, PerRequestToolsListId, SkillsListId, MisCasedCallId]);

        var discover = Result(perRequest, DiscoverId, "server/discover");
        var versions = discover.GetProperty("supportedVersions").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.True(versions.Contains(PerRequestRevision),
            $"server/discover supports [{string.Join(", ", versions)}], expected {PerRequestRevision} among them");

        var capabilities = discover.GetProperty("capabilities");
        Assert.True(capabilities.TryGetProperty("resources", out _) &&
                    capabilities.TryGetProperty("extensions", out var extensions) &&
                    extensions.TryGetProperty(SkillsExtension, out _) &&
                    extensions.TryGetProperty(TasksExtension, out _),
            $"server/discover declared {capabilities.GetRawText()}, expected the resources capability, the " +
            $"{SkillsExtension} extension (D26) and the {TasksExtension} extension (D28)");

        var perRequestToolsList = $"tools/list ({PerRequestRevision})";
        var perRequestTools = AssertToolNames(Result(perRequest, PerRequestToolsListId, perRequestToolsList), perRequestToolsList);

        var skills = Result(perRequest, SkillsListId, "skills/list").GetProperty("skills").EnumerateArray()
            .Select(x => (Uri: x.GetProperty("uri").GetString(), Name: x.GetProperty("frontmatter").GetProperty("name").GetString()))
            .ToArray();
        Assert.True(skills is [(SkillUri, SkillName)],
            $"skills/list returned [{string.Join(", ", skills.Select(x => $"{x.Name} at {x.Uri}"))}], " +
            $"expected only {SkillName} at {SkillUri}");

        var refusal = Result(perRequest, MisCasedCallId, "tools/call");
        var refusalText = string.Concat(refusal.GetProperty("content").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "text")
            .Select(x => x.GetProperty("text").GetString()));
        Assert.True(refusal.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True &&
                    refusalText.Contains("'Workspace' (did you mean 'workspace'?)", StringComparison.Ordinal),
            $"A tools/call naming 'Workspace' returned {refusal.GetRawText()}, expected a tool error naming 'workspace' (D24)");

        Log.Information("{Server} answered {Revision}: {Count} tool(s), tools/list {Bytes} bytes; {PerRequestRevision}: " +
                        "skill {Skill}, tools/list {PerRequestBytes} bytes, mis-cased call refused",
            serverName, HandshakeRevision, tools.Count, tools.Bytes, PerRequestRevision, SkillName, perRequestTools.Bytes);

        return new ServerAnswers(tools.Count, tools.Bytes, perRequestTools.Bytes);
    }

    /// <summary>
    /// Asserts that a <c>tools/list</c> result names exactly <see cref="ExpectedToolNames"/>, and returns
    /// how many it named and its size.
    /// </summary>
    /// <remarks>
    /// Every session that attaches the server pays for this payload in context, so its size is reported
    /// on every build: a tool or description that grows it shows up here first.
    /// </remarks>
    static (int Count, int Bytes) AssertToolNames(JsonElement result, string request)
    {
        var toolsElement = result.GetProperty("tools");
        Assert.True(toolsElement.ValueKind == JsonValueKind.Array,
            $"{request} returned a '{toolsElement.ValueKind}' for 'tools', expected an array");

        var toolNames = toolsElement.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var expected = ExpectedToolNames.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        Assert.True(toolNames.SequenceEqual(expected, StringComparer.Ordinal),
            $"{request} returned [{string.Join(", ", toolNames)}], expected [{string.Join(", ", expected)}]");

        return (toolNames.Length, Encoding.UTF8.GetByteCount(result.GetRawText()));
    }

    /// <summary>The <c>result</c> of one response, or a failure that quotes the error it carried instead.</summary>
    static JsonElement Result(IReadOnlyDictionary<int, JsonElement> responses, int id, string request)
    {
        var response = responses[id];
        Assert.True(response.TryGetProperty("result", out var result),
            $"{request} failed: {response.GetRawText()}");

        return result;
    }

    const string HandshakeRevision = "2025-06-18";

    /// <summary>The revision without an <c>initialize</c> handshake, and the one Claude Code loads MCP skills over.</summary>
    const string PerRequestRevision = "2026-07-28";

    const string SkillsExtension = "io.modelcontextprotocol/skills";
    const string TasksExtension = "io.modelcontextprotocol/tasks";
    const string SkillName = "bitbucket-pull-requests";
    const string SkillUri = $"skill://{SkillName}/SKILL.md";

    const int InitializeId = 1;
    const int ToolsListId = 2;
    const int DiscoverId = 11;
    const int PerRequestToolsListId = 12;
    const int SkillsListId = 13;
    const int MisCasedCallId = 14;

    /// <summary>The 2025-06-18 exchange: initialize, initialized, tools/list.</summary>
    /// <remarks>
    /// The literal ids must stay in sync with the id constants; the JSON is written out verbatim
    /// rather than interpolated so it reads exactly as it goes on the wire.
    /// </remarks>
    static readonly string[] HandshakeRequests =
    [
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}""",
        """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
        """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
    ];

    /// <summary>The 2026-07-28 exchange: server/discover, tools/list, skills/list and one refused tools/call.</summary>
    /// <remarks>
    /// Verbatim like <see cref="HandshakeRequests"/>. There is no handshake on this revision: each
    /// request carries the revision, the client's capabilities and its name in <c>_meta</c>, and
    /// without the capabilities the server answers -32602.
    /// </remarks>
    static readonly string[] PerRequestRequests =
    [
        """{"jsonrpc":"2.0","id":11,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":12,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":13,"method":"skills/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}},"name":"getPullRequest","arguments":{"repository":"x","pullRequestId":1,"Workspace":"acme"}}}""",
    ];

    /// <summary>
    /// Spawns the server, writes <paramref name="requests"/> and returns the responses to
    /// <paramref name="ids"/>, keyed by JSON-RPC id.
    /// </summary>
    /// <remarks>
    /// stdin is deliberately held open until every response has been read: the stdio transport
    /// tears down as soon as stdin hits EOF and drops whatever is still in flight, so closing
    /// stdin first loses responses. Responses are matched by id because the order is not
    /// guaranteed. The skill switch is taken out of the child's environment, so that the default -
    /// what a user who sets nothing gets - is what is tested.
    /// </remarks>
    IReadOnlyDictionary<int, JsonElement> RunExchange(ServerUnderTest server, IReadOnlyList<string> requests, IReadOnlyList<int> ids)
    {
        var startInfo = new ProcessStartInfo
                        {
                            FileName = server.FileName,
                            Arguments = server.Arguments,
                            WorkingDirectory = server.WorkingDirectory,
                            UseShellExecute = false,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            // Without a BOM: with one, the first request comes back as a -32700 parse error.
                            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        };
        startInfo.Environment.Remove("BITBUCKET_MCP_SKILLS");
        startInfo.Environment.Remove("CLAUDE_PLUGIN_OPTION_BITBUCKET_MCP_SKILLS");

        var responses = new Dictionary<int, JsonElement>();
        var diagnostics = new List<string>();
        Exception readerFailure = null;

        using var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                return;
            }

            lock (diagnostics)
            {
                diagnostics.Add(e.Data);
            }
        };

        Log.Information("Starting {Executable} {Arguments}", server.FileName, server.Arguments);
        process.Start();
        process.BeginErrorReadLine();

        var reader = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value))
                    {
                        lock (responses)
                        {
                            responses[value] = document.RootElement.Clone();
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                readerFailure = exception;
            }
        }) { IsBackground = true };
        reader.Start();

        try
        {
            foreach (var request in requests)
            {
                process.StandardInput.WriteLine(request);
                process.StandardInput.Flush();
            }

            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (responses)
                {
                    if (ids.All(responses.ContainsKey))
                    {
                        break;
                    }
                }

                if (readerFailure != null)
                {
                    throw new InvalidOperationException(
                        $"Reading the server's stdout failed.{FormatDiagnostics(diagnostics)}", readerFailure);
                }

                if (process.HasExited && stopwatch.Elapsed > TimeSpan.FromSeconds(1))
                {
                    throw new InvalidOperationException(
                        $"The server exited with code {process.ExitCode} before answering." +
                        FormatDiagnostics(diagnostics));
                }

                Assert.True(stopwatch.Elapsed < SmokeTestTimeout,
                    $"Timed out after {SmokeTestTimeout.TotalSeconds:0} s waiting for the responses to ids " +
                    $"{string.Join(", ", ids)}.{FormatDiagnostics(diagnostics)}");

                Thread.Sleep(millisecondsTimeout: 25);
            }

            lock (responses)
            {
                return new Dictionary<int, JsonElement>(responses);
            }
        }
        finally
        {
            // Only now: EOF on stdin is the server's shutdown signal.
            TryCloseInput(process);

            if (!process.WaitForExit(milliseconds: 5000))
            {
                Log.Warning("Server did not exit after stdin was closed; killing it");
                process.Kill(entireProcessTree: true);
            }

            reader.Join(TimeSpan.FromSeconds(5));
        }
    }

    static void TryCloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The server may already have gone away.
        }
    }

    static string FormatDiagnostics(List<string> diagnostics)
    {
        lock (diagnostics)
        {
            return diagnostics.Count == 0
                ? string.Empty
                : Environment.NewLine + "Server stderr:" + Environment.NewLine + string.Join(Environment.NewLine, diagnostics);
        }
    }

    string ICreateGitHubRelease.Name => $"v{Version}";

    /// <summary>A version with a pre-release suffix (1.0.0-rc.1, 0.0.1-test) never gets marked "Latest".</summary>
    bool ICreateGitHubRelease.Prerelease => Version.Contains('-');

    IEnumerable<AbsolutePath> ICreateGitHubRelease.AssetFiles => ArchivesDirectory.GlobFiles("*.zip", "*.tar.gz");

    /// <summary>
    /// The release body is read from here rather than from CHANGELOG.md directly.
    /// </summary>
    /// <remarks>
    /// <c>ICreateGitHubRelease</c> builds the body with <c>ChangelogTasks.ExtractChangelogSectionNotes</c>,
    /// which only recognises <c>## </c> headings and stops a section at the first line that is not a
    /// bullet. Our changelog uses <c>#</c> headings (the format <c>ReleaseNotesParser</c> - the version
    /// authority - expects) and wraps its bullets over several lines, so pointed at CHANGELOG.md that
    /// helper finds nothing and the release ships with an empty body. <see cref="WriteReleaseNotes"/>
    /// rewrites the top section into the shape it does understand.
    /// </remarks>
    string IHasChangelog.ChangelogFile => ReleaseNotesFile;

    // Both actions run before the inherited release logic: actions are appended in call order.
    Target ICreateGitHubRelease.CreateGitHubRelease => _ => _
        .Executes(AssertReleaseTagMatchesChangelogVersion)
        .Executes(WriteReleaseNotes)
        .Inherit<ICreateGitHubRelease>();

    /// <summary>
    /// Rewrites the newest CHANGELOG.md section into <see cref="ReleaseNotesFile"/> as a
    /// <c>## version</c> heading followed by one single-line bullet per entry, which is the only
    /// shape <c>ExtractChangelogSectionNotes</c> reads back in full.
    /// </summary>
    void WriteReleaseNotes()
    {
        var bullets = new List<string>();

        foreach (var line in LatestReleaseNotes.Notes)
        {
            // A "- " line opens a new entry; every other line is the continuation of a wrapped one.
            // The leading prose paragraph has no bullet to continue, so it becomes an entry itself.
            if (line.StartsWith("- ", StringComparison.Ordinal) || bullets.Count == 0)
            {
                bullets.Add(line.StartsWith("- ", StringComparison.Ordinal) ? line[2..] : line);
            }
            else
            {
                bullets[^1] += " " + line;
            }
        }

        var lines = new List<string> { $"## {Version}" };
        lines.AddRange(bullets.Select(x => $"- {x}"));

        ReleaseNotesFile.Parent.CreateDirectory();
        ReleaseNotesFile.WriteAllLines(lines.ToArray());

        Log.Information("Wrote {Count} release note(s) to {File}", bullets.Count, ReleaseNotesFile);
    }

    /// <summary>
    /// In CI the git tag is what people see; CHANGELOG.md is what the build believes. If the two
    /// disagree the release would be named after one and contain the other, so fail loudly.
    /// </summary>
    void AssertReleaseTagMatchesChangelogVersion()
    {
        if (GitHubActions.Instance == null)
        {
            Log.Warning("Not running in GitHub Actions - skipping the release tag check");
            return;
        }

        var expected = $"v{Version}";
        var actual = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

        Assert.True(actual == expected,
            $"Refusing to publish: the workflow ran for ref '{actual}' but CHANGELOG.md says the version " +
            $"is {Version} (tag '{expected}'). Tag the commit that carries the matching CHANGELOG entry.");
    }
}
