using Bitbucket.Mcp.Http;

namespace Bitbucket.Mcp.Tests.Http;

/// <summary>
/// The cadence every long wait polls Bitbucket at (D28): quick at first, when an answer is most
/// likely, then backing off so that an hour of waiting stays far inside the rate limit.
/// </summary>
public sealed class PollScheduleTests
{
    private static readonly TimeSpan[] TwentyFiveSeconds =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)];

    [Test]
    public void TheScheduleStartsAtFiveSecondsAndIsCutToFitTheBudget()
    {
        Assert.That(PollSchedule.Backoff(TimeSpan.FromSeconds(25)), Is.EqualTo(TwentyFiveSeconds));
    }

    [Test]
    public void ANothingBudgetMeansOneLookAndNoWait()
    {
        Assert.That(PollSchedule.Backoff(TimeSpan.Zero), Is.Empty);
    }

    /// <summary>
    /// Bitbucket allows 1,000 authenticated repository requests an hour. An hour of waiting at this
    /// cadence takes about an eighth of that, so a few waits at once still leave room for the work.
    /// </summary>
    [Test]
    public void AnHourOfWaitingAddsUpToTheHourAndStaysFarInsideTheRateLimit()
    {
        var delays = PollSchedule.Backoff(TimeSpan.FromHours(1));

        Assert.That(delays.Aggregate(TimeSpan.Zero, static (total, delay) => total + delay), Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(delays[0], Is.EqualTo(PollSchedule.FirstDelay));
        Assert.That(delays, Is.All.LessThanOrEqualTo(PollSchedule.LongestDelay));
        Assert.That(delays[..^1], Is.Ordered);
        Assert.That(delays.Length + 1, Is.LessThan(125));
    }
}
