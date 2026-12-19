using FastRelayHelper.Core.Abstractions;

namespace FastRelayHelper.Telegram;

public sealed class RenewalCircuitBreaker : IRenewalCircuitBreaker
{
    private readonly IClock _clock;
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;
    private readonly Queue<DateTimeOffset> _attemptTimestamps = new();
    private readonly object _sync = new();
    private bool _isTripped;

    public RenewalCircuitBreaker(
        IClock clock,
        int maxAttemptsPerWindow = 3,
        TimeSpan? window = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _maxAttempts = Math.Max(1, maxAttemptsPerWindow);
        _window = window ?? TimeSpan.FromHours(1);
    }

    public bool IsTripped
    {
        get
        {
            lock (_sync)
            {
                return _isTripped;
            }
        }
    }

    public int AttemptsInWindow
    {
        get
        {
            lock (_sync)
            {
                PruneExpired(_clock.UtcNow);
                return _attemptTimestamps.Count;
            }
        }
    }

    public bool TryRecordAttempt()
    {
        lock (_sync)
        {
            if (_isTripped)
            {
                return false;
            }

            var now = _clock.UtcNow;
            PruneExpired(now);

            if (_attemptTimestamps.Count >= _maxAttempts)
            {
                _isTripped = true;
                return false;
            }

            _attemptTimestamps.Enqueue(now);
            return true;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _attemptTimestamps.Clear();
            _isTripped = false;
        }
    }

    private void PruneExpired(DateTimeOffset now)
    {
        while (_attemptTimestamps.Count > 0 && (now - _attemptTimestamps.Peek()) >= _window)
        {
            _attemptTimestamps.Dequeue();
        }
    }
}
