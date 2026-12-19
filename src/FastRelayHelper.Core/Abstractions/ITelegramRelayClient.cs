using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Abstractions;

public interface ITelegramRelayClient : IAsyncDisposable
{
    bool IsConnected { get; }

    event Func<BotIncomingMessage, Task>? BotMessageReceived;

    Task ConnectAsync(
        Func<string, CancellationToken, Task<string?>>? authPromptAsync = null,
        CancellationToken ct = default);

    Task ReconnectAsync(CancellationToken ct = default);

    Task<IReadOnlyList<BotIncomingMessage>> GetRecentMessagesAsync(
        int limit = 6,
        CancellationToken ct = default);

    Task SendCommandAsync(string command, CancellationToken ct = default);

    Task ClickInlineButtonAsync(
        int messageId,
        BotInlineButton button,
        CancellationToken ct = default);
}
