using System.Text.RegularExpressions;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Parsing;

public static class BotButtonGuard
{
    private static readonly string[] HardBlockedSubstrings =
    [
        "Деактивировать",
        "Сбросить ключ",
        "Поддержать проект",
        "Ответить",
        "Поддержка"
    ];

    public static IReadOnlyList<string> BlockedSubstrings => HardBlockedSubstrings;

    public static bool IsBlocked(string? buttonText)
    {
        if (string.IsNullOrWhiteSpace(buttonText))
        {
            return false;
        }

        foreach (var forbidden in HardBlockedSubstrings)
        {
            if (buttonText.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void EnsureAllowed(string? buttonText)
    {
        if (string.IsNullOrWhiteSpace(buttonText))
        {
            throw new InvalidOperationException("Нажатие кнопки отклонено: пустой текст кнопки.");
        }

        if (IsBlocked(buttonText))
        {
            throw new InvalidOperationException(
                $"Нажатие кнопки '{buttonText}' заблокировано защитным списком BotButtonGuard.");
        }
    }

    public static BotInlineButton? FindSafeCallbackButton(
        IEnumerable<BotInlineButton>? buttons,
        string regexPattern)
    {
        if (buttons is null || string.IsNullOrWhiteSpace(regexPattern))
        {
            return null;
        }

        var regex = new Regex(
            regexPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        foreach (var button in buttons)
        {
            if (!button.IsCallback || string.IsNullOrWhiteSpace(button.Text))
            {
                continue;
            }

            if (IsBlocked(button.Text))
            {
                continue;
            }

            if (regex.IsMatch(button.Text))
            {
                return button;
            }
        }

        return null;
    }
}
