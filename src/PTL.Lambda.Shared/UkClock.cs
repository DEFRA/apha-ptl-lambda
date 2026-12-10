using Serilog;

namespace PTL.Lambda.Shared;

/// <summary>
/// UK wall-clock time (GMT/BST). The legacy Windows Services used server-local DateTime.Now on a UK
/// server, so the 7-year cut-off date and tblDeletionLog.fldCreatedAt were UK local time. A Lambda
/// runs in UTC, so this keeps both the same as before - otherwise the cut-off can shift by a day
/// around midnight in summer and new audit rows would sit an hour off the historical ones.
/// </summary>
public static class UkClock
{
    private static readonly Lazy<TimeZoneInfo> UkTimeZone = new(ResolveTimeZone);

    public static DateTime Now => ToUk(DateTime.UtcNow);

    /// <summary>Converts a UTC instant to UK local time; the result has <see cref="DateTimeKind.Unspecified"/>, like the legacy DateTime.Now values stored in SQL.</summary>
    public static DateTime ToUk(DateTime utc) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), UkTimeZone.Value), DateTimeKind.Unspecified);

    private static TimeZoneInfo ResolveTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // Needs tzdata in the Lambda image (added to each Dockerfile). Falling back to UTC keeps the
            // cleanup running - the worst case is the one-hour BST offset described above - and is loudly logged.
            Log.Warning(exception, "Europe/London time zone is unavailable; falling back to UTC for cleanup reference dates and audit timestamps");
            return TimeZoneInfo.Utc;
        }
    }
}
