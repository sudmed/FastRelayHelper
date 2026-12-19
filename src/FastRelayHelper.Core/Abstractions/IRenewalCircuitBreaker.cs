namespace FastRelayHelper.Core.Abstractions;

public interface IRenewalCircuitBreaker
{
    bool IsTripped { get; }
    int AttemptsInWindow { get; }
    bool TryRecordAttempt();
    void Reset();
}
