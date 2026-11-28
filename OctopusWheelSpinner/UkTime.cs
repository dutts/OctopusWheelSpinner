using System.Globalization;

namespace OctopusWheelSpinner;

/// <summary>Formats event times in UK time for notifications and logs.</summary>
public static class UkTime
{
    private static readonly TimeZoneInfo? London =
        TimeZoneInfo.TryFindSystemTimeZoneById("Europe/London", out var zone) ? zone : null;

    /// <summary>e.g. "Tue 2 Dec 17:00-18:00", in UK time (UTC, marked as such, if the time zone isn't available).</summary>
    public static string Range(DateTimeOffset starts, DateTimeOffset ends)
    {
        var start = London is null ? starts.ToUniversalTime() : TimeZoneInfo.ConvertTime(starts, London);
        var end = London is null ? ends.ToUniversalTime() : TimeZoneInfo.ConvertTime(ends, London);
        var suffix = London is null ? " UTC" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{start:ddd d MMM HH:mm}-{end:HH:mm}{suffix}");
    }
}
