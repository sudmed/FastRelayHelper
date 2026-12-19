using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Parsing;
using Serilog;
using TL;
using WTelegram;

namespace FastRelayHelper.Telegram;

public sealed class WTelegramRelayClient : ITelegramRelayClient
{
    private static readonly ConcurrentDictionary<Type, InlineButtonAccessor> ButtonAccessors = new();
    private static int _wtelegramLogConfigured;

    private readonly AppConfig _config;
    private readonly string _sessionPath;
    private readonly FastRelayTcpConnector _tcpConnector;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly System.Threading.Channels.Channel<BotIncomingMessage> _incomingChannel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _channelConsumerTask;

    private Client? _client;
    private UpdateManager? _updateManager;
    private InputPeerUser? _botPeer;
    private long _botUserId;
    private volatile bool _isConnected;
    private bool _isDisposed;

    public WTelegramRelayClient(AppConfig config, string sessionPath)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionPath);

        _sessionPath = Path.GetFullPath(sessionPath);
        _tcpConnector = new FastRelayTcpConnector(_config.Proxy);

        ConfigureWTelegramInternalLogger();

        _incomingChannel = System.Threading.Channels.Channel.CreateUnbounded<BotIncomingMessage>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        _channelConsumerTask = Task.Run(() => ConsumeIncomingUpdatesAsync(_disposeCts.Token));
    }

    public bool IsConnected => _isConnected && _client is { Disconnected: false };

    public event Func<BotIncomingMessage, Task>? BotMessageReceived;

    public async Task ConnectAsync(
        Func<string, CancellationToken, Task<string?>>? authPromptAsync = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected && _botPeer is not null)
            {
                return;
            }

            await ConnectCoreAsync(authPromptAsync, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ReconnectAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Log.Information("Выполняется переподключение сессии Telegram MTProto...");
            await ConnectCoreAsync(authPromptAsync: null, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<IReadOnlyList<BotIncomingMessage>> GetRecentMessagesAsync(
        int limit = 6,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var clampedLimit = Math.Clamp(limit, 1, 30);

        var history = await ExecuteRpcWithRetryAsync(
            (client, peer) => client.Messages_GetHistory(peer, limit: clampedLimit),
            "Messages_GetHistory",
            ct).ConfigureAwait(false);

        var rawMessages = history switch
        {
            Messages_Messages full => full.messages,
            Messages_ChannelMessages channel => channel.messages,
            _ => []
        };

        var result = new List<BotIncomingMessage>(rawMessages.Length);
        foreach (var baseMsg in rawMessages)
        {
            if (baseMsg is Message tlMsg && TryConvertBotMessage(tlMsg, isEdited: false, out var converted))
            {
                result.Add(converted!);
            }
        }

        result.Sort((a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    public async Task SendCommandAsync(string command, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        await ExecuteRpcWithRetryAsync(
            (client, peer) => client.Messages_SendMessage(peer, command.Trim(), Helpers.RandomLong()),
            $"Messages_SendMessage({command.Trim()})",
            ct).ConfigureAwait(false);
    }

    public async Task ClickInlineButtonAsync(
        int messageId,
        BotInlineButton button,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(button);

        BotButtonGuard.EnsureAllowed(button.Text);

        if (button.CallbackData is not { Length: > 0 })
        {
            throw new InvalidOperationException($"Кнопка '{button.Text}' не содержит callback-данных.");
        }

        var minDelay = Math.Max(500, _config.Telegram.MinButtonDelayMs);
        var maxDelay = Math.Max(minDelay, _config.Telegram.MaxButtonDelayMs);
        var delayMs = Random.Shared.Next(minDelay, maxDelay + 1);

        Log.Information(
            "Подготовка к нажатию кнопки [{ButtonText}] в сообщении #{MessageId} (задержка {DelayMs} мс).",
            button.Text,
            messageId,
            delayMs);

        await Task.Delay(delayMs, ct).ConfigureAwait(false);

        BotButtonGuard.EnsureAllowed(button.Text);

        try
        {
            await ExecuteRpcWithRetryAsync(
                (client, peer) => client.Messages_GetBotCallbackAnswer(peer, messageId, button.CallbackData),
                $"Messages_GetBotCallbackAnswer({button.Text})",
                ct).ConfigureAwait(false);
        }
        catch (RpcException ex) when (string.Equals(ex.Message, "BOT_RESPONSE_TIMEOUT", StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning(
                "Бот не прислал callback-ответ вовремя (BOT_RESPONSE_TIMEOUT) после нажатия [{ButtonText}], статус будет проверен по истории.",
                button.Text);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isConnected = false;

        _incomingChannel.Writer.TryComplete();
        _disposeCts.Cancel();

        try
        {
            await _channelConsumerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка фонового обработчика очереди апдейтов
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            DisposeClientInternal();
        }
        finally
        {
            _lifecycleLock.Release();
            _lifecycleLock.Dispose();
            _disposeCts.Dispose();
        }
    }

    private async Task ConnectCoreAsync(
        Func<string, CancellationToken, Task<string?>>? authPromptAsync,
        CancellationToken ct)
    {
        if (!_config.HasTelegramCredentials)
        {
            throw new InvalidOperationException("Не заполнены Telegram ApiId или ApiHash в secrets.json.");
        }

        _isConnected = false;
        DisposeClientInternal();

        var sessionDir = Path.GetDirectoryName(_sessionPath);
        if (!string.IsNullOrEmpty(sessionDir))
        {
            Directory.CreateDirectory(sessionDir);
        }

        if (_config.Proxy.IsEnabled)
        {
            Log.Information(
                "Подключение к Telegram через прокси {ProxyType} ({ProxyHost}:{ProxyPort}).",
                _config.Proxy.Type,
                _config.Proxy.Host,
                _config.Proxy.Port);
        }
        else
        {
            Log.Information("Подключение к Telegram напрямую (без прокси).");
        }

        var client = new Client(_config.Telegram.ApiId, _config.Telegram.ApiHash, _sessionPath)
        {
            TcpHandler = (host, port) => _tcpConnector.ConnectAsync(host, port, ct)
        };

        try
        {
            var manager = client.WithUpdateManager(OnUpdateAsync);

            var nextLoginValue = string.IsNullOrWhiteSpace(_config.Telegram.PhoneNumber)
                ? null
                : _config.Telegram.PhoneNumber.Trim();

            var stepCount = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var needed = await client.Login(nextLoginValue).ConfigureAwait(false);
                if (needed is null)
                {
                    break;
                }

                if (++stepCount > 8)
                {
                    throw new InvalidOperationException("Превышено допустимое число шагов авторизации Telegram.");
                }

                if (authPromptAsync is null)
                {
                    throw new InvalidOperationException(
                        $"Сессия Telegram требует интерактивного ввода параметра '{needed}'. Перезапустите приложение для входа.");
                }

                Log.Information("Telegram запросил шаг интерактивной авторизации: {StepName}.", needed);
                var userResponse = await authPromptAsync(needed, ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(userResponse))
                {
                    throw new OperationCanceledException("Интерактивная авторизация в Telegram была отменена пользователем.");
                }

                nextLoginValue = userResponse.Trim();
            }

            client.TcpHandler = (host, port) => _tcpConnector.ConnectAsync(host, port);

            var botUsername = _config.Telegram.NormalizedBotUsername;
            var resolved = await client.Contacts_ResolveUsername(botUsername).ConfigureAwait(false);
            var botUser = resolved.User ?? resolved.users.Values.OfType<User>().FirstOrDefault();

            if (botUser is null)
            {
                throw new InvalidOperationException($"Не удалось найти целевого бота @{botUsername} в Telegram.");
            }

            _botUserId = botUser.id;
            _botPeer = new InputPeerUser(botUser.id, botUser.access_hash);
            _client = client;
            _updateManager = manager;
            _isConnected = true;

            Log.Information(
                "Telegram MTProto успешно подключён. Изоляция настроена строго на бота @{BotUsername} (ID={BotId}).",
                botUsername,
                _botUserId);
        }
        catch
        {
            _isConnected = false;
            client.Dispose();
            throw;
        }
    }

    private Task OnUpdateAsync(Update update)
    {
        if (_botUserId == 0)
        {
            return Task.CompletedTask;
        }

        Message? tlMessage = null;
        var isEdited = false;

        switch (update)
        {
            case UpdateNewMessage unm when unm.message is Message newMsg:
                tlMessage = newMsg;
                isEdited = false;
                break;

            case UpdateEditMessage uem when uem.message is Message editMsg:
                tlMessage = editMsg;
                isEdited = true;
                break;

            default:
                return Task.CompletedTask;
        }

        if (TryConvertBotMessage(tlMessage, isEdited, out var botMessage))
        {
            _incomingChannel.Writer.TryWrite(botMessage!);
        }

        return Task.CompletedTask;
    }

    private bool TryConvertBotMessage(Message tlMessage, bool isEdited, out BotIncomingMessage? result)
    {
        result = null;

        if (_botUserId == 0)
        {
            return false;
        }

        if (tlMessage.peer_id is not PeerUser peerUser || peerUser.user_id != _botUserId)
        {
            return false;
        }

        if (tlMessage.flags.HasFlag(Message.Flags.out_))
        {
            return false;
        }

        if (tlMessage.from_id is PeerUser fromUser && fromUser.user_id != _botUserId)
        {
            return false;
        }

        var buttons = ExtractInlineButtons(tlMessage.reply_markup);
        var utcDate = DateTime.SpecifyKind(tlMessage.date, DateTimeKind.Utc);

        result = new BotIncomingMessage(
            Id: tlMessage.id,
            Timestamp: new DateTimeOffset(utcDate),
            Text: tlMessage.message ?? string.Empty,
            Buttons: buttons,
            IsEdited: isEdited);

        return true;
    }

    private static IReadOnlyList<BotInlineButton> ExtractInlineButtons(ReplyMarkup? markup)
    {
        if (markup is not ReplyInlineMarkup inlineMarkup || inlineMarkup.rows is null)
        {
            return [];
        }

        var list = new List<BotInlineButton>();
        foreach (var row in inlineMarkup.rows)
        {
            if (row?.buttons is null)
            {
                continue;
            }

            foreach (var btn in row.buttons)
            {
                if (btn is null)
                {
                    continue;
                }

                var accessor = ButtonAccessors.GetOrAdd(btn.GetType(), static t => new InlineButtonAccessor(t));
                var extracted = accessor.Extract(btn);
                if (extracted is not null)
                {
                    list.Add(extracted);
                }
            }
        }

        return list;
    }

    private async Task<T> ExecuteRpcWithRetryAsync<T>(
        Func<Client, InputPeerUser, Task<T>> operation,
        string operationName,
        CancellationToken ct)
    {
        const int maxAttempts = 3;
        int[] backoffSeconds = [2, 5, 12];

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var client = _client;
            var peer = _botPeer;

            if (client is null || peer is null || !_isConnected || client.Disconnected)
            {
                await ReconnectAsync(ct).ConfigureAwait(false);
                client = _client ?? throw new InvalidOperationException("Клиент Telegram не инициализирован.");
                peer = _botPeer ?? throw new InvalidOperationException("Целевой бот не разрешён.");
            }

            try
            {
                return await operation(client, peer).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Code == 420)
            {
                var waitSec = Math.Clamp(ex.X > 0 ? ex.X : 5, 1, 300);
                Log.Warning(
                    "Telegram вернул FLOOD_WAIT_{WaitSeconds} при выполнении {Operation} (попытка {Attempt}/{Max}). Ожидание...",
                    waitSec,
                    operationName,
                    attempt,
                    maxAttempts);

                if (attempt == maxAttempts)
                {
                    throw;
                }

                await Task.Delay(TimeSpan.FromSeconds(waitSec + 1), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientNetworkError(ex))
            {
                _isConnected = false;
                var delaySec = backoffSeconds[Math.Min(attempt - 1, backoffSeconds.Length - 1)];
                Log.Warning(
                    ex,
                    "Сетевой сбой при вызове Telegram {Operation} (попытка {Attempt}/{Max}). Повтор через {DelaySec} сек.",
                    operationName,
                    attempt,
                    maxAttempts,
                    delaySec);

                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Не удалось выполнить запрос Telegram {operationName}.");
    }

    private static bool IsTransientNetworkError(Exception ex) =>
        ex is IOException or SocketException or TimeoutException ||
        (ex is WTException && ex is not RpcException);

    private async Task ConsumeIncomingUpdatesAsync(CancellationToken ct)
    {
        var reader = _incomingChannel.Reader;
        while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (reader.TryRead(out var msg))
            {
                var handler = BotMessageReceived;
                if (handler is null)
                {
                    continue;
                }

                foreach (var subscriber in handler.GetInvocationList().Cast<Func<BotIncomingMessage, Task>>())
                {
                    try
                    {
                        await subscriber(msg).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Ошибка в подписчике BotMessageReceived для сообщения #{MessageId}.", msg.Id);
                    }
                }
            }
        }
    }

    private void DisposeClientInternal()
    {
        var oldClient = Interlocked.Exchange(ref _client, null);
        _updateManager = null;
        _botPeer = null;
        _botUserId = 0;

        if (oldClient is not null)
        {
            try
            {
                oldClient.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Игнорируемая ошибка при освобождении экземпляра WTelegram.Client.");
            }
        }
    }

    private static void ConfigureWTelegramInternalLogger()
    {
        if (Interlocked.Exchange(ref _wtelegramLogConfigured, 1) == 1)
        {
            return;
        }

        Helpers.Log = (level, message) =>
        {
            if (level < 3 || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (level == 3)
            {
                Log.Warning("[WTelegram] {Message}", message);
            }
            else
            {
                Log.Error("[WTelegram] {Message}", message);
            }
        };
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    private sealed class InlineButtonAccessor
    {
        private const BindingFlags LookupFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase;

        private readonly MemberInfo? _textMember;
        private readonly MemberInfo? _dataMember;
        private readonly MemberInfo? _urlMember;

        public InlineButtonAccessor(Type buttonType)
        {
            _textMember = FindMember(buttonType, "text", typeof(string));
            _dataMember = FindMember(buttonType, "data", typeof(byte[]));
            _urlMember = FindMember(buttonType, "url", typeof(string));
        }

        public BotInlineButton? Extract(KeyboardInlineButton instance)
        {
            var text = ReadValue<string>(_textMember, instance) ?? string.Empty;
            var data = ReadValue<byte[]>(_dataMember, instance);
            var url = ReadValue<string>(_urlMember, instance);

            if (string.IsNullOrEmpty(text) && data is null && url is null)
            {
                return null;
            }

            return new BotInlineButton(text, data, url);
        }

        private static MemberInfo? FindMember(Type type, string name, Type expectedValueType)
        {
            if (type.GetField(name, LookupFlags) is { } field && field.FieldType == expectedValueType)
            {
                return field;
            }

            if (type.GetProperty(name, LookupFlags) is { CanRead: true } prop && prop.PropertyType == expectedValueType)
            {
                return prop;
            }

            return null;
        }

        private static T? ReadValue<T>(MemberInfo? member, object target) where T : class =>
            member switch
            {
                FieldInfo f => f.GetValue(target) as T,
                PropertyInfo p => p.GetValue(target) as T,
                _ => null
            };
    }
}
