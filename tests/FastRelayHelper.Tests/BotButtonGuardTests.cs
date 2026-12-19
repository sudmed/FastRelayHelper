using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Parsing;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class BotButtonGuardTests
{
    [Theory]
    [InlineData("Деактивировать")]
    [InlineData("🗑 деактивировать профиль")]
    [InlineData("Сбросить ключ")]
    [InlineData("❤️ Поддержать проект")]
    [InlineData("Ответить")]
    [InlineData("💬 Поддержка")]
    public void IsBlocked_And_EnsureAllowed_BlockAllDangerousButtons(string label)
    {
        Assert.True(BotButtonGuard.IsBlocked(label));
        Assert.Throws<InvalidOperationException>(() => BotButtonGuard.EnsureAllowed(label));
    }

    [Theory]
    [InlineData("🔄 Продлить доступ (2 дн.)")]
    [InlineData("Мой статус и ссылки")]
    [InlineData("Статус серверов")]
    [InlineData("Обновить")]
    [InlineData("Назад")]
    public void EnsureAllowed_PermitsSafeNavigationAndRenewalButtons(string label)
    {
        Assert.False(BotButtonGuard.IsBlocked(label));
        var ex = Record.Exception(() => BotButtonGuard.EnsureAllowed(label));
        Assert.Null(ex);
    }

    [Fact]
    public void FindSafeCallbackButton_SkipsBlockedButtons_EvenWithWildcardRegex()
    {
        BotInlineButton[] buttons =
        [
            new("Сбросить ключ", [1]),
            new("Деактивировать", [2]),
            new("❤️ Поддержать проект", [3]),
            new("Ответить", [4]),
            new("Поддержка", [5]),
            new("Внешняя ссылка", null, "https://example.org"),
            new("🔄 Продлить доступ (2 дн.)", [99])
        ];

        var selected = BotButtonGuard.FindSafeCallbackButton(buttons, ".*");

        Assert.NotNull(selected);
        Assert.Equal("🔄 Продлить доступ (2 дн.)", selected!.Text);
    }

    [Fact]
    public void FindSafeCallbackButton_ReturnsNull_WhenOnlyBlockedButtonsExist()
    {
        BotInlineButton[] buttons =
        [
            new("Ответить", [1]),
            new("❤️ Поддержать проект", [2])
        ];

        var selected = BotButtonGuard.FindSafeCallbackButton(buttons, ".*");

        Assert.Null(selected);
    }
}
