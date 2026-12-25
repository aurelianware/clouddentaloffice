using Microsoft.Extensions.Options;

namespace CloudDentalOffice.Portal.Services;

/// <summary>
/// The practice's wall clock. Appointments are stored in UTC and staff read and type the
/// practice's local time, so every conversion goes through here. The server's own zone
/// (UTC in the container images) must never decide when a patient is booked.
/// </summary>
/// <remarks>
/// Uses the zone already configured in CoverageVerification:TimeZoneId. A missing or
/// unknown zone is an error rather than a fallback, because a wrong hour looks correct.
/// </remarks>
public sealed class PracticeTime(IOptions<CoverageVerificationOptions> options, TimeProvider time)
{
    public TimeZoneInfo Zone { get; } = Resolve(options.Value.TimeZoneId);

    /// <summary>The current wall-clock time at the practice.</summary>
    public DateTime Now => ToLocal(time.GetUtcNow().UtcDateTime);

    public DateTime Today => Now.Date;

    /// <summary>A stored instant as practice wall-clock time. An unspecified kind is UTC.</summary>
    public DateTime ToLocal(DateTime instant)
    {
        var utc = instant.Kind == DateTimeKind.Local
            ? instant.ToUniversalTime()
            : DateTime.SpecifyKind(instant, DateTimeKind.Utc);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, Zone), DateTimeKind.Unspecified);
    }

    /// <summary>The UTC instant for a date and time picked by staff, whatever its kind says.</summary>
    public DateTime ToUtc(DateTime wallClock) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), Zone);

    private static TimeZoneInfo Resolve(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
            throw new InvalidOperationException(
                "CoverageVerification:TimeZoneId must name the practice's time zone, for example America/Phoenix.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new InvalidOperationException(
                $"The practice time zone '{timeZoneId}' is not available. Check the name and that the host has time zone data (tzdata).", ex);
        }
    }
}
