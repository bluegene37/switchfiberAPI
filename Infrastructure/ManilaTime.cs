namespace SwitchReadApi.Infrastructure;

public static class ManilaTime
{
    private static readonly Lazy<TimeZoneInfo?> ManilaTimeZone = new(ResolveManilaTimeZone);

    public static DateTime Now() => ConvertUtcToManila(DateTime.UtcNow);

    public static DateTime Today() => Now().Date;

    public static DateTime ConvertUtcToManila(DateTime utc)
    {
        var normalizedUtc = utc.Kind switch
        {
            DateTimeKind.Utc => utc,
            DateTimeKind.Local => utc.ToUniversalTime(),
            _ => DateTime.SpecifyKind(utc, DateTimeKind.Utc)
        };

        var tz = ManilaTimeZone.Value;
        var converted = tz is not null
            ? TimeZoneInfo.ConvertTimeFromUtc(normalizedUtc, tz)
            : normalizedUtc.AddHours(8);

        return DateTime.SpecifyKind(converted, DateTimeKind.Unspecified);
    }

    private static TimeZoneInfo? ResolveManilaTimeZone()
    {
        foreach (var id in new[] { "Singapore Standard Time", "Asia/Manila" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return null;
    }
}
