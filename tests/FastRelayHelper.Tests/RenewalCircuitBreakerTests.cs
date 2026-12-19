using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Telegram;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class RenewalCircuitBreakerTests
{
    [Fact]
    public void TryRecordAttempt_TripsOnFourthAttemptWithinOneHour()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var breaker = new RenewalCircuitBreaker(clock, maxAttemptsPerWindow: 3, window: TimeSpan.FromHours(1));

        Assert.True(breaker.TryRecordAttempt());
        clock.Advance(TimeSpan.FromMinutes(10));

        Assert.True(breaker.TryRecordAttempt());
        clock.Advance(TimeSpan.FromMinutes(10));

        Assert.True(breaker.TryRecordAttempt());
        Assert.False(breaker.IsTripped);
        Assert.Equal(3, breaker.AttemptsInWindow);

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(breaker.TryRecordAttempt());
        Assert.True(breaker.IsTripped);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.False(breaker.TryRecordAttempt());

        breaker.Reset();
        Assert.False(breaker.IsTripped);
        Assert.Equal(0, breaker.AttemptsInWindow);
        Assert.True(breaker.TryRecordAttempt());
    }

    [Fact]
    public void TryRecordAttempt_PrunesAttemptsOlderThanSlidingHour()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var breaker = new RenewalCircuitBreaker(clock, maxAttemptsPerWindow: 3, window: TimeSpan.FromHours(1));

        Assert.True(breaker.TryRecordAttempt());
        clock.Advance(TimeSpan.FromMinutes(25));
        Assert.True(breaker.TryRecordAttempt());

        clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(1, breaker.AttemptsInWindow);

        Assert.True(breaker.TryRecordAttempt());
        Assert.True(breaker.TryRecordAttempt());
        Assert.False(breaker.IsTripped);
    }

    private sealed class MutableClock(DateTimeOffset initialUtc) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = initialUtc;
        public DateTimeOffset LocalNow => UtcNow.ToOffset(TimeSpan.FromHours(3));

        public void Advance(TimeSpan delta) => UtcNow = UtcNow.Add(delta);
    }
}
