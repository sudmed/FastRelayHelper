using System.Text.RegularExpressions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Parsing;

public sealed class BotMessageClassifier
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private readonly BotPatternsConfig _patterns;

    public BotMessageClassifier(BotPatternsConfig? patterns = null)
    {
        _patterns = patterns ?? new BotPatternsConfig();
    }

    public BotMessageKind Classify(BotIncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Classify(message.Text, message.Buttons);
    }

    public BotMessageKind Classify(string? text, IReadOnlyList<BotInlineButton>? buttons = null)
    {
        var safeText = text ?? string.Empty;
        var safeButtons = buttons ?? [];

        if (IsMatch(safeText, _patterns.ServiceAnnouncementHeaderRegex))
        {
            return BotMessageKind.ServiceAnnouncement;
        }

        if (IsMatch(safeText, _patterns.ProfileHeaderRegex) ||
            (IsMatch(safeText, _patterns.DohUrlRegex) && IsMatch(safeText, _patterns.ExpiresAtLineRegex)))
        {
            return BotMessageKind.Profile;
        }

        if (IsMatch(safeText, _patterns.ServerStatusHeaderRegex))
        {
            return BotMessageKind.ServerStatus;
        }

        if (IsMatch(safeText, _patterns.RenewalConfirmationTextRegex))
        {
            return BotMessageKind.RenewalConfirmation;
        }

        if (IsMatch(safeText, _patterns.RenewalPromptTextRegex) ||
            BotButtonGuard.FindSafeCallbackButton(safeButtons, _patterns.RenewButtonRegex) is not null)
        {
            return BotMessageKind.RenewalPrompt;
        }

        if (IsMatch(safeText, _patterns.MainMenuTextRegex) ||
            BotButtonGuard.FindSafeCallbackButton(safeButtons, _patterns.ProfileButtonRegex) is not null)
        {
            return BotMessageKind.MainMenu;
        }

        if (IsMatch(safeText, _patterns.ServiceAnnouncementKeywordsRegex))
        {
            return BotMessageKind.ServiceAnnouncement;
        }

        return BotMessageKind.Unknown;
    }

    private static bool IsMatch(string input, string pattern)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        return Regex.IsMatch(
            input,
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);
    }
}
