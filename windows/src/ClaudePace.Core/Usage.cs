using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ClaudePace.Core;

/// <summary>One reading of `claude -p /usage`.</summary>
public sealed record UsageSnapshot
{
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public double WeeklyPercent { get; init; }
    public double? SessionPercent { get; init; }
    public DateTimeOffset ResetsAt { get; init; }
    public DateTimeOffset? SessionResetsAt { get; init; }
    public string TimeZoneId { get; init; } = "UTC";
    public DateTimeOffset FetchedAt { get; init; }

    [JsonIgnore]
    public TimeZoneInfo TimeZone => Zones.Find(TimeZoneId);

    /// <summary>The weekly reset moved forward into the current week (a cached value may be older).</summary>
    public DateTimeOffset CurrentReset(DateTimeOffset now)
    {
        var reset = ResetsAt;
        while (reset <= now) reset += Week;
        return reset;
    }

    /// <summary>True while the weekly percentage still belongs to the running week.</summary>
    public bool IsSameWeek(DateTimeOffset now) => ResetsAt > now;

    /// <summary>5-hour window usage that still applies now (0 once that window has reset).</summary>
    public double? SessionUsed(DateTimeOffset now)
    {
        if (SessionPercent is not double percent) return null;
        if (SessionResetsAt is DateTimeOffset reset && reset <= now) return 0;
        return percent;
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };
}

/// <summary>Where you "should" be if you spread the weekly limit evenly.</summary>
public readonly record struct Pace(DateTimeOffset Reset, double Target, int Day, double DaysLeft)
{
    public static Pace At(DateTimeOffset reset, DateTimeOffset now)
    {
        var week = UsageSnapshot.Week;
        var elapsed = Clamp(now - (reset - week), TimeSpan.Zero, week);
        return new Pace(
            reset,
            elapsed / week * 100,
            Math.Min((int)(elapsed.TotalDays) + 1, 7),
            (week - elapsed).TotalDays);
    }

    internal static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;
}

/// <summary>Where you are in the rolling 5-hour window.</summary>
public sealed record SessionPace(double Used, DateTimeOffset? Reset, double? Target)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    public static SessionPace? From(UsageSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.SessionUsed(now) is not double used) return null;
        if (snapshot.SessionResetsAt is DateTimeOffset reset && reset > now)
        {
            var elapsed = Pace.Clamp(now - (reset - Window), TimeSpan.Zero, Window);
            return new SessionPace(used, reset, elapsed / Window * 100);
        }
        return new SessionPace(used, null, null);
    }

    public VerdictLevel Level =>
        Used >= 90 ? VerdictLevel.AlmostOut
        : Target is double t && Used - t > 15 ? VerdictLevel.Over
        : VerdictLevel.Under;

    public string ResetText(DateTimeOffset now)
    {
        if (Reset is not DateTimeOffset reset) return "starts with your next message";
        var left = reset - now;
        if (left < TimeSpan.FromMinutes(1)) left = TimeSpan.FromMinutes(1);
        return left.TotalHours >= 1
            ? $"resets in {(int)left.TotalHours}h {left.Minutes}m"
            : $"resets in {left.Minutes}m";
    }
}

public enum VerdictLevel { Under, OnPace, Over, WayOver, AlmostOut }

/// <summary>How your weekly usage compares with an even pace.</summary>
public sealed record Verdict(VerdictLevel Level, string Text)
{
    public static Verdict For(double used, Pace pace, string resetDay)
    {
        var diff = used - pace.Target;
        var points = (int)Math.Round(Math.Abs(diff));
        if (used >= 95) return new(VerdictLevel.AlmostOut, $"Almost out. Resets {resetDay}.");
        if (diff > 15) return new(VerdictLevel.WayOver, $"{points}% over pace. Slow down until {resetDay}.");
        if (diff > 5) return new(VerdictLevel.Over, $"{points}% over pace. Maybe ease off a little.");
        if (diff >= -5) return new(VerdictLevel.OnPace, "Right on pace. Keep it steady.");
        return new(VerdictLevel.Under, $"{points}% under pace. Plenty of room.");
    }
}

public enum FetchErrorKind { ClaudeNotFound, TimedOut, NotSignedIn, Unreadable }

public sealed record FetchError(FetchErrorKind Kind, string Message)
{
    public string? Hint => Kind switch
    {
        FetchErrorKind.ClaudeNotFound => "Install Claude Code, then reopen Claude.",
        FetchErrorKind.NotSignedIn => "Run \"claude auth login\" in a terminal, then reopen Claude.",
        _ => null,
    };
}

public sealed record FetchResult(UsageSnapshot? Snapshot, FetchError? Error)
{
    public static FetchResult Ok(UsageSnapshot s) => new(s, null);
    public static FetchResult Fail(FetchErrorKind kind, string message) => new(null, new FetchError(kind, message));
}

