namespace FastRelayHelper.Core.Models;

public sealed class RelayState
{
    public string? CurrentDohUrl { get; set; }
    public string? PreviousDohUrl { get; set; }
    public string? CurrentDotHost { get; set; }
    public string? Server { get; set; }
    public string? Key { get; set; }
    public string? PlanStatus { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastProfileSyncAt { get; set; }
    public DateTimeOffset? LastRenewalAt { get; set; }
    public int LastProcessedMessageId { get; set; }
    public bool UrlChangeUnacknowledged { get; set; }
    public bool IsPaused { get; set; }
    public int ConsecutiveDohFailures { get; set; }
    public bool IsDohInAlertState { get; set; }
    public List<string> RecentAlertHashes { get; set; } = [];

    public RelayState Clone() => new()
    {
        CurrentDohUrl = CurrentDohUrl,
        PreviousDohUrl = PreviousDohUrl,
        CurrentDotHost = CurrentDotHost,
        Server = Server,
        Key = Key,
        PlanStatus = PlanStatus,
        ExpiresAt = ExpiresAt,
        LastProfileSyncAt = LastProfileSyncAt,
        LastRenewalAt = LastRenewalAt,
        LastProcessedMessageId = LastProcessedMessageId,
        UrlChangeUnacknowledged = UrlChangeUnacknowledged,
        IsPaused = IsPaused,
        ConsecutiveDohFailures = ConsecutiveDohFailures,
        IsDohInAlertState = IsDohInAlertState,
        RecentAlertHashes = [.. RecentAlertHashes]
    };
}

public sealed record UrlChangeResult(
    UrlChangeKind Kind,
    string? PreviousUrl,
    string CurrentUrl)
{
    public bool IsChanged => Kind == UrlChangeKind.Changed;
    public bool IsInitialSync => Kind == UrlChangeKind.InitialSync;
}

public sealed record DohProbeResult(
    bool IsSuccess,
    int? HttpStatusCode,
    int? DnsRcode,
    TimeSpan Elapsed,
    string? ErrorMessage = null);

public sealed record DnsWireValidationResult(
    bool IsValid,
    int Rcode,
    int AnswerCount,
    string? Error = null);
