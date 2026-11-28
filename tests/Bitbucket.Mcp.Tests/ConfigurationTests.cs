using Bitbucket.Mcp.Authentication;
using Bitbucket.Mcp.Configuration;

using Microsoft.Extensions.Logging;


namespace Bitbucket.Mcp.Tests;

/// <summary>
/// The plugin-option layer: which of the two variables that can supply each credential actually
/// does, and what happens when the Claude Code plugin launcher passes a blank one.
/// </summary>
/// <remarks>
/// This is the regression suite for issue #4. The manifest maps every declared option into the
/// server's environment, and an option nobody filled in arrives as the <b>empty string</b> rather
/// than being omitted — so mapping it onto the plain name blanked a credential the user already
/// had. Reading the prefixed name first, with blank treated as absent, is what makes a blank prompt
/// mean "not configured" instead of "configured as nothing".
/// </remarks>
public sealed class ConfigurationTests
{
    private const string Prefix = BitbucketMcpOptions.PluginOptionPrefix;

    /// <summary>
    /// The bug itself: a blank plugin option must not shadow a real ambient value. Every variable
    /// the manifest maps is covered, because the manifest maps all six and any one of them
    /// regressing is the same defect.
    /// </summary>
    [TestCase("BITBUCKET_ACCESS_TOKEN")]
    [TestCase("BITBUCKET_EMAIL")]
    [TestCase("BITBUCKET_API_TOKEN")]
    [TestCase("BITBUCKET_OAUTH_KEY")]
    [TestCase("BITBUCKET_OAUTH_SECRET")]
    [TestCase("BITBUCKET_DEFAULT_WORKSPACE")]
    public void ABlankPluginOptionDoesNotShadowTheAmbientVariable(string name)
    {
        var options = Read((name, "ambient-value"), (Prefix + name, string.Empty));

        Assert.That(ValueOf(options, name), Is.EqualTo("ambient-value"));
    }

    /// <summary>Whitespace is blank too — the launcher trims nothing on its way through.</summary>
    [TestCase("BITBUCKET_ACCESS_TOKEN")]
    [TestCase("BITBUCKET_API_TOKEN")]
    public void AWhitespacePluginOptionIsAlsoTreatedAsAbsent(string name)
    {
        var options = Read((name, "ambient-value"), (Prefix + name, "   "));

        Assert.That(ValueOf(options, name), Is.EqualTo("ambient-value"));
    }

    /// <summary>A prompt the user did fill in still wins — that is the whole point of the option.</summary>
    [TestCase("BITBUCKET_ACCESS_TOKEN")]
    [TestCase("BITBUCKET_EMAIL")]
    [TestCase("BITBUCKET_API_TOKEN")]
    [TestCase("BITBUCKET_OAUTH_KEY")]
    [TestCase("BITBUCKET_OAUTH_SECRET")]
    [TestCase("BITBUCKET_DEFAULT_WORKSPACE")]
    public void AFilledPluginOptionWinsOverTheAmbientVariable(string name)
    {
        var options = Read((name, "ambient-value"), (Prefix + name, "from-the-prompt"));

        Assert.That(ValueOf(options, name), Is.EqualTo("from-the-prompt"));
    }

    [Test]
    public void ThePluginOptionAloneIsEnough()
    {
        var options = Read((Prefix + "BITBUCKET_ACCESS_TOKEN", "only-the-prompt"));

        Assert.That(options.AccessToken, Is.EqualTo("only-the-prompt"));
        Assert.That(options.AccessTokenVariable, Is.EqualTo(Prefix + "BITBUCKET_ACCESS_TOKEN"));
    }

    /// <summary>
    /// The source is reported so <c>status</c> can say which of the two won. Without it the report
    /// reads "set" either way, which is exactly what made the original clobber invisible.
    /// </summary>
    [Test]
    public void TheSourceVariableIsReported()
    {
        Assert.That(Read(("BITBUCKET_ACCESS_TOKEN", "t")).AccessTokenVariable, Is.EqualTo("BITBUCKET_ACCESS_TOKEN"));

        Assert.That(Read((Prefix + "BITBUCKET_ACCESS_TOKEN", "t")).AccessTokenVariable, Is.EqualTo(Prefix + "BITBUCKET_ACCESS_TOKEN"));

        Assert.That(Read().AccessTokenVariable, Is.Null);
    }

