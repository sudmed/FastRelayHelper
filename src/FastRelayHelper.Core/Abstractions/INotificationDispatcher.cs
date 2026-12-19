using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Abstractions;

public interface INotificationDispatcher
{
    Task NotifyUrlChangedAsync(
        string previousUrl,
        string newUrl,
        BotProfileInfo? profile,
        CancellationToken ct = default);

    Task NotifyRoutineRenewalAsync(
        BotProfileInfo profile,
        CancellationToken ct = default);

    Task NotifyAlertAsync(
        string title,
        string toastBody,
        string emailBody,
        CancellationToken ct = default);

    Task NotifyTestAsync(
        string? currentDohUrl,
        CancellationToken ct = default);
}
