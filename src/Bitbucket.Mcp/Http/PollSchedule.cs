namespace Bitbucket.Mcp.Http;

/// <summary>
/// The delays a long wait sleeps between its looks at Bitbucket (D28).
/// </summary>
/// <remarks>
/// <para>
/// Quick at first, because the likeliest answers come early — a build that was nearly done, a
/// merge that only ran past Bitbucket's synchronous timeout — then backing off to one look every
/// 30 seconds. Bitbucket allows 1,000 authenticated requests an hour for repository data, and an
/// hour at this cadence is about 120 looks, so several waits at once still leave room for the work
/// they are waiting on.
/// </para>
/// <para>
/// A budget is the sum of the delays, not a reading of the clock. The time each request takes
/// comes on top of it, and a test clock whose timers fire at once can drive an hour-long wait
/// without ever moving.
/// </para>
/// </remarks>
internal static class PollSchedule
{
    /// <summary>The first delay, and the one every schedule starts from.</summary>
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);

    /// <summary>The delay the schedule doubles up to and then keeps.</summary>
    internal static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The delays that fill <paramref name="budget"/>: 5, 10, 20, then 30 seconds each, with the
    /// last one cut short so that they add up to the budget exactly. An empty schedule — a zero
    /// budget — means one look and no wait.
    /// </summary>
    internal static TimeSpan[] Backoff(TimeSpan budget)
    {
        var delays = new List<TimeSpan>();
        var next = FirstDelay;

        for (var remaining = budget; remaining > TimeSpan.Zero; remaining -= delays[^1])
        {
            delays.Add(next < remaining ? next : remaining);
            next = next * 2 < LongestDelay ? next * 2 : LongestDelay;
        }

        return [.. delays];
    }
}
