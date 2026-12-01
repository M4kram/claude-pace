using ClaudePace.Core;

namespace ClaudePace.Core.Tests;

public class UsageTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-22T02:00:00Z");

    const string Sample = """
        You are currently using your subscription to power your Claude Code usage

        Current session: 8% used · resets Nov 22 at 3:59am (Africa/Casablanca)
        Current week (all models): 37% used · resets Nov 25 at 7:59am (Africa/Casablanca)
        Current week (Fable): 12% used · resets Nov 25 at 7:59am (Africa/Casablanca)
        """;

    static UsageSnapshot ParseSample() => UsageParser.Parse(Sample, Now)!;

    static DateTime InCasablanca(DateTimeOffset d) => TimeZoneInfo.ConvertTime(d, Zones.Find("Africa/Casablanca")).DateTime;

    [Fact]
    public void ReadsWeeklyAndSessionPercent()
    {
        var s = ParseSample();
        Assert.Equal(37, s.WeeklyPercent);
        Assert.Equal(8, s.SessionPercent);
        Assert.Equal("Africa/Casablanca", s.TimeZoneId);
    }

    [Fact]
    public void ReadsResetTimesInTheReportedTimeZone()
    {
        var s = ParseSample();
        Assert.Equal(new DateTime(2026, 11, 25, 7, 59, 0), InCasablanca(s.ResetsAt));
        Assert.Equal(new DateTime(2026, 11, 22, 3, 59, 0), InCasablanca(s.SessionResetsAt!.Value));
    }

    [Fact]
    public void ReadsTheJsonEnvelope()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { type = "result", is_error = false, result = Sample });
        var result = UsageParser.Interpret(json, Now);
        Assert.Null(result.Error);
        Assert.Equal(37, result.Snapshot!.WeeklyPercent);
    }

    [Fact]
    public void ReportsNotSignedIn()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { is_error = true, result = "Not logged in · Please run /login" });
        var result = UsageParser.Interpret(json, Now);
        Assert.Equal(FetchErrorKind.NotSignedIn, result.Error!.Kind);
        Assert.Contains("claude auth login", result.Error.Hint);
    }

    [Fact]
    public void ReportsUnreadableOutput()
    {
        var result = UsageParser.Interpret("something else entirely", Now);
        Assert.Equal(FetchErrorKind.Unreadable, result.Error!.Kind);
    }

    [Theory]
    [InlineData("Current week (all models): 12% used · resets 9:30pm (UTC)", 21, 30, 0)]   // later today
    [InlineData("Current week (all models): 12% used · resets 1am (UTC)", 1, 0, 1)]         // already past today: tomorrow
    public void ReadsTimeOnlyResets(string line, int hour, int minute, int daysAhead)
    {
        var s = UsageParser.Parse(line, Now)!;
        var expected = new DateTimeOffset(2026, 11, 22 + daysAhead, hour, minute, 0, TimeSpan.Zero);
        Assert.Equal(expected, s.ResetsAt);
    }

    [Fact]
    public void RollsJanuaryResetIntoNextYear()
    {
        var lateDecember = DateTimeOffset.Parse("2026-12-30T10:00:00Z");
        var s = UsageParser.Parse("Current week (all models): 80% used · resets Jan 2 at 8am (UTC)", lateDecember)!;
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero), s.ResetsAt);
    }

    [Fact]
    public void UsesFallbackResetWhenLineHasNone()
    {
        var fallback = Now.AddDays(3);
        var s = UsageParser.Parse("Current week (all models): 50% used", Now, fallback)!;
        Assert.Equal(fallback, s.ResetsAt);
    }

    [Fact]
    public void WeeklyTargetIsTimeElapsedSinceReset()
    {
        var reset = Now.AddDays(3.25);          // 3.75 days into the week
        var pace = Pace.At(reset, Now);
        Assert.Equal(3.75 / 7 * 100, pace.Target, 6);
        Assert.Equal(4, pace.Day);
        Assert.Equal(3.25, pace.DaysLeft, 6);
    }

    [Fact]
    public void OldResetMovesIntoCurrentWeek()
    {
        var s = ParseSample() with { ResetsAt = Now.AddDays(-1) };
        Assert.Equal(Now.AddDays(6), s.CurrentReset(Now));
        Assert.False(s.IsSameWeek(Now));
    }

    [Fact]
    public void SessionPaceUsesTheFiveHourWindow()
    {
        var s = ParseSample() with { SessionResetsAt = Now.AddHours(2) };  // 3 of 5 hours gone
        var session = SessionPace.From(s, Now)!;
        Assert.Equal(8, session.Used);
        Assert.Equal(60, session.Target!.Value, 6);
        Assert.Equal("resets in 2h 0m", session.ResetText(Now));
    }

    [Fact]
    public void ExpiredSessionCountsAsZero()
    {
        var s = ParseSample() with { SessionResetsAt = Now.AddMinutes(-1) };
        var session = SessionPace.From(s, Now)!;
        Assert.Equal(0, session.Used);
        Assert.Null(session.Reset);
        Assert.Equal("starts with your next message", session.ResetText(Now));
    }

    [Theory]
    [InlineData(20, VerdictLevel.Under)]
    [InlineData(55, VerdictLevel.OnPace)]
    [InlineData(64, VerdictLevel.Over)]
    [InlineData(80, VerdictLevel.WayOver)]
    [InlineData(96, VerdictLevel.AlmostOut)]
    public void VerdictBands(double used, VerdictLevel expected)
    {
        var pace = Pace.At(Now.AddDays(3.25), Now);   // target ≈ 53.6%
        Assert.Equal(expected, Verdict.For(used, pace, "Wednesday").Level);
    }

    [Fact]
    public void SnapshotRoundTripsThroughJson()
    {
        var s = ParseSample();
        var json = System.Text.Json.JsonSerializer.Serialize(s, UsageSnapshot.Json);
        Assert.Contains("\"weeklyPercent\"", json);
        Assert.Equal(s, System.Text.Json.JsonSerializer.Deserialize<UsageSnapshot>(json, UsageSnapshot.Json));
    }

    [Fact]
    public void SparkHasTenRaysThatRepeatEvery72Degrees()
    {
        var rays = Spark.Rays(10).ToList();
        Assert.Equal(10, rays.Count);
        var rotated = Spark.Rays(10, Spark.PeriodDegrees).ToList();
        Assert.Equal(rays[2].Angle, rotated[0].Angle, 6);
        Assert.Equal(rays[2].End, rotated[0].End, 6);
    }
}