/// <summary>Reads the text `claude -p /usage` prints.</summary>
public static class UsageParser
{
    static readonly Regex PercentRx = new(@"(\d+(?:\.\d+)?)\s*%\s*used", RegexOptions.IgnoreCase);
    static readonly Regex ZoneRx = new(@"\(([A-Za-z_]+(?:/[A-Za-z0-9_+\-]+)+|UTC|GMT)\)");
    static readonly Regex ResetRx = new(
        @"resets\s+(?:([A-Za-z]{3,})\.?\s+(\d{1,2})(?:,\s*(\d{4}))?\s+at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)",
        RegexOptions.IgnoreCase);
    static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    /// <summary>Handles the JSON envelope of --output-format json and sorts failures.</summary>
    public static FetchResult Interpret(string stdout, DateTimeOffset now, DateTimeOffset? fallbackReset = null)
    {
        var text = stdout;
        var isError = false;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                text = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            }
        }
        catch (JsonException) { /* plain text output */ }

        if (Parse(text, now, fallbackReset) is UsageSnapshot snapshot) return FetchResult.Ok(snapshot);

        var first = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Claude Code returned nothing.";
        var lower = text.ToLowerInvariant();
        if (isError || lower.Contains("log in") || lower.Contains("login") || lower.Contains("not logged"))
            return FetchResult.Fail(FetchErrorKind.NotSignedIn, first);
        return FetchResult.Fail(FetchErrorKind.Unreadable, first);
    }

    /// <summary>
    /// Reads lines like
    ///   Current session: 8% used · resets Nov 22 at 3:59am (Africa/Casablanca)
    ///   Current week (all models): 37% used · resets Nov 25 at 7:59am (Africa/Casablanca)
    /// </summary>
    public static UsageSnapshot? Parse(string text, DateTimeOffset now, DateTimeOffset? fallbackReset = null)
    {
        var lines = text.Split('\n');
        var weekLines = lines.Where(l => l.Contains("current week", StringComparison.OrdinalIgnoreCase)).ToList();
        var weekLine = weekLines.FirstOrDefault(l => l.Contains("all models", StringComparison.OrdinalIgnoreCase))
                       ?? weekLines.FirstOrDefault();
        if (weekLine is null || Percent(weekLine) is not double weekly) return null;

        var sessionLine = lines.FirstOrDefault(l => l.Contains("current session", StringComparison.OrdinalIgnoreCase));
        var session = sessionLine is null ? null : Percent(sessionLine);

        var (reset, zone) = ResetDate(weekLine, now);
        reset ??= fallbackReset;
        if (reset is null) return null;
        var sessionReset = sessionLine is null ? null : ResetDate(sessionLine, now).Date;

        return new UsageSnapshot
        {
            WeeklyPercent = weekly,
            SessionPercent = session,
            ResetsAt = reset.Value,
            SessionResetsAt = sessionReset,
            TimeZoneId = zone,
            FetchedAt = now,
        };
    }

    public static double? Percent(string line)
    {
        var m = PercentRx.Match(line);
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>"resets Nov 25 at 7:59am (Africa/Casablanca)" or "resets 7:59am (…)" for later today.</summary>
    public static (DateTimeOffset? Date, string ZoneId) ResetDate(string line, DateTimeOffset now)
    {
        var zoneMatch = ZoneRx.Match(line);
        var zoneId = zoneMatch.Success ? zoneMatch.Groups[1].Value : TimeZoneInfo.Local.Id;
        var zone = Zones.Find(zoneId);

        var m = ResetRx.Match(line);
        if (!m.Success) return (null, zoneId);

        var hour = int.Parse(m.Groups[4].Value);
        var minute = m.Groups[5].Success ? int.Parse(m.Groups[5].Value) : 0;
        if (hour == 12) hour = 0;
        if (m.Groups[6].Value.Equals("pm", StringComparison.OrdinalIgnoreCase)) hour += 12;

        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        int year = localNow.Year, month = localNow.Month, day = localNow.Day;
        var hasDate = m.Groups[1].Success;
        if (hasDate)
        {
            var monthIndex = Array.IndexOf(Months, m.Groups[1].Value[..3].ToLowerInvariant());
            if (monthIndex < 0) return (null, zoneId);
            month = monthIndex + 1;
            day = int.Parse(m.Groups[2].Value);
            if (m.Groups[3].Success) year = int.Parse(m.Groups[3].Value);
        }

        DateTimeOffset date;
        try { date = InZone(year, month, day, hour, minute, zone); }
        catch (ArgumentOutOfRangeException) { return (null, zoneId); }

        if (!hasDate && date < now) date = date.AddDays(1);
        if (hasDate && !m.Groups[3].Success && date < now - TimeSpan.FromDays(2))  // "Jan 2" seen in late December
            date = InZone(year + 1, month, day, hour, minute, zone);
        return (date, zoneId);
    }

    static DateTimeOffset InZone(int year, int month, int day, int hour, int minute, TimeZoneInfo zone)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);  // skipped by a clock change
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }
}

public static class Zones
{
    /// <summary>Accepts IANA names like "Africa/Casablanca" (converted on Windows) or Windows names.</summary>
    public static TimeZoneInfo Find(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Local;

    public static string Format(DateTimeOffset date, TimeZoneInfo zone, string pattern) =>
        TimeZoneInfo.ConvertTime(date, zone).ToString(pattern, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>The Claude-style spark: ten rounded rays, long and short alternating (repeats every 72°).</summary>
public static class Spark
{
    public const int RayCount = 10;
    public static readonly double PeriodDegrees = 72;

    /// <summary>A ray from the centre: angle in radians (0 = up), start/end distance, width.</summary>
    public readonly record struct Ray(double Angle, double Start, double End, double Width);

    public static IEnumerable<Ray> Rays(double radius, double rotationDegrees = 0)
    {
        var width = radius * 0.2;
        for (var i = 0; i < RayCount; i++)
        {
            var length = (i % 2 == 0 ? 1.0 : 0.74) * radius;
            var angle = (rotationDegrees * Math.PI / 180) + i * 2 * Math.PI / RayCount;
            // Start past the centre so the rounded ends fill it.
            yield return new Ray(angle, -width / 2, length, width);
        }
    }
}
