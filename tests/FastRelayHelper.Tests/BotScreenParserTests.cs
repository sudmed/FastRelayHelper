using FastRelayHelper.Core.Parsing;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class BotScreenParserTests
{
    private readonly BotScreenParser _parser = new();

    [Fact]
    public void TryParseProfile_ExtractsAllFieldsAndMoscowOffset()
    {
        const string sampleProfile = """
            👤 Мой профиль
            Статус: Базовый (2 дн.)
            Сервер: s2
            Ключ: u123456
            Активен до: 20.12.2026 21:45 (мск) (⏳ 1д 23ч)

            🌐 DoH: https://s2.ntgw-relay.site/dns-query/u123456
            📱 DoT: u123456.s2.ntgw-relay.site

            🔎 Проверка работы: https://check.ntgw-relay.site
            """;

        var ok = _parser.TryParseProfile(sampleProfile, out var profile);

        Assert.True(ok);
        Assert.NotNull(profile);
        Assert.Equal("s2", profile!.Server);
        Assert.Equal("u123456", profile.Key);
        Assert.Equal("Базовый (2 дн.)", profile.PlanStatus);
        Assert.Equal("https://s2.ntgw-relay.site/dns-query/u123456", profile.DohUrl);
        Assert.Equal("u123456.s2.ntgw-relay.site", profile.DotHost);
        Assert.Equal(TimeSpan.FromHours(3), profile.ExpiresAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 21, 45, 0, TimeSpan.FromHours(3)), profile.ExpiresAt);
    }

    [Theory]
    [InlineData("5.03.2026 9:05", 2026, 3, 5, 9, 5)]
    [InlineData("05.03.2026 09:05", 2026, 3, 5, 9, 5)]
    [InlineData("15.11.2026 7:30", 2026, 11, 15, 7, 30)]
    public void TryParseMoscowDateTime_SupportsSingleAndDoubleDigitFormats(
        string raw,
        int year,
        int month,
        int day,
        int hour,
        int minute)
    {
        var ok = BotScreenParser.TryParseMoscowDateTime(raw, out var parsed);

        Assert.True(ok);
        Assert.Equal(new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.FromHours(3)), parsed);
    }

    [Fact]
    public void TryParseProfile_ReturnsFalse_WhenDohUrlOrDateMissing()
    {
        const string incomplete = """
            👤 Мой профиль
            Сервер: s2
            🌐 DoH: https://s2.ntgw-relay.site/dns-query/u123456
            """;

        Assert.False(_parser.TryParseProfile(incomplete, out _));
    }

    [Fact]
    public void TryParseServerStatus_ParsesNodesAndHealthFlags()
    {
        const string statusText = """
            Статус серверов:
            🟢 Основной узел (S2): активен
            🟢 Оптимизатор маршрута: активен
            🔴 US-шлюз (Google AI): недоступен
            Обновлено: 22:03
            """;

        var ok = _parser.TryParseServerStatus(statusText, out var status);

        Assert.True(ok);
        Assert.NotNull(status);
        Assert.Equal(3, status!.Nodes.Count);
        Assert.False(status.AllHealthy);
        Assert.True(status.Nodes[0].IsHealthy);
        Assert.False(status.Nodes[2].IsHealthy);
        Assert.Equal("US-шлюз (Google AI)", status.Nodes[2].Name);
        Assert.Equal("22:03", status.UpdatedAtText);
    }
}
