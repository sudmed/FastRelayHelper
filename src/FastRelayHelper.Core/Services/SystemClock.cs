using System.Globalization;
using FastRelayHelper.Core.Abstractions;

namespace FastRelayHelper.Core.Services;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public DateTimeOffset LocalNow => DateTimeOffset.Now;
}

public static class MoscowTime
{
    public static TimeZoneInfo TimeZone { get; } = ResolveMoscowTimeZone();

    public static DateTimeOffset Convert(DateTimeOffset timestamp) =>
        TimeZoneInfo.ConvertTime(timestamp, TimeZone);

    public static string FormatShort(DateTimeOffset timestamp) =>
        Convert(timestamp).ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);

    public static string FormatFull(DateTimeOffset timestamp) =>
        Convert(timestamp).ToString("dd.MM.yyyy HH:mm 'МСК'", CultureInfo.InvariantCulture);

    private static TimeZoneInfo ResolveMoscowTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.CreateCustomTimeZone(
                "MSK",
                TimeSpan.FromHours(3),
                "Moscow Standard Time",
                "Moscow Standard Time");
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.CreateCustomTimeZone(
                "MSK",
                TimeSpan.FromHours(3),
                "Moscow Standard Time",
                "Moscow Standard Time");
        }
    }
}
