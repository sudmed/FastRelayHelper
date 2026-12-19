using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Parsing;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class BotMessageClassifierTests
{
    private readonly BotMessageClassifier _classifier = new();

    [Fact]
    public void Classify_DetectsMainMenu_ByButtonsEvenWithCustomGreeting()
    {
        BotInlineButton[] buttons =
        [
            new("Мой статус и ссылки", [1]),
            new("Статус серверов", [2]),
            new("Сбросить ключ", [3]),
            new("Деактивировать", [4])
        ];

        var kind = _classifier.Classify("Привет! Управляйте Smart DNS с помощью кнопок ниже:", buttons);

        Assert.Equal(BotMessageKind.MainMenu, kind);
    }

    [Fact]
    public void Classify_DetectsProfileScreen()
    {
        const string text = """
            👤 Мой профиль
            Статус: Базовый (2 дн.)
            Сервер: s2
            Активен до: 20.12.2026 21:45 (мск)
            🌐 DoH: https://s2.ntgw-relay.site/dns-query/u123456
            """;

        Assert.Equal(BotMessageKind.Profile, _classifier.Classify(text));
    }

    [Fact]
    public void Classify_DetectsRenewalPrompt()
    {
        const string text = "⏰ До окончания вашего доступа осталось менее 8 часов. Нажмите кнопку ниже, чтобы продлить доступ на 2 дня.";
        BotInlineButton[] buttons =
        [
            new("🔄 Продлить доступ (2 дн.)", [10]),
            new("❤️ Поддержать проект", [11])
        ];

        Assert.Equal(BotMessageKind.RenewalPrompt, _classifier.Classify(text, buttons));
    }

    [Fact]
    public void Classify_DetectsRenewalConfirmation()
    {
        const string text = "✅ Ваш доступ успешно продлён на 2 дня!";

        Assert.Equal(BotMessageKind.RenewalConfirmation, _classifier.Classify(text));
    }

    [Fact]
    public void Classify_DetectsServerStatus()
    {
        const string text = """
            Статус серверов:
            🟢 Основной узел (S2): активен
            Обновлено: 22:03
            """;

        Assert.Equal(BotMessageKind.ServerStatus, _classifier.Classify(text));
    }

    [Theory]
    [InlineData("📢 Уведомление Smart DNS:\nПлановые работы на узле.")]
    [InlineData("Наблюдаются проблемы у RU-релея, отключаю его. Если блокировки от ТСПУ продолжатся - буду менять.")]
    [InlineData("Внимание: запланирован переезд на новый адрес.")]
    public void Classify_DetectsServiceAnnouncements(string announcementText)
    {
        BotInlineButton[] buttons =
        [
            new("Ответить", [1]),
            new("Поддержать проект", [2])
        ];

        Assert.Equal(BotMessageKind.ServiceAnnouncement, _classifier.Classify(announcementText, buttons));
    }

    [Fact]
    public void Classify_FlagsUnexpectedCaptchaAsUnknown()
    {
        const string captcha = "Пожалуйста, решите пример для продолжения: 7 + 4 = ?";

        Assert.Equal(BotMessageKind.Unknown, _classifier.Classify(captcha));
    }
}
