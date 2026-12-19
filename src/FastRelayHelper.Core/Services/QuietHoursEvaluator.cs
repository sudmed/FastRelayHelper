using System.Globalization;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;

namespace FastRelayHelper.Core.Services;

public sealed class QuietHoursEvaluator
{
    private static readonly string[] TimeFormats = ["HH:mm", "H:mm"];

    private readonly IClock _clock;

    public QuietHoursEvaluator(IClock clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public bool IsQuietNow(QuietHoursConfig config) =>
        IsQuietTime(config, _clock.LocalNow);

    public static bool IsQuietTime(QuietHoursConfig? config, DateTimeOffset localTimestamp)
    {
        if (config is null || !config.Enabled)
        {
            return false;
        }

        if (!TimeOnly.TryParseExact(config.Start?.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(config.End?.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
        {
            return false;
        }

        if (start == end)
        {
            return false;
        }

        var current = TimeOnly.FromDateTime(localTimestamp.DateTime);

        return start < end
            ? current >= start && current < end
            : current >= start || current < end;
    }
}