    /// <summary>
    /// The consequence the issue is actually about: blanking the top of the precedence chain must
    /// not demote the caller to the mechanism below it.
    /// </summary>
    [Test]
    public void ABlankPluginTokenDoesNotDemoteTheAuthMechanism()
    {
        var options = Read(
            ("BITBUCKET_ACCESS_TOKEN", "ambient-bearer"),
            ("BITBUCKET_EMAIL", "me@example.com"),
            ("BITBUCKET_API_TOKEN", "ambient-api-token"),
            (Prefix + "BITBUCKET_ACCESS_TOKEN", string.Empty),
            (Prefix + "BITBUCKET_EMAIL", string.Empty),
            (Prefix + "BITBUCKET_API_TOKEN", string.Empty));

        var provider = CredentialProviderFactory.CreateStatic(options);

        Assert.That(provider, Is.Not.Null);
        Assert.That(provider.Describe(), Does.Contain("Bearer"));
    }

    /// <summary>
    /// And the whole chain must not be emptied into a browser sign-in nobody asked for, which is
    /// what a plugin install with every prompt left blank used to do.
    /// </summary>
    [Test]
    public void AnAllBlankPluginInstallLeavesAnAmbientCredentialIntact()
    {
        var options = Read(
            ("BITBUCKET_EMAIL", "me@example.com"),
            ("BITBUCKET_API_TOKEN", "ambient-api-token"),
            (Prefix + "BITBUCKET_ACCESS_TOKEN", string.Empty),
            (Prefix + "BITBUCKET_EMAIL", string.Empty),
            (Prefix + "BITBUCKET_API_TOKEN", string.Empty),
            (Prefix + "BITBUCKET_OAUTH_KEY", string.Empty),
            (Prefix + "BITBUCKET_OAUTH_SECRET", string.Empty),
            (Prefix + "BITBUCKET_DEFAULT_WORKSPACE", string.Empty));

        var provider = CredentialProviderFactory.CreateStatic(options);

        Assert.That(provider, Is.Not.Null);
        Assert.That(provider.Describe(), Does.Contain("Basic"));
    }

    /// <summary>The credential names the variable it came from, so the report cannot mislead.</summary>
    [Test]
    public void TheCredentialDescriptionNamesThePluginVariableWhenThatIsWhatSuppliedIt()
    {
        var bearer = CredentialProviderFactory.CreateStatic(
            Read((Prefix + "BITBUCKET_ACCESS_TOKEN", "t")));

        Assert.That(bearer, Is.Not.Null);
        Assert.That(bearer.Describe(), Does.Contain(Prefix + "BITBUCKET_ACCESS_TOKEN"));

        var basic = CredentialProviderFactory.CreateStatic(Read(
            (Prefix + "BITBUCKET_EMAIL", "me@example.com"),
            ("BITBUCKET_API_TOKEN", "ambient")));

        Assert.That(basic, Is.Not.Null);

        // Mixed sources are the confusing case, so both are named individually.
        Assert.That(basic.Describe(), Does.Contain(Prefix + "BITBUCKET_EMAIL"));
        Assert.That(basic.Describe(), Does.Contain("+ BITBUCKET_API_TOKEN"));
    }

    /// <summary>
    /// No part of a credential ever reaches the description, whichever variable supplied it.
    /// </summary>
    [Test]
    public void TheDescriptionNeverContainsTheCredential()
    {
        var provider = CredentialProviderFactory.CreateStatic(
            Read((Prefix + "BITBUCKET_ACCESS_TOKEN", "super-secret-value")));

        Assert.That(provider, Is.Not.Null);
        Assert.That(provider.Describe(), Does.Not.Contain("super-secret-value"));
    }

    /// <summary>
    /// Variables the manifest does not declare are read from the environment alone. The prefix is
    /// the plugin launcher's half of a contract, not a general-purpose override anyone sets by hand.
    /// </summary>
    [Test]
    public void UnmappedVariablesAreNotReadThroughThePluginLayer()
    {
        var options = Read(
            (Prefix + "BITBUCKET_MCP_MAX_LOG_LINES", "7"),
            (Prefix + "BITBUCKET_OAUTH_CALLBACK_HOST", "::1"));

        Assert.That(options.MaxLogLines, Is.EqualTo(BitbucketMcpOptions.DefaultMaxLogLines));
        Assert.That(options.OAuthCallbackHost, Is.EqualTo(BitbucketMcpOptions.DefaultOAuthCallbackHost));
    }

