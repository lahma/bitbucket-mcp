using System.Text.Json;

using Bitbucket.Mcp.Configuration;


namespace Bitbucket.Mcp.Tests;

/// <summary>
/// The two Claude Code plugin manifests that make this repository installable with
/// <c>/plugin marketplace add lahma/bitbucket-mcp</c>: <c>.claude-plugin/marketplace.json</c> (the
/// catalog) and <c>.claude-plugin/plugin.json</c> (the plugin itself, whose source is the
/// repository root).
/// </summary>
/// <remarks>
/// <para>
/// One install delivers two things — the shipped skill and the MCP server wired through
/// <c>dnx</c> — and both are described by paths and version strings that nothing else in the build
/// reads back. A skill path that stops resolving ships a plugin with no skill; a <c>dnx</c> pin left
/// behind at release time ships this version's skill driving last version's server. Neither fails
/// anywhere else, which is what this file is for. It is the same argument, and the same shape, as
/// <see cref="McpServerManifestTests"/>.
/// </para>
/// <para>
/// The credential surface is checked rather than restated: the environment block the plugin hands
/// the server has to be exactly the one <c>.mcp/server.json</c> documents, each entry wired to a
/// <c>userConfig</c> option that exists, with secrecy agreeing between the two. A typo in a
/// <c>${user_config.…}</c> placeholder does not fail anywhere — it passes the placeholder itself
/// through as the credential. The one other kind of entry is a fixed setting, and the only ones
/// allowed are those <see cref="FixedSettings"/> names.
/// </para>
/// <para>
/// Read with <see cref="JsonDocument"/> rather than deserialized, for the reason
/// <see cref="McpServerManifestTests"/> gives: the test project runs with
/// <c>JsonSerializerIsReflectionEnabledByDefault=false</c> (D7) and these files have no business in
/// a <c>JsonSerializerContext</c>.
/// </para>
/// </remarks>
public class PluginManifestTests
{
    private const string MarketplacePath = ".claude-plugin/marketplace.json";
    private const string PluginPath = ".claude-plugin/plugin.json";
    private const string ServerManifestPath = ".mcp/server.json";
    private const string ChangelogPath = "CHANGELOG.md";

    /// <summary>The NuGet package `dnx` is told to run — the same id `.mcp/server.json` identifies.</summary>
    private const string PackageId = "bitbucket-mcp";

    private const string Prefix = BitbucketMcpOptions.PluginOptionPrefix;

    /// <summary>
    /// The settings the manifest fixes instead of prompting for, by plain variable name, with their
    /// values — the one exception to "every entry is a <c>${user_config.…}</c> placeholder" (D22).
    /// </summary>
    /// <remarks>
    /// Named here so that the exception cannot grow unnoticed, and so that it can never hold a
    /// credential: a fixed value is a value every install shares. Each still takes the prefix, so
    /// every key in the block does, and it is read first, so it wins over the user's environment.
    /// </remarks>
    private static readonly Dictionary<string, string> FixedSettings = new(StringComparer.Ordinal)
    {
        // D26: the plugin installs the skill as a plugin skill, so the server must not also serve it
        // over MCP, or a client lists it twice.
        ["BITBUCKET_MCP_SKILLS"] = "off",
    };

    /// <summary>
    /// The plugin's source is the repository root, which is what lets the manifest point at the one
    /// canonical <c>SKILL.md</c> under <c>.claude/skills/</c> instead of a second copy. A plugin
    /// cannot reference files outside its own root, so any other source would force a duplicate.
    /// </summary>
    [Test]
    public void TheMarketplaceListsThisRepositoryAsItsOnePlugin()
    {
        var root = RepositoryRoot.FullPath;

        using var marketplace = Read(root, MarketplacePath);
        using var plugin = Read(root, PluginPath);

        Assert.That(marketplace.RootElement.GetProperty("name").GetString(), Is.EqualTo("bitbucket-mcp"));

        Assert.That(string.IsNullOrWhiteSpace(marketplace.RootElement.GetProperty("owner").GetProperty("name").GetString()), Is.False, "A marketplace needs an owner name; users see it before they trust the source.");

        var entries = marketplace.RootElement.GetProperty("plugins").EnumerateArray().ToList();
        var entry = Expect.Single(entries);

        Assert.That(entry.GetProperty("name").GetString(), Is.EqualTo(plugin.RootElement.GetProperty("name").GetString()));
        Assert.That(entry.GetProperty("source").GetString(), Is.EqualTo("./"));
    }

