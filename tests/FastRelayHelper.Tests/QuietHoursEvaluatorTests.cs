using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Services;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class QuietHoursEvaluatorTests
{
    [Theory]
    [InlineData(22, 59, false)]
    [InlineData(23, 0, true)]
    [InlineData(23, 45, true)]
    [InlineData(0, 0, true)]
    [InlineData(3, 15, true)]
    [InlineData(7, 59, true)]
    [InlineData(8, 0, false)]
    [InlineData(14, 30, false)]
    public void IsQuietTime_HandlesOvernightWindowAcrossMidnight(int hour, int minute, bool expected)
    {
        var config = new QuietHoursConfig
        {
            Enabled = true,
            Start = "23:00",
            End = "08:00"
        };

        var ts = new DateTimeOffset(2026, 5, 10, hour, minute, 0, TimeSpan.FromHours(3));
        Assert.Equal(expected, QuietHoursEvaluator.IsQuietTime(config, ts));
    }

    [Theory]
    [InlineData(0, 59, false)]
    [InlineData(1, 0, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    public void IsQuietTime_HandlesSameDayInterval(int hour, int minute, bool expected)
    {
        var config = new QuietHoursConfig
        {
            Enabled = true,
            Start = "01:00",
            End = "06:00"
        };

        var ts = new DateTimeOffset(2026, 5, 10, hour, minute, 0, TimeSpan.FromHours(3));
        Assert.Equal(expected, QuietHoursEvaluator.IsQuietTime(config, ts));
    }

    [Fact]
    public void IsQuietTime_ReturnsFalse_WhenDisabled()
    {
        var config = new QuietHoursConfig
        {
            Enabled = false,
            Start = "23:00",
            End = "08:00"
        };

        var ts = new DateTimeOffset(2026, 5, 10, 1, 30, 0, TimeSpan.FromHours(3));
        Assert.False(QuietHoursEvaluator.IsQuietTime(config, ts));
    }
}