    /// <summary>
    /// The character budgets (D27) default to what keeps a result inline in Claude Code, and a
    /// value outside 1,000–10,000,000 falls back to that default like every other number here.
    /// </summary>
    [TestCase("BITBUCKET_MCP_MAX_DIFF_CHARS", null, BitbucketMcpOptions.DefaultMaxDiffChars)]
    [TestCase("BITBUCKET_MCP_MAX_DIFF_CHARS", "120000", 120_000)]
    [TestCase("BITBUCKET_MCP_MAX_DIFF_CHARS", "999", BitbucketMcpOptions.DefaultMaxDiffChars)]
    [TestCase("BITBUCKET_MCP_MAX_DIFF_CHARS", "forty thousand", BitbucketMcpOptions.DefaultMaxDiffChars)]
    [TestCase("BITBUCKET_MCP_MAX_LOG_CHARS", null, BitbucketMcpOptions.DefaultMaxLogChars)]
    [TestCase("BITBUCKET_MCP_MAX_LOG_CHARS", "1000", 1_000)]
    [TestCase("BITBUCKET_MCP_MAX_LOG_CHARS", "10000001", BitbucketMcpOptions.DefaultMaxLogChars)]
    public void TheCharacterBudgetsAreReadFromTheEnvironment(string name, string? value, int expected)
    {
        var options = Read((name, value));
        var actual = name == "BITBUCKET_MCP_MAX_DIFF_CHARS" ? options.MaxDiffChars : options.MaxLogChars;

        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(BitbucketMcpOptions.DefaultMaxResultChars, Is.LessThan(50_000));
    }

    /// <summary>D26: the shipped skill is served over MCP unless something turns it off.</summary>
    [Test]
    public void TheSkillIsServedByDefault()
    {
        Assert.That(Read().ServeSkills, Is.True);
        Assert.That(Read(("BITBUCKET_MCP_SKILLS", "sometimes")).ServeSkills, Is.True, "An unreadable flag keeps its default, as every other flag does.");
    }

    [TestCase("off")]
    [TestCase("0")]
    [TestCase("false")]
    [TestCase("NO")]
    public void ServingTheSkillCanBeTurnedOff(string value)
    {
        Assert.That(Read(("BITBUCKET_MCP_SKILLS", value)).ServeSkills, Is.False);
    }

    /// <summary>
    /// The plugin fixes <c>off</c> under the prefixed name, which is read first: the plugin installs
    /// the skill itself, so its answer wins over whatever the environment says.
    /// </summary>
    [Test]
    public void ThePluginsFixedSkillSettingWinsOverTheAmbientOne()
    {
        Assert.That(Read((Prefix + "BITBUCKET_MCP_SKILLS", "off"), ("BITBUCKET_MCP_SKILLS", "on")).ServeSkills, Is.False);
        Assert.That(Read((Prefix + "BITBUCKET_MCP_SKILLS", ""), ("BITBUCKET_MCP_SKILLS", "off")).ServeSkills, Is.False, "A blank plugin value is absent here too.");
    }

    /// <summary>
    /// A value the server cannot use still falls back to its default, and is now recorded: the
    /// variable, the value, what it takes and the default used, so that start-up can warn about it
    /// and <c>status</c> can list it.
    /// </summary>
    [TestCase("BITBUCKET_MCP_MAX_DIFF_CHARS", "40k", "a whole number from 1000 to 10000000", "40000")]
    [TestCase("BITBUCKET_MCP_MAX_LOG_LINES", "0", "a whole number from 1 to 5000", "200")]
    [TestCase("BITBUCKET_OAUTH_CALLBACK_PORT", "70000", "a whole number from 1 to 65535", "33418")]
    [TestCase("BITBUCKET_MCP_NO_BROWSER", "maybe", "one of 1, true, yes, on, 0, false, no or off", "off")]
    [TestCase("BITBUCKET_MCP_SKILLS", "sometimes", "one of 1, true, yes, on, 0, false, no or off", "on")]
    [TestCase(
        "BITBUCKET_MCP_LOG_LEVEL",
        "Verbose",
        "a log level: Trace, Debug, Information, Warning, Error, Critical or None",
        "Information")]
    public void AValueThatCannotBeUsedIsRecorded(string variable, string value, string expected, string fallback) =>
        Assert.That(
            Expect.Single(Read((variable, value)).RejectedValues),
            Is.EqualTo(new RejectedValue(variable, value, expected, fallback)));