    /// <summary>
    /// <c>CHANGELOG.md</c> is the version authority the whole build reads from, and an explicit
    /// plugin <c>version</c> is what Claude Code keys updates off: leave it behind and users are
    /// told they are already up to date.
    /// </summary>
    [Test]
    public void ThePluginVersionIsTheVersionAuthority()
    {
        var root = RepositoryRoot.FullPath;

        using var plugin = Read(root, PluginPath);

        Assert.That(plugin.RootElement.GetProperty("version").GetString(), Is.EqualTo(ReadChangelogVersion(root)));
    }

    /// <summary>
    /// The bundled server is pinned, not floating. A floating <c>dnx bitbucket-mcp</c> would change
    /// what the plugin runs without the plugin version changing — invisible to <c>/plugin update</c>,
    /// and able to pair this release's skill with a server that no longer matches it.
    /// </summary>
    [Test]
    public void TheBundledServerIsPinnedToThatSameVersion()
    {
        var root = RepositoryRoot.FullPath;
        var version = ReadChangelogVersion(root);

        using var plugin = Read(root, PluginPath);

        var arguments = SingleServer(plugin)
            .GetProperty("args")
            .EnumerateArray()
            .Select(argument => argument.GetString())
            .ToList();

        Assert.That(arguments, Does.Contain($"{PackageId}@{version}"));
    }

    /// <summary>
    /// The manifest names the skill directory explicitly, because the plugin's source is the
    /// repository root and the default <c>skills/</c> scan would otherwise find nothing.
    /// </summary>
    [Test]
    public void EveryDeclaredSkillPathResolvesToASkill()
    {
        var root = RepositoryRoot.FullPath;

        using var plugin = Read(root, PluginPath);

        var paths = plugin.RootElement.GetProperty("skills")
            .EnumerateArray()
            .Select(path => path.GetString()!)
            .ToList();

        Assert.That(paths, Is.Not.Empty);

        foreach (var path in paths)
        {
            Assert.That(path, Does.StartWith("./"));

            var skill = Path.Combine(root, path[2..].Replace('/', Path.DirectorySeparatorChar), "SKILL.md");

            Assert.That(File.Exists(skill), Is.True, $"{PluginPath} declares the skill path '{path}', which has no SKILL.md. The plugin would "
                + "install with no skill at all.");
        }
    }

    /// <summary>
    /// The environment block and <c>.mcp/server.json</c> describe the same server's credentials, and
    /// each value has to reach a <c>userConfig</c> option that exists — an unresolved
    /// <c>${user_config.…}</c> is handed to the server as a literal credential.
    /// </summary>
    [Test]
    public void EveryDocumentedCredentialIsPromptedForAndPassedThrough()
    {
        var root = RepositoryRoot.FullPath;

        using var plugin = Read(root, PluginPath);
        using var server = Read(root, ServerManifestPath);

        var documented = server.RootElement.GetProperty("packages")
            .EnumerateArray()
            .Single(package => package.GetProperty("registryType").GetString() == "nuget")
            .GetProperty("environmentVariables")
            .EnumerateArray()
            .ToDictionary(
                variable => variable.GetProperty("name").GetString()!,
                variable => variable.TryGetProperty("isSecret", out var secret) && secret.GetBoolean(),
                StringComparer.Ordinal);

        var options = plugin.RootElement.GetProperty("userConfig");

        var passed = PassedEnvironment(plugin)
            .Where(entry => !(entry.Key.StartsWith(Prefix, StringComparison.Ordinal) && FixedSettings.ContainsKey(entry.Key[Prefix.Length..])))
            .ToDictionary(StringComparer.Ordinal);

        // The manifest writes to the plugin-option names, never to the plain ones. That is the fix
        // for issue #4 and the entire reason the indirection exists: an option the user never filled
        // in substitutes as the empty string rather than being omitted, so mapping it straight onto
        // BITBUCKET_ACCESS_TOKEN would set that variable to "" in the child process and shadow a
        // value the user already had. With three auth mechanisms in a precedence chain, that does
        // not fail loudly — it silently demotes the caller to the next mechanism down.
        Assert.That(passed.Keys.OrderBy(name => name, StringComparer.Ordinal), Is.EqualTo(documented.Keys
                .Select(name => BitbucketMcpOptions.PluginOptionPrefix + name)
                .OrderBy(name => name, StringComparer.Ordinal)));

        foreach (var name in documented.Keys)
        {
            Assert.That(passed.ContainsKey(name), Is.False, $"The manifest maps {name} directly. An unset option substitutes as the empty string, "
                + $"which would shadow a {name} the user already has in their environment (issue #4). "
                + $"Map it to {BitbucketMcpOptions.PluginOptionPrefix}{name} instead.");
        }

        foreach (var (name, isSecret) in documented)
        {
            var placeholder = passed[BitbucketMcpOptions.PluginOptionPrefix + name];

            Assert.That(placeholder.StartsWith("${user_config.", StringComparison.Ordinal)
                && placeholder.EndsWith('}'), Is.True, $"{name} is passed as '{placeholder}', which is a literal, not a configured value.");

            var key = placeholder["${user_config.".Length..^1];

            Assert.That(options.TryGetProperty(key, out var option), Is.True, $"{name} substitutes '{key}', which no userConfig option declares. The server would receive "
                + "the placeholder text as its credential.");

            var sensitive = option.TryGetProperty("sensitive", out var flag) && flag.GetBoolean();

            Assert.That(sensitive == isSecret, Is.True, $"{name} is {(isSecret ? "secret" : "not secret")} in {ServerManifestPath} but "
                + $"{(sensitive ? "sensitive" : "not sensitive")} in {PluginPath}. A secret that is not marked "
                + "sensitive is written to settings.json in the clear.");
        }
    }

