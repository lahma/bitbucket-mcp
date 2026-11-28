using System.Text;
using System.Text.Json.Nodes;

using Bitbucket.Mcp.Tools;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Bitbucket.Mcp.Tests.Tools;

// The Skills extension is experimental in the SDK (D26); this file is its client.
#pragma warning disable MCPEXP005

/// <summary>
/// The shipped skill, served over MCP through the Skills extension (D26) — read the way a host
/// reads it, by a real <see cref="McpClient"/> on the revision Claude Code loads MCP skills over.
/// </summary>
/// <remarks>
/// The repository file stays the reference: <see cref="AgentSkillTests"/> holds it to the tool
/// inventory, and these hold what the binary serves to that file, byte for byte. The served copy is
/// embedded at build time, so a skill edited without a rebuild is the one thing that could tell them
/// apart, and a test run always rebuilds.
/// </remarks>
public class ServedSkillTests
{
    /// <summary>The revision Claude Code loads MCP skills over, and only over.</summary>
    private const string SkillsProtocolVersion = "2026-07-28";

    [Test]
    public async Task TheServerDeclaresTheSkillsExtensionAndResources()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: true);

        Assert.That(server.Client.NegotiatedProtocolVersion, Is.EqualTo(SkillsProtocolVersion));
        Assert.That(server.Client.ServerCapabilities.SupportsSkills(), Is.True);
        Assert.That(server.Client.ServerCapabilities.Resources, Is.Not.Null, "The extension requires the resources capability.");
    }

    [Test]
    public async Task SkillsListReturnsExactlyTheShippedSkill()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: true);

        var skill = Expect.Single(await server.Client.ListSkillsAsync(cancellationToken: CancellationToken));

        Assert.That(skill.Uri, Is.EqualTo("skill://bitbucket-pull-requests/SKILL.md"));
        Assert.That(skill.Uri, Is.EqualTo(ServedSkill.Uri));
        Assert.That(skill.Name, Is.EqualTo(AgentSkillTests.FrontmatterValue("name")));
        Assert.That(skill.Description, Is.EqualTo(AgentSkillTests.FrontmatterValue("description")));
    }

    [Test]
    public async Task ResourcesReadServesTheRepositoryFileByteForByte()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: true);

        var result = await server.Client.ReadResourceAsync(ServedSkill.Uri, cancellationToken: CancellationToken);

        var contents = Expect.Single(result.Contents);
        Assert.That(contents, Is.InstanceOf<TextResourceContents>());
        Assert.That(contents.MimeType, Is.EqualTo("text/markdown"));
        Assert.That(Encoding.UTF8.GetBytes(((TextResourceContents)contents).Text), Is.EqualTo(File.ReadAllBytes(AgentSkillTests.SkillFile())));
    }

    /// <summary>
    /// What a host checks before the skill reaches a model: the manifest's digest and size against
    /// the bytes read, by the listed entry and by the one <c>skills/get</c> answers for a host that
    /// has only the URI.
    /// </summary>
    [Test]
    public async Task TheServedSkillPassesTheHostsVerification()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: true);

        var listed = Expect.Single(await server.Client.ListSkillsAsync(cancellationToken: CancellationToken));
        var fetched = await server.Client.GetSkillAsync(ServedSkill.Uri, cancellationToken: CancellationToken);
        var read = await server.Client.ReadResourceAsync(ServedSkill.Uri, cancellationToken: CancellationToken);

        Assert.DoesNotThrow(() => SkillVerifier.Verify(listed, ServedSkill.Uri, read));
        Assert.DoesNotThrow(() => SkillVerifier.Verify(fetched, ServedSkill.Uri, read));

        // The SDK's own verifying read, which throws on any mismatch.
        var verified = await server.Client.ReadSkillResourceAsync(listed, ServedSkill.Uri, cancellationToken: CancellationToken);
        Assert.That(verified, Is.Not.Null);
    }

    /// <summary>
    /// <c>BITBUCKET_MCP_SKILLS=off</c>, which the Claude Code plugin sets: the server then serves
    /// nothing but its tools, so a client that has the plugin skill does not list it twice.
    /// </summary>
    [Test]
    public async Task WithServingOffNeitherTheExtensionNorResourcesIsDeclared()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: false);

        var capabilities = server.Client.ServerCapabilities;

        Assert.That(capabilities.SupportsSkills(), Is.False);
        Assert.That(capabilities.Extensions?.ContainsKey(SkillsProtocol.ExtensionId) ?? false, Is.False);
        Assert.That(capabilities.Resources, Is.Null);
        Assert.That(capabilities.Tools, Is.Not.Null);
        Assert.That(await server.Client.ListToolsAsync(cancellationToken: CancellationToken), Has.Count.EqualTo(ToolTestHost.Tools.Count));
    }

    /// <summary>
    /// A host re-parses SKILL.md and compares its frontmatter with the entry's, field for field. The
    /// server's reader handles only what the file uses, so it is held to the Skills package's own.
    /// </summary>
    [Test]
    public void TheServedFrontmatterIsTheOneTheSkillsPackageReads()
    {
        var bytes = File.ReadAllBytes(AgentSkillTests.SkillFile());
        var package = McpServerSkillPackage.Create([new McpServerSkillFile { Path = "SKILL.md", Content = bytes }]);

        Assert.That(JsonNode.DeepEquals(ServedSkill.ReadFrontmatter(Encoding.UTF8.GetString(bytes)), Expect.NotNull(package.Skill.ProtocolSkill).Frontmatter), Is.True);
    }

    [Test]
    public async Task AnUnknownSkillOrFileIsInvalidParams()
    {
        using var handler = new StubHttpMessageHandler();
        await using var server = await StartAsync(handler, serveSkills: true);

        var read = await Expect.CatchAsync<McpProtocolException>(async () => await server.Client.ReadResourceAsync("skill://other/SKILL.md", cancellationToken: CancellationToken));
        var get = await Expect.CatchAsync<McpProtocolException>(async () => await server.Client.GetSkillAsync("skill://other/SKILL.md", cancellationToken: CancellationToken));

        Assert.That(read.ErrorCode, Is.EqualTo(McpErrorCode.InvalidParams));
        Assert.That(get.ErrorCode, Is.EqualTo(McpErrorCode.InvalidParams));
    }

    private static CancellationToken CancellationToken => TestContext.CurrentContext.CancellationToken;

    /// <summary>Nothing here reaches Bitbucket; the handler is only what the tools would call.</summary>
    private static Task<InMemoryServer> StartAsync(StubHttpMessageHandler handler, bool serveSkills) =>
        InMemoryServer.StartAsync(
            () => ToolTestHost.CreateClient(handler),
            ToolTestHost.CreateOptions() with { ServeSkills = serveSkills },
            new McpClientOptions { ProtocolVersion = SkillsProtocolVersion });
}
