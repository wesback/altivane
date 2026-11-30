using System.Globalization;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api;

/// <summary>
/// Injectable application clock over <see cref="TimeProvider"/> anchored to Europe/Brussels
/// for resolving relative ISO-8601 date/time offsets and calendar-month periods deterministically.
/// </summary>
public sealed partial class AppClock
{
    public const string DefaultTimeZoneId = "Europe/Brussels";

    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;

    public AppClock(TimeProvider time, string? timeZoneId = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _zone = ResolveTimeZone(timeZoneId ?? DefaultTimeZoneId);
    }

    public TimeProvider TimeProvider => _time;
    public TimeZoneInfo TimeZone => _zone;
    public DateTimeOffset UtcNow => _time.GetUtcNow();
    public DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _zone);
    public DateOnly Today => DateOnly.FromDateTime(LocalNow.DateTime);

    public string PreviousMonthPeriod() => MonthBounds(-1).Period;

    /// <summary>
    /// Returns the exact first day, last day, and <c>yyyy-MM</c> identifier for the calendar month
    /// offset from <see cref="Today"/> (e.g. -1 for the previous completed calendar month).
    /// </summary>
    public (DateOnly Start, DateOnly End, string Period) MonthBounds(int monthOffset)
    {
        var anchor = new DateOnly(Today.Year, Today.Month, 1).AddMonths(monthOffset);
        var end = new DateOnly(anchor.Year, anchor.Month, DateTime.DaysInMonth(anchor.Year, anchor.Month));
        return (anchor, end, anchor.ToString("yyyy-MM", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Resolves a signed ISO-8601 date duration offset (e.g. <c>P0D</c>, <c>-P1D</c>, <c>+P47D</c>, <c>-P6M</c>)
    /// relative to <see cref="Today"/>.
    /// </summary>
    public DateOnly ResolveDateOffset(string isoOffset) => ResolveDateOffset(Today, isoOffset);

    public static DateOnly ResolveDateOffset(DateOnly anchor, string isoOffset)
    {
        var parsed = ParseDuration(isoOffset);
        var result = anchor;
        if (parsed.Years != 0) result = result.AddYears(parsed.Sign * parsed.Years);
        if (parsed.Months != 0) result = result.AddMonths(parsed.Sign * parsed.Months);
        if (parsed.Days != 0) result = result.AddDays(parsed.Sign * parsed.Days);
        return result;
    }

    /// <summary>
    /// Resolves a signed ISO-8601 duration offset (e.g. <c>-PT2H15M</c>, <c>+P3D</c>) relative to <see cref="UtcNow"/>.
    /// </summary>
    public DateTimeOffset ResolveDateTimeOffset(string isoOffset)
    {
        var parsed = ParseDuration(isoOffset);
        var result = UtcNow;
        if (parsed.Years != 0) result = result.AddYears(parsed.Sign * parsed.Years);
        if (parsed.Months != 0) result = result.AddMonths(parsed.Sign * parsed.Months);
        if (parsed.Days != 0) result = result.AddDays(parsed.Sign * parsed.Days);
        if (parsed.Hours != 0) result = result.AddHours(parsed.Sign * parsed.Hours);
        if (parsed.Minutes != 0) result = result.AddMinutes(parsed.Sign * parsed.Minutes);
        if (parsed.Seconds != 0) result = result.AddSeconds(parsed.Sign * parsed.Seconds);
        return result;
    }

    /// <summary>
    /// Resolves either a signed ISO-8601 duration (<c>P0D</c>, <c>-P1D</c>, <c>+P30D</c>),
    /// a calendar-month boundary token (<c>MONTH:-1:START</c>, <c>MONTH:-1:END</c>, <c>MONTH:0:START</c>),
    /// or a literal <c>yyyy-MM-dd</c> date (for test compatibility) relative to <see cref="Today"/>.
    /// </summary>
    public DateOnly ResolveDateToken(string token) => ResolveDateToken(Today, token);

    public static DateOnly ResolveDateToken(DateOnly anchor, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new FormatException("Date token must not be empty.");
        var monthMatch = MonthBoundaryRegex().Match(token);
        if (monthMatch.Success)
        {
            var offset = int.Parse(monthMatch.Groups["offset"].Value, CultureInfo.InvariantCulture);
            var monthStart = new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(offset);
            return monthMatch.Groups["edge"].Value == "START"
                ? monthStart
                : new DateOnly(monthStart.Year, monthStart.Month, DateTime.DaysInMonth(monthStart.Year, monthStart.Month));
        }
        if (IsValidDuration(token))
            return ResolveDateOffset(anchor, token);
        if (DateOnly.TryParseExact(token, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var literal))
            return literal;
        throw new FormatException($"Invalid date token '{token}'.");
    }

    /// <summary>
    /// Resolves a calendar-month period token (<c>MONTH:-1</c>, <c>MONTH:0</c>) or literal <c>yyyy-MM</c>.
    /// </summary>
    public string ResolvePeriodToken(string token) => ResolvePeriodToken(Today, token);

    public static string ResolvePeriodToken(DateOnly anchor, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new FormatException("Period token must not be empty.");
        var match = MonthPeriodRegex().Match(token);
        if (match.Success)
        {
            var offset = int.Parse(match.Groups["offset"].Value, CultureInfo.InvariantCulture);
            var monthStart = new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(offset);
            return monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        if (DateOnly.TryParseExact(token + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return token;
        throw new FormatException($"Invalid period token '{token}'.");
    }

    public static bool IsValidDateToken(string? token) =>
        !string.IsNullOrWhiteSpace(token)
        && (MonthBoundaryRegex().IsMatch(token)
            || IsValidDuration(token)
            || DateOnly.TryParseExact(token, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    public static bool IsValidPeriodToken(string? token) =>
        !string.IsNullOrWhiteSpace(token)
        && (MonthPeriodRegex().IsMatch(token)
            || DateOnly.TryParseExact(token + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    public static bool IsValidDuration(string? isoOffset)
    {
        if (string.IsNullOrWhiteSpace(isoOffset)) return false;
        var match = IsoDurationRegex().Match(isoOffset);
        return match.Success && HasAnyComponent(match);
    }

    private readonly record struct ParsedDuration(int Sign, int Years, int Months, int Days, int Hours, int Minutes, int Seconds);

    private static ParsedDuration ParseDuration(string isoOffset)
    {
        if (string.IsNullOrWhiteSpace(isoOffset))
            throw new FormatException("ISO-8601 duration offset must not be empty.");
        var match = IsoDurationRegex().Match(isoOffset);
        if (!match.Success || !HasAnyComponent(match))
            throw new FormatException($"Invalid ISO-8601 duration offset '{isoOffset}'.");

        var sign = match.Groups["sign"].Value == "-" ? -1 : 1;
        var years = ParseInt(match.Groups["y"].Value);
        var months = ParseInt(match.Groups["mo"].Value);
        var weeks = ParseInt(match.Groups["w"].Value);
        var days = ParseInt(match.Groups["d"].Value) + (weeks * 7);
        var hours = ParseInt(match.Groups["h"].Value);
        var minutes = ParseInt(match.Groups["mi"].Value);
        var seconds = ParseInt(match.Groups["s"].Value);
        return new ParsedDuration(sign, years, months, days, hours, minutes, seconds);
    }

    private static bool HasAnyComponent(Match match) =>
        match.Groups["y"].Success || match.Groups["mo"].Success || match.Groups["w"].Success
        || match.Groups["d"].Success || match.Groups["h"].Success || match.Groups["mi"].Success
        || match.Groups["s"].Success;

    private static int ParseInt(string value) =>
        string.IsNullOrEmpty(value) ? 0 : int.Parse(value, CultureInfo.InvariantCulture);

    private static TimeZoneInfo ResolveTimeZone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException) when (id == DefaultTimeZoneId)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time");
        }
    }

    [GeneratedRegex(@"^(?<sign>[+-])?P(?:(?<y>\d+)Y)?(?:(?<mo>\d+)M)?(?:(?<w>\d+)W)?(?:(?<d>\d+)D)?(?:T(?:(?<h>\d+)H)?(?:(?<mi>\d+)M)?(?:(?<s>\d+)S)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDurationRegex();

    [GeneratedRegex(@"^MONTH:(?<offset>[+-]?\d+):(?<edge>START|END)$", RegexOptions.CultureInvariant)]
    private static partial Regex MonthBoundaryRegex();

    [GeneratedRegex(@"^MONTH:(?<offset>[+-]?\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MonthPeriodRegex();
}