    /// <summary>
    /// The block's one other kind of entry, and why it differs: a fixed value is never blank, so it
    /// cannot shadow anything the way an unfilled prompt does (D22). It carries the prefix anyway, so
    /// that every key in the block does, and it is read through the same plugin-option layer.
    /// </summary>
    [Test]
    public void ThePluginFixesExactlyTheSettingsItNames()
    {
        var root = RepositoryRoot.FullPath;

        using var plugin = Read(root, PluginPath);
        using var server = Read(root, ServerManifestPath);

        var passed = PassedEnvironment(plugin);

        foreach (var name in passed.Keys)
        {
            Assert.That(name, Does.StartWith(Prefix), "Every key the plugin passes carries the plugin-option prefix (D22).");
        }

        var literals = passed
            .Where(entry => !entry.Value.StartsWith("${user_config.", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key[Prefix.Length..], entry => entry.Value, StringComparer.Ordinal);

        Assert.That(literals, Is.EquivalentTo(FixedSettings), $"{PluginPath} passes a fixed value the test does not name. A literal is shared by "
            + "every install: state the exception in FixedSettings, or prompt for it.");

        var credentials = server.RootElement.GetProperty("packages")
            .EnumerateArray()
            .Single(package => package.GetProperty("registryType").GetString() == "nuget")
            .GetProperty("environmentVariables")
            .EnumerateArray()
            .Select(variable => variable.GetProperty("name").GetString()!);

        Assert.That(FixedSettings.Keys.Intersect(credentials, StringComparer.Ordinal), Is.Empty, "A credential must never be a fixed value.");

        // D26, end to end: the block as the plugin hands it over turns serving off, even against an
        // environment that turns it on.
        var options = BitbucketMcpOptions.FromEnvironment(name =>
            passed.TryGetValue(name, out var value) ? value : name == "BITBUCKET_MCP_SKILLS" ? "on" : null);

        Assert.That(options.ServeSkills, Is.False);
    }

    /// <summary>The one server's environment block, by variable name.</summary>
    private static Dictionary<string, string> PassedEnvironment(JsonDocument plugin) =>
        SingleServer(plugin).GetProperty("env")
            .EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal);

    private static JsonDocument Read(string root, string relativePath)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(root, relativePath)));

    /// <summary>The plugin bundles exactly one MCP server; more would need naming here to be meaningful.</summary>
    private static JsonElement SingleServer(JsonDocument plugin)
    {
        var servers = plugin.RootElement.GetProperty("mcpServers").EnumerateObject().ToList();

        Assert.That(servers, Has.Exactly(1).Items);
        return servers[0].Value;
    }

    /// <summary>The version authority: <c>CHANGELOG.md</c>'s first line is a <c># version</c> header.</summary>
    private static string ReadChangelogVersion(string root)
    {
        var first = File.ReadLines(Path.Combine(root, ChangelogPath)).First().Trim();

        Assert.That(first, Does.StartWith("# "));
        return first[2..].Trim();
    }
}