    [Test]
    public void ARejectedValueFallsBackAndSaysSoInOneSentence()
    {
        var options = Read(("BITBUCKET_MCP_MAX_DIFF_CHARS", " 40k "));

        Assert.That(options.MaxDiffChars, Is.EqualTo(BitbucketMcpOptions.DefaultMaxDiffChars));
        Assert.That(Expect.Single(options.RejectedValues).Message, Is.EqualTo(
            "BITBUCKET_MCP_MAX_DIFF_CHARS was set to '40k', which is not a whole number from 1000 to 10000000; " +
            "it was ignored, and the default 40000 is used instead."));
    }

    /// <summary>The variable named is the one to change: the plugin's, when the plugin supplied it.</summary>
    [Test]
    public void APluginOptionThatCannotBeUsedIsNamedByItsPluginVariable()
    {
        var options = Read((Prefix + "BITBUCKET_MCP_SKILLS", "sometimes"));

        Assert.That(options.ServeSkills, Is.True);
        Assert.That(Expect.Single(options.RejectedValues).Variable, Is.EqualTo(Prefix + "BITBUCKET_MCP_SKILLS"));
    }

    /// <summary>
    /// Unset and usable values record nothing, and neither does a credential, which is never
    /// validated and so can never be echoed.
    /// </summary>
    [Test]
    public void OnlyAParsedValueThatCannotBeUsedIsRecorded()
    {
        Assert.That(Read().RejectedValues, Is.Empty);

        Assert.That(
            Read(
                ("BITBUCKET_MCP_MAX_DIFF_CHARS", "20000"),
                ("BITBUCKET_MCP_NO_BROWSER", "yes"),
                ("BITBUCKET_MCP_LOG_LEVEL", "debug"),
                ("BITBUCKET_ACCESS_TOKEN", "not a token at all"),
                ("BITBUCKET_OAUTH_CALLBACK_HOST", "not a host either")).RejectedValues,
            Is.Empty);
    }

    /// <summary>Start-up logs one warning for each rejected value, and nothing else.</summary>
    [Test]
    public void StartUpWarnsOncePerRejectedValue()
    {
        var options = Read(("BITBUCKET_MCP_MAX_DIFF_CHARS", "40k"), ("BITBUCKET_MCP_NO_BROWSER", "maybe"));
        var logger = new RecordingLogger();

        McpServerSetup.ReportRejectedValues(logger, options);

        Assert.That(logger.Entries, Has.Count.EqualTo(2));
        Assert.That(logger.Entries, Is.EqualTo(options.RejectedValues.Select(rejected => (LogLevel.Warning, rejected.Message))));
    }

    /// <summary>Keeps what is logged, level and message, for the warning test.</summary>
    private sealed class RecordingLogger : ILogger
    {
        internal List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static BitbucketMcpOptions Read(params (string Name, string? Value)[] variables)
    {
        var map = variables.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);

        return BitbucketMcpOptions.FromEnvironment(name => map.GetValueOrDefault(name));
    }

    private static string? ValueOf(BitbucketMcpOptions options, string name) => name switch
    {
        "BITBUCKET_ACCESS_TOKEN" => options.AccessToken,
        "BITBUCKET_EMAIL" => options.Email,
        "BITBUCKET_API_TOKEN" => options.ApiToken,
        "BITBUCKET_OAUTH_KEY" => options.OAuthKey,
        "BITBUCKET_OAUTH_SECRET" => options.OAuthSecret,
        "BITBUCKET_DEFAULT_WORKSPACE" => options.DefaultWorkspace,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a manifest-mapped variable."),
    };
}
