using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Services;

public sealed class DohUrlChangeDetector
{
    public UrlChangeResult EvaluateAndApply(RelayState state, string? observedDohUrl)
    {
        ArgumentNullException.ThrowIfNull(state);

        var normalizedNew = observedDohUrl?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedNew))
        {
            return new UrlChangeResult(
                UrlChangeKind.None,
                state.PreviousDohUrl,
                state.CurrentDohUrl ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(state.CurrentDohUrl))
        {
            state.CurrentDohUrl = normalizedNew;
            return new UrlChangeResult(UrlChangeKind.InitialSync, null, normalizedNew);
        }

        var currentTrimmed = state.CurrentDohUrl.Trim();
        if (string.Equals(currentTrimmed, normalizedNew, StringComparison.Ordinal))
        {
            return new UrlChangeResult(UrlChangeKind.None, state.PreviousDohUrl, currentTrimmed);
        }

        state.PreviousDohUrl = currentTrimmed;
        state.CurrentDohUrl = normalizedNew;
        state.UrlChangeUnacknowledged = true;

        return new UrlChangeResult(UrlChangeKind.Changed, currentTrimmed, normalizedNew);
    }
}
