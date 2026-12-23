using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Bitbucket.Mcp.Tests;

/// <summary>
/// The versions written by hand outside the two manifests, which <see cref="McpServerManifestTests"/>
/// and <see cref="PluginManifestTests"/> check: the ones <c>README.md</c> tells a user to install, and
/// the fallback of a build without Fallout.
/// </summary>
/// <remarks>
/// v1.1.0 was released with all of them still at 1.0.0, so its README installed the release before it.
/// </remarks>
public class VersionPinTests
{
    [TestCase("package pin", @"@(\d[\w.-]*\w)")]
    [TestCase("archive name", @"bitbucket-mcp-(\d[\w.-]*?)-(?:win|linux|osx)-")]
    public void TheReadmeInstallsTheVersionAuthority(string kind, string pattern)
    {
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot.FullPath, "README.md"));
        var versions = Regex.Matches(readme, pattern).Select(match => match.Groups[1].Value).ToList();

        // Self-check: a pattern that finds nothing is broken, not reassuring.
        Assert.That(versions, Is.Not.Empty, $"Found no {kind} in README.md.");
        Assert.That(versions, Is.All.EqualTo(RepositoryRoot.ChangelogVersion()), $"README.md has a {kind} of another version than CHANGELOG.md.");
    }

    [Test]
    public void TheFallbackVersionIsTheVersionAuthority()
    {
        var fallback = XDocument
            .Load(Path.Combine(RepositoryRoot.FullPath, "Directory.Build.props"))
            .Descendants("VersionPrefix")
            .Single()
            .Value;

        Assert.That(fallback, Is.EqualTo(RepositoryRoot.ChangelogVersion()));
    }
}
