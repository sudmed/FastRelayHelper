using System.Text;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Parsing;

namespace FastRelayHelper.Core.Services;

public enum RelayLogLevel
{
    Info,
    Warning,
    Error
}

public delegate void RelayLogHandler(RelayLogLevel level, string message, Exception? exception = null);

public sealed record OrchestratorStatusSnapshot(
    TrayHealthState HealthState,
    bool IsPaused,
    string? CurrentDohUrl,
    string? Server,
    DateTimeOffset? ExpiresAt,
    bool UrlChangeUnacknowledged,
    string? LastError);

public sealed class RelayOrchestrator : IAsyncDisposable
{
    private const int MaxTrackedRenewMessageIds = 32;

    private readonly AppConfig _config;
    private readonly IStateStore _stateStore;
    private readonly ITelegramRelayClient _telegram;
    private readonly INotificationDispatcher _notifications;
    private readonly IDohProbeClient _dohProbe;
    private readonly IRenewalCircuitBreaker _circuitBreaker;
    private readonly IClock _clock;
    private readonly BotScreenParser _parser;
    private readonly BotMessageClassifier _classifier;
    private readonly DohUrlChangeDetector _urlDetector;
    private readonly AlertDeduplicator _deduplicator;
    private readonly RelayLogHandler? _logger;
    private readonly TimeSpan _navigationStepDelay;

    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Queue<int> _handledRenewMessageOrder = new();
    private readonly HashSet<int> _handledRenewMessageIds = [];
    private readonly object _debounceSync = new();

    private CancellationTokenSource? _announcementDebounceCts;
    private Task? _renewalLoopTask;
    private Task? _dohLoopTask;

    private volatile bool _hasTelegramError;
    private volatile bool _hasRenewalError;
    private volatile string? _lastError;
    private OrchestratorStatusSnapshot _currentStatus;
    private bool _disposed;

    public RelayOrchestrator(
        AppConfig config,
        IStateStore stateStore,
        ITelegramRelayClient telegram,
        INotificationDispatcher notifications,
        IDohProbeClient dohProbe,
        IRenewalCircuitBreaker circuitBreaker,
        IClock clock,
        RelayLogHandler? logger = null,
        TimeSpan? navigationStepDelay = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _telegram = telegram ?? throw new ArgumentNullException(nameof(telegram));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _dohProbe = dohProbe ?? throw new ArgumentNullException(nameof(dohProbe));
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
        _navigationStepDelay = navigationStepDelay ?? TimeSpan.FromMilliseconds(1200);

        _parser = new BotScreenParser(_config.Patterns);
        _classifier = new BotMessageClassifier(_config.Patterns);
        _urlDetector = new DohUrlChangeDetector();
        _deduplicator = new AlertDeduplicator();

        _currentStatus = new OrchestratorStatusSnapshot(
            TrayHealthState.Active,
            IsPaused: false,
            CurrentDohUrl: null,
            Server: null,
            ExpiresAt: null,
            UrlChangeUnacknowledged: false,
            LastError: null);

        _telegram.BotMessageReceived += OnBotMessageReceivedAsync;
    }

    public OrchestratorStatusSnapshot CurrentStatus => _currentStatus;

    public event Action<OrchestratorStatusSnapshot>? StatusChanged;

    public async Task StartAsync(
        Func<string, CancellationToken, Task<string?>>? authPromptAsync = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var initialState = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
        PublishStatus(initialState);

        try
        {
            await _telegram.ConnectAsync(authPromptAsync, ct).ConfigureAwait(false);
            _hasTelegramError = false;
            _lastError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _hasTelegramError = true;
            _lastError = $"Ошибка подключения Telegram: {ex.Message}";
            Log(RelayLogLevel.Error, "Не удалось подключиться к Telegram при запуске.", ex);
            PublishStatus(await _stateStore.LoadAsync(ct).ConfigureAwait(false));
        }

        if (!_hasTelegramError)
        {
            await CatchUpAndProactiveCheckAsync(forceProfileSyncIfEmpty: true, ct).ConfigureAwait(false);
        }

        _renewalLoopTask = Task.Run(() => RunPeriodicRenewalLoopAsync(_shutdownCts.Token), CancellationToken.None);
        _dohLoopTask = Task.Run(() => RunPeriodicDohHealthcheckLoopAsync(_shutdownCts.Token), CancellationToken.None);
    }

    public async Task HandleSystemResumeAsync(bool skipDelay = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var resumeDelaySec = Math.Max(0, _config.Renewal.ResumeDelaySeconds);
        if (!skipDelay && resumeDelaySec > 0)
        {
            Log(RelayLogLevel.Info, $"Выход Windows из сна: ожидание {resumeDelaySec} сек для готовности сети.");
            await Task.Delay(TimeSpan.FromSeconds(resumeDelaySec), ct).ConfigureAwait(false);
        }

        try
        {
            await _telegram.ReconnectAsync(ct).ConfigureAwait(false);
            _hasTelegramError = false;
            if (!_hasRenewalError && !_circuitBreaker.IsTripped)
            {
                _lastError = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _hasTelegramError = true;
            _lastError = $"Нет связи с Telegram после сна: {ex.Message}";
            Log(RelayLogLevel.Error, "Сбой переподключения Telegram после выхода из сна.", ex);
            PublishStatus(await _stateStore.LoadAsync(ct).ConfigureAwait(false));
            return;
        }

        await CatchUpAndProactiveCheckAsync(forceProfileSyncIfEmpty: true, ct).ConfigureAwait(false);
    }

    public async Task CheckAndRenewNowAsync(bool isManualUserAction = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
        if (!isManualUserAction && (state.IsPaused || _circuitBreaker.IsTripped))
        {
            PublishStatus(state);
            return;
        }

        if (!isManualUserAction &&
            state.ExpiresAt.HasValue &&
            !string.IsNullOrWhiteSpace(state.CurrentDohUrl) &&
            (state.ExpiresAt.Value - _clock.UtcNow).TotalHours >= _config.Renewal.ProactiveThresholdHours)
        {
            PublishStatus(state);
            return;
        }

        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);

            if (isManualUserAction && _circuitBreaker.IsTripped)
            {
                _circuitBreaker.Reset();
            }

            var (freshProfile, latestMsg, candidateRenew) = await FetchFreshProfileCoreAsync(ct).ConfigureAwait(false);
            _hasTelegramError = false;

            if (freshProfile is not null)
            {
                state = await ApplyObservedProfileAsync(freshProfile, isRenewal: false, ct).ConfigureAwait(false);

                var remainingHours = (freshProfile.ExpiresAt - _clock.UtcNow).TotalHours;
                var threshold = isManualUserAction
                    ? _config.Renewal.WarningThresholdHours
                    : _config.Renewal.ProactiveThresholdHours;

                if (remainingHours >= threshold)
                {
                    if (isManualUserAction)
                    {
                        _hasRenewalError = false;
                        _lastError = null;
                        PublishStatus(state);
                    }

                    Log(
                        RelayLogLevel.Info,
                        $"Профиль актуален (до {MoscowTime.FormatFull(freshProfile.ExpiresAt)}), продление сейчас не требуется.");
                    return;
                }
            }

            if (candidateRenew is var (renewMsg, renewBtn))
            {
                await ExecuteRenewalClickAndVerifyCoreAsync(
                    renewMsg,
                    renewBtn,
                    baselineExpiresAt: freshProfile?.ExpiresAt ?? state.ExpiresAt,
                    bypassCircuitBreaker: false,
                    ct).ConfigureAwait(false);
                return;
            }

            if (freshProfile is null)
            {
                _hasRenewalError = true;
                _lastError = "Не удалось прочитать профиль бота.";
                var dump = latestMsg?.FormatDiagnosticDump() ?? "<история сообщений пуста>";
                Log(RelayLogLevel.Error, $"Не удалось получить экран профиля в боте. Дамп:\n{dump}");
                PublishStatus(await _stateStore.LoadAsync(ct).ConfigureAwait(false));
            }
            else if (isManualUserAction)
            {
                Log(
                    RelayLogLevel.Info,
                    "Кнопка продления пока не отображается ботом (ожидается окно < 8 часов до истечения).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _hasTelegramError = true;
            _lastError = ex.Message;
            Log(RelayLogLevel.Error, "Ошибка при проверке профиля или продлении доступа.", ex);
            PublishStatus(await _stateStore.LoadAsync(CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task<ServerStatusInfo?> CheckServerStatusNowAsync(
        bool notifyUser = false,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var status = await QueryServerStatusCoreAsync(ct).ConfigureAwait(false);
            _hasTelegramError = false;

            if (notifyUser)
            {
                if (status is not null)
                {
                    var summary = status.FormatSummary();
                    await _notifications.NotifyAlertAsync(
                        "Статус серверов Fast Relay",
                        summary,
                        summary,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    await _notifications.NotifyAlertAsync(
                        "Статус серверов Fast Relay",
                        "Не удалось распознать экран статуса серверов.",
                        "Бот не вернул ожидаемый экран 'Статус серверов'. Проверьте логи приложения.",
                        ct).ConfigureAwait(false);
                }
            }

            PublishStatus(await _stateStore.LoadAsync(ct).ConfigureAwait(false));
            return status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _hasTelegramError = true;
            _lastError = ex.Message;
            Log(RelayLogLevel.Error, "Ошибка при запросе статуса серверов.", ex);
            PublishStatus(await _stateStore.LoadAsync(CancellationToken.None).ConfigureAwait(false));
            return null;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task RunDohHealthcheckOnceAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (!_config.DohHealthcheck.Enabled)
        {
            return;
        }

        var state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
        if (state.IsPaused || string.IsNullOrWhiteSpace(state.CurrentDohUrl))
        {
            return;
        }

        var targetUrl = state.CurrentDohUrl;
        var probeDomain = string.IsNullOrWhiteSpace(_config.DohHealthcheck.ProbeDomain)
            ? "check.ntgw-relay.site"
            : _config.DohHealthcheck.ProbeDomain.Trim();

        var probeResult = await _dohProbe.ProbeAsync(targetUrl, probeDomain, ct).ConfigureAwait(false);

        if (probeResult.IsSuccess)
        {
            var wasInAlert = false;
            var updatedState = await _stateStore.UpdateAsync(s =>
            {
                wasInAlert = s.IsDohInAlertState;
                s.ConsecutiveDohFailures = 0;
                s.IsDohInAlertState = false;
            }, ct).ConfigureAwait(false);

            if (wasInAlert && !_hasTelegramError && !_hasRenewalError && !_circuitBreaker.IsTripped)
            {
                _lastError = null;
            }

            PublishStatus(updatedState);

            if (wasInAlert)
            {
                Log(RelayLogLevel.Info, $"DoH-эндпоинт восстановлен ({probeResult.Elapsed.TotalMilliseconds:0} мс).");
                await _notifications.NotifyAlertAsync(
                    "DoH-эндпоинт восстановлен",
                    $"Проверка RFC 8484 успешна ({probeResult.Elapsed.TotalMilliseconds:0} мс).",
                    $"Доступность персональной DoH-ссылки восстановлена.\nURL: {targetUrl}\nВремя отклика: {probeResult.Elapsed.TotalMilliseconds:0} мс.",
                    ct).ConfigureAwait(false);
            }

            return;
        }

        var threshold = Math.Max(1, _config.DohHealthcheck.FailureThreshold);
        var crossedAlertThreshold = false;
        var failureCount = 0;

        var failedState = await _stateStore.UpdateAsync(s =>
        {
            s.ConsecutiveDohFailures++;
            failureCount = s.ConsecutiveDohFailures;

            if (s.ConsecutiveDohFailures >= threshold && !s.IsDohInAlertState)
            {
                s.IsDohInAlertState = true;
                crossedAlertThreshold = true;
            }
        }, ct).ConfigureAwait(false);

        Log(
            RelayLogLevel.Warning,
            $"Сбой проверки DoH ({failureCount}/{threshold}): {probeResult.ErrorMessage}");

        if (!crossedAlertThreshold)
        {
            PublishStatus(failedState);
            return;
        }

        _lastError = $"DoH недоступен ({probeResult.ErrorMessage})";
        PublishStatus(failedState);

        ServerStatusInfo? botServerStatus = null;
        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            botServerStatus = await QueryServerStatusCoreAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(RelayLogLevel.Warning, "Не удалось запросить статус серверов у бота после сбоя DoH.", ex);
        }
        finally
        {
            _operationLock.Release();
        }

        var serverSummary = botServerStatus is not null
            ? botServerStatus.FormatSummary()
            : "Статус узлов из бота недоступен.";

        var toastBody = $"Ошибка ({failureCount} подряд): {probeResult.ErrorMessage}\n{serverSummary}";

        var emailSb = new StringBuilder();
        emailSb.AppendLine($"Персональный DoH-эндпоинт не прошёл {failureCount} проверки RFC 8484 подряд.");
        emailSb.Append("DoH URL: ").AppendLine(targetUrl);
        emailSb.Append("Домен зонда: ").AppendLine(probeDomain);
        emailSb.Append("Причина: ").AppendLine(probeResult.ErrorMessage ?? "неизвестно");
        emailSb.AppendLine();
        emailSb.AppendLine("Статус узлов по данным бота @ntgw_smartdns_bot:");
        emailSb.AppendLine(serverSummary);

        await _notifications.NotifyAlertAsync(
            "Сбой проверки DoH Fast Relay",
            toastBody,
            emailSb.ToString(),
            ct).ConfigureAwait(false);
    }

    public async Task ProcessIncomingMessageAsync(BotIncomingMessage message, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(message);

        var kind = _classifier.Classify(message);

        switch (kind)
        {
            case BotMessageKind.MainMenu:
            case BotMessageKind.RenewalConfirmation:
            case BotMessageKind.ServerStatus:
                await AdvanceWatermarkAndPublishAsync(message.Id, ct).ConfigureAwait(false);
                break;

            case BotMessageKind.Profile:
                await AdvanceWatermarkAndPublishAsync(message.Id, ct).ConfigureAwait(false);
                if (_parser.TryParseProfile(message.Text, out var parsedProfile) && parsedProfile is not null)
                {
                    var updated = await ApplyObservedProfileAsync(parsedProfile, isRenewal: false, ct).ConfigureAwait(false);
                    var renewOnProfile = _parser.FindRenewButton(message.Buttons);
                    if (renewOnProfile is not null &&
                        !updated.IsPaused &&
                        !_circuitBreaker.IsTripped &&
                        !IsRenewMessageHandled(message.Id) &&
                        (parsedProfile.ExpiresAt - _clock.UtcNow).TotalHours <= _config.Renewal.WarningThresholdHours)
                    {
                        await TryReactiveRenewalAsync(message, renewOnProfile, updated.ExpiresAt, ct).ConfigureAwait(false);
                    }
                }
                break;

            case BotMessageKind.RenewalPrompt:
                await AdvanceWatermarkAndPublishAsync(message.Id, ct).ConfigureAwait(false);
                var renewBtn = _parser.FindRenewButton(message.Buttons);
                if (renewBtn is not null)
                {
                    var currentState = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
                    if (currentState.IsPaused || _circuitBreaker.IsTripped)
                    {
                        Log(RelayLogLevel.Info, $"Получен запрос продления #{message.Id}, но автоматика на паузе.");
                        break;
                    }

                    if (IsRenewMessageHandled(message.Id))
                    {
                        break;
                    }

                    if (currentState.ExpiresAt.HasValue &&
                        (currentState.ExpiresAt.Value - _clock.UtcNow).TotalHours > _config.Renewal.WarningThresholdHours + 1.0)
                    {
                        break;
                    }

                    await TryReactiveRenewalAsync(message, renewBtn, currentState.ExpiresAt, ct).ConfigureAwait(false);
                }
                break;

            case BotMessageKind.ServiceAnnouncement:
                var shouldAlertAnnouncement = false;
                var afterAnnState = await _stateStore.UpdateAsync(
                    s => shouldAlertAnnouncement = _deduplicator.ShouldAlertAndRecord(s, message.Id, message.Text, message.IsEdited),
                    ct).ConfigureAwait(false);

                PublishStatus(afterAnnState);

                if (shouldAlertAnnouncement)
                {
                    Log(RelayLogLevel.Warning, $"Получено сервисное объявление бота (#{message.Id}): {message.Text}");
                    await _notifications.NotifyAlertAsync(
                        "Объявление Smart DNS",
                        message.Text,
                        $"Сервисное объявление от бота @ntgw_smartdns_bot:\n\n{message.Text}",
                        ct).ConfigureAwait(false);

                    ScheduleDebouncedAnnouncementRecheck();
                }
                break;

            case BotMessageKind.Unknown:
            default:
                var shouldAlertUnknown = false;
                var afterUnkState = await _stateStore.UpdateAsync(
                    s => shouldAlertUnknown = _deduplicator.ShouldAlertAndRecord(s, message.Id, message.Text, message.IsEdited),
                    ct).ConfigureAwait(false);

                PublishStatus(afterUnkState);

                if (shouldAlertUnknown)
                {
                    var dump = message.FormatDiagnosticDump();
                    Log(RelayLogLevel.Warning, $"Нераспознанное сообщение от бота:\n{dump}");
                    await _notifications.NotifyAlertAsync(
                        "Неизвестное сообщение от бота",
                        string.IsNullOrWhiteSpace(message.Text) ? "Бот прислал сообщение без распознанного текста." : message.Text,
                        $"Получено нераспознанное сообщение от @ntgw_smartdns_bot:\n\n{dump}",
                        ct).ConfigureAwait(false);
                }
                break;
        }
    }

    public async Task AcknowledgeUrlChangeAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var updated = await _stateStore.UpdateAsync(s =>
        {
            s.UrlChangeUnacknowledged = false;
        }, ct).ConfigureAwait(false);

        PublishStatus(updated);
    }

    public async Task SetPausedAsync(bool paused, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (!paused)
        {
            _circuitBreaker.Reset();
            _hasRenewalError = false;
            if (!_hasTelegramError)
            {
                _lastError = null;
            }
        }

        var updated = await _stateStore.UpdateAsync(s =>
        {
            s.IsPaused = paused;
        }, ct).ConfigureAwait(false);

        Log(RelayLogLevel.Info, paused ? "Автоматика поставлена на паузу." : "Автоматика возобновлена.");
        PublishStatus(updated);
    }

    public async Task TogglePauseAsync(CancellationToken ct = default)
    {
        var current = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
        await SetPausedAsync(!current.IsPaused, ct).ConfigureAwait(false);
    }

    public async Task SendTestNotificationAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
        await _notifications.NotifyTestAsync(state.CurrentDohUrl, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _telegram.BotMessageReceived -= OnBotMessageReceivedAsync;

        CancelDebounceTimer();
        _shutdownCts.Cancel();

        if (_renewalLoopTask is not null)
        {
            try
            {
                await _renewalLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_dohLoopTask is not null)
        {
            try
            {
                await _dohLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _operationLock.Dispose();
        _shutdownCts.Dispose();
    }

    private Task OnBotMessageReceivedAsync(BotIncomingMessage message) =>
        ProcessIncomingMessageAsync(message, _shutdownCts.Token);

    private async Task CatchUpAndProactiveCheckAsync(bool forceProfileSyncIfEmpty, CancellationToken ct)
    {
        try
        {
            var state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
            var recentMessages = await _telegram.GetRecentMessagesAsync(limit: 8, ct).ConfigureAwait(false);
            _hasTelegramError = false;

            foreach (var msg in recentMessages.Where(m => m.Id > state.LastProcessedMessageId).OrderBy(m => m.Id))
            {
                await ProcessIncomingMessageAsync(msg, ct).ConfigureAwait(false);
            }

            state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
            if (state.IsPaused || _circuitBreaker.IsTripped)
            {
                PublishStatus(state);
                return;
            }

            var needsInitialSync = forceProfileSyncIfEmpty &&
                                   (string.IsNullOrWhiteSpace(state.CurrentDohUrl) || !state.ExpiresAt.HasValue);

            var needsProactiveRenewal = state.ExpiresAt.HasValue &&
                                        (state.ExpiresAt.Value - _clock.UtcNow).TotalHours < _config.Renewal.ProactiveThresholdHours;

            if (needsInitialSync || needsProactiveRenewal)
            {
                await CheckAndRenewNowAsync(isManualUserAction: false, ct).ConfigureAwait(false);
            }
            else
            {
                PublishStatus(state);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _hasTelegramError = true;
            _lastError = ex.Message;
            Log(RelayLogLevel.Error, "Ошибка при первичной синхронизации истории бота.", ex);
            PublishStatus(await _stateStore.LoadAsync(CancellationToken.None).ConfigureAwait(false));
        }
    }

    private async Task TryReactiveRenewalAsync(
        BotIncomingMessage message,
        BotInlineButton renewButton,
        DateTimeOffset? baselineExpiresAt,
        CancellationToken ct)
    {
        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRenewMessageHandled(message.Id))
            {
                return;
            }

            var state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
            if (state.IsPaused || _circuitBreaker.IsTripped)
            {
                return;
            }

            await ExecuteRenewalClickAndVerifyCoreAsync(
                message,
                renewButton,
                baselineExpiresAt ?? state.ExpiresAt,
                bypassCircuitBreaker: false,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task ExecuteRenewalClickAndVerifyCoreAsync(
        BotIncomingMessage sourceMessage,
        BotInlineButton renewButton,
        DateTimeOffset? baselineExpiresAt,
        bool bypassCircuitBreaker,
        CancellationToken ct)
    {
        if (!bypassCircuitBreaker && !_circuitBreaker.TryRecordAttempt())
        {
            _hasRenewalError = true;
            _lastError = "Сработал Circuit Breaker: превышен лимит 3 попыток продления в час.";

            var pausedState = await _stateStore.UpdateAsync(s =>
            {
                s.IsPaused = true;
            }, ct).ConfigureAwait(false);

            Log(RelayLogLevel.Error, _lastError);
            PublishStatus(pausedState);

            await _notifications.NotifyAlertAsync(
                "Автопродление остановлено (Circuit Breaker)",
                "Превышен лимит попыток продления за 1 час. Автопродление поставлено на паузу.",
                "Сработал предохранитель RenewalCircuitBreaker (более 3 автоматических попыток продления за скользящий 1 час).\nАвтопродление переведено на паузу. Проверьте бота вручную и снимите паузу в меню трея.",
                ct).ConfigureAwait(false);

            return;
        }

        MarkRenewMessageHandled(sourceMessage.Id);

        Log(
            RelayLogLevel.Info,
            $"Выполняется автопродление: нажатие [{renewButton.Text}] в сообщении #{sourceMessage.Id}.");

        await _telegram.ClickInlineButtonAsync(sourceMessage.Id, renewButton, ct).ConfigureAwait(false);

        var minVerifyMs = Math.Max(0, _config.Renewal.PostVerifyMinDelayMs);
        var maxVerifyMs = Math.Max(minVerifyMs, _config.Renewal.PostVerifyMaxDelayMs);
        var verifyDelayMs = maxVerifyMs > 0
            ? Random.Shared.Next(minVerifyMs, maxVerifyMs + 1)
            : 0;

        if (verifyDelayMs > 0)
        {
            await Task.Delay(verifyDelayMs, ct).ConfigureAwait(false);
        }

        var (freshProfile, latestBotMessage, _) = await FetchFreshProfileCoreAsync(ct).ConfigureAwait(false);

        var isSuccess = freshProfile is not null &&
                        (baselineExpiresAt.HasValue
                            ? freshProfile.ExpiresAt > baselineExpiresAt.Value
                            : freshProfile.ExpiresAt > _clock.UtcNow.AddHours(_config.Renewal.WarningThresholdHours));

        if (isSuccess && freshProfile is not null)
        {
            _hasRenewalError = false;
            _hasTelegramError = false;
            _lastError = null;

            await ApplyObservedProfileAsync(freshProfile, isRenewal: true, ct).ConfigureAwait(false);
            Log(
                RelayLogLevel.Info,
                $"Доступ успешно продлён до {MoscowTime.FormatFull(freshProfile.ExpiresAt)} (сервер {freshProfile.Server}).");

            await _notifications.NotifyRoutineRenewalAsync(freshProfile, ct).ConfigureAwait(false);
            return;
        }

        _hasRenewalError = true;
        _lastError = "Сбой продления: срок действия доступа не увеличился.";

        var diagnosticDump = latestBotMessage?.FormatDiagnosticDump()
                             ?? sourceMessage.FormatDiagnosticDump();

        Log(
            RelayLogLevel.Error,
            $"Сбой автопродления Fast Relay (ExpiresAt не увеличился). Полный дамп ответа бота:\n{diagnosticDump}");

        PublishStatus(await _stateStore.LoadAsync(ct).ConfigureAwait(false));

        var toastSummary = latestBotMessage is not null && !string.IsNullOrWhiteSpace(latestBotMessage.Text)
            ? $"Срок доступа не обновился. Ответ бота: {latestBotMessage.Text}"
            : "Срок доступа не увеличился после нажатия кнопки продления. Проверьте бота вручную.";

        var emailBody = new StringBuilder()
            .AppendLine("Автоматическое продление доступа в @ntgw_smartdns_bot завершилось неудачей (срок действия не увеличился или получен неожиданный экран).")
            .AppendLine()
            .AppendLine("Полный дамп последнего сообщения бота:")
            .AppendLine(diagnosticDump)
            .ToString();

        await _notifications.NotifyAlertAsync(
            "Сбой автопродления Fast Relay",
            toastSummary,
            emailBody,
            ct).ConfigureAwait(false);
    }

    private async Task<(BotProfileInfo? Profile, BotIncomingMessage? LatestMessage, (BotIncomingMessage Message, BotInlineButton Button)? RenewCandidate)>
        FetchFreshProfileCoreAsync(CancellationToken ct)
    {
        await _telegram.SendCommandAsync("/start", ct).ConfigureAwait(false);
        if (_navigationStepDelay > TimeSpan.Zero)
        {
            await Task.Delay(_navigationStepDelay, ct).ConfigureAwait(false);
        }

        var messages = await _telegram.GetRecentMessagesAsync(limit: 6, ct).ConfigureAwait(false);
        var menuMsg = messages
            .OrderByDescending(m => m.Id)
            .FirstOrDefault(m => _parser.FindProfileButton(m.Buttons) is not null);

        if (menuMsg is not null)
        {
            var profileBtn = _parser.FindProfileButton(menuMsg.Buttons)!;
            await _telegram.ClickInlineButtonAsync(menuMsg.Id, profileBtn, ct).ConfigureAwait(false);

            if (_navigationStepDelay > TimeSpan.Zero)
            {
                await Task.Delay(_navigationStepDelay, ct).ConfigureAwait(false);
            }

            messages = await _telegram.GetRecentMessagesAsync(limit: 6, ct).ConfigureAwait(false);
        }

        BotProfileInfo? bestProfile = null;
        (BotIncomingMessage, BotInlineButton)? renewCandidate = null;
        var orderedNewestFirst = messages.OrderByDescending(m => m.Id).ToList();

        if (menuMsg is not null)
        {
            var editedMenu = orderedNewestFirst.FirstOrDefault(m => m.Id == menuMsg.Id);
            if (editedMenu is not null && _parser.TryParseProfile(editedMenu.Text, out var parsedFromEdited))
            {
                bestProfile = parsedFromEdited;
            }
        }

        foreach (var msg in orderedNewestFirst)
        {
            if (bestProfile is null && _parser.TryParseProfile(msg.Text, out var parsed))
            {
                bestProfile = parsed;
            }

            if (renewCandidate is null && !IsRenewMessageHandled(msg.Id))
            {
                var btn = _parser.FindRenewButton(msg.Buttons);
                if (btn is not null)
                {
                    renewCandidate = (msg, btn);
                }
            }
        }

        var maxId = orderedNewestFirst.Count > 0 ? orderedNewestFirst[0].Id : 0;
        if (maxId > 0)
        {
            await _stateStore.UpdateAsync(s => AlertDeduplicator.AdvanceWatermark(s, maxId), ct).ConfigureAwait(false);
        }

        return (bestProfile, orderedNewestFirst.FirstOrDefault(), renewCandidate);
    }

    private async Task<ServerStatusInfo?> QueryServerStatusCoreAsync(CancellationToken ct)
    {
        await _telegram.SendCommandAsync("/start", ct).ConfigureAwait(false);
        if (_navigationStepDelay > TimeSpan.Zero)
        {
            await Task.Delay(_navigationStepDelay, ct).ConfigureAwait(false);
        }

        var messages = await _telegram.GetRecentMessagesAsync(limit: 6, ct).ConfigureAwait(false);
        var menuMsg = messages
            .OrderByDescending(m => m.Id)
            .FirstOrDefault(m => _parser.FindServerStatusButton(m.Buttons) is not null);

        if (menuMsg is not null)
        {
            var statusBtn = _parser.FindServerStatusButton(menuMsg.Buttons)!;
            await _telegram.ClickInlineButtonAsync(menuMsg.Id, statusBtn, ct).ConfigureAwait(false);

            if (_navigationStepDelay > TimeSpan.Zero)
            {
                await Task.Delay(_navigationStepDelay, ct).ConfigureAwait(false);
            }

            messages = await _telegram.GetRecentMessagesAsync(limit: 6, ct).ConfigureAwait(false);
        }

        var orderedNewestFirst = messages.OrderByDescending(m => m.Id).ToList();
        if (orderedNewestFirst.Count > 0)
        {
            var maxId = orderedNewestFirst[0].Id;
            await _stateStore.UpdateAsync(s => AlertDeduplicator.AdvanceWatermark(s, maxId), ct).ConfigureAwait(false);
        }

        foreach (var msg in orderedNewestFirst)
        {
            if (_parser.TryParseServerStatus(msg.Text, out var parsed) && parsed is not null)
            {
                return parsed;
            }
        }

        return null;
    }

    private async Task<RelayState> ApplyObservedProfileAsync(
        BotProfileInfo profile,
        bool isRenewal,
        CancellationToken ct)
    {
        UrlChangeResult? urlChange = null;
        var now = _clock.UtcNow;

        var updatedState = await _stateStore.UpdateAsync(s =>
        {
            urlChange = _urlDetector.EvaluateAndApply(s, profile.DohUrl);
            s.CurrentDotHost = profile.DotHost ?? s.CurrentDotHost;
            s.Server = profile.Server;
            s.Key = profile.Key ?? s.Key;
            s.PlanStatus = profile.PlanStatus ?? s.PlanStatus;
            s.ExpiresAt = profile.ExpiresAt;
            s.LastProfileSyncAt = now;

            if (isRenewal)
            {
                s.LastRenewalAt = now;
            }
        }, ct).ConfigureAwait(false);

        PublishStatus(updatedState);

        if (urlChange is { IsInitialSync: true })
        {
            Log(RelayLogLevel.Info, $"Первичная синхронизация DoH-ссылки завершена (сервер {profile.Server}).");
        }
        else if (urlChange is { IsChanged: true, PreviousUrl: not null })
        {
            Log(
                RelayLogLevel.Warning,
                $"Обнаружена смена DoH-ссылки (сервер {profile.Server}): {urlChange.PreviousUrl} -> {urlChange.CurrentUrl}");

            await _notifications.NotifyUrlChangedAsync(
                urlChange.PreviousUrl,
                urlChange.CurrentUrl,
                profile,
                ct).ConfigureAwait(false);
        }

        return updatedState;
    }

    private void ScheduleDebouncedAnnouncementRecheck()
    {
        CancellationTokenSource linkedCts;
        lock (_debounceSync)
        {
            _announcementDebounceCts?.Cancel();
            _announcementDebounceCts?.Dispose();
            _announcementDebounceCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            linkedCts = _announcementDebounceCts;
        }

        var delaySec = Math.Max(1, _config.Renewal.AnnouncementRecheckDelaySeconds);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySec), linkedCts.Token).ConfigureAwait(false);

                Log(RelayLogLevel.Info, "Выполняется отложенная проверка профиля и серверов после объявления бота...");

                await _operationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                try
                {
                    var (profile, _, _) = await FetchFreshProfileCoreAsync(linkedCts.Token).ConfigureAwait(false);
                    if (profile is not null)
                    {
                        await ApplyObservedProfileAsync(profile, isRenewal: false, linkedCts.Token).ConfigureAwait(false);
                    }

                    var srvStatus = await QueryServerStatusCoreAsync(linkedCts.Token).ConfigureAwait(false);
                    if (srvStatus is not null)
                    {
                        Log(RelayLogLevel.Info, $"Статус серверов после объявления:\n{srvStatus.FormatSummary()}");
                    }
                }
                finally
                {
                    _operationLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Отменено новым объявлением (дебаунс) или остановкой приложения
            }
            catch (Exception ex)
            {
                Log(RelayLogLevel.Warning, "Ошибка при отложенной проверке после сервисного объявления.", ex);
            }
        }, CancellationToken.None);
    }

    private void CancelDebounceTimer()
    {
        lock (_debounceSync)
        {
            _announcementDebounceCts?.Cancel();
            _announcementDebounceCts?.Dispose();
            _announcementDebounceCts = null;
        }
    }

    private async Task RunPeriodicRenewalLoopAsync(CancellationToken ct)
    {
        var intervalMinutes = Math.Clamp(_config.Renewal.CheckIntervalMinutes, 1, 360);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));

        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await CheckAndRenewNowAsync(isManualUserAction: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log(RelayLogLevel.Error, "Необработанная ошибка в фоновом цикле проверки продления.", ex);
            }
        }
    }

    private async Task RunPeriodicDohHealthcheckLoopAsync(CancellationToken ct)
    {
        if (!_config.DohHealthcheck.Enabled)
        {
            return;
        }

        var intervalMinutes = Math.Clamp(_config.DohHealthcheck.IntervalMinutes, 1, 1440);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));

        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await RunDohHealthcheckOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log(RelayLogLevel.Error, "Необработанная ошибка в фоновом цикле DoH Healthcheck.", ex);
            }
        }
    }

    private async Task AdvanceWatermarkAndPublishAsync(int messageId, CancellationToken ct)
    {
        var state = await _stateStore.UpdateAsync(
            s => AlertDeduplicator.AdvanceWatermark(s, messageId),
            ct).ConfigureAwait(false);
        PublishStatus(state);
    }

    private void PublishStatus(RelayState state)
    {
        var health = ComputeHealthState(state);
        var snapshot = new OrchestratorStatusSnapshot(
            HealthState: health,
            IsPaused: state.IsPaused,
            CurrentDohUrl: state.CurrentDohUrl,
            Server: state.Server,
            ExpiresAt: state.ExpiresAt,
            UrlChangeUnacknowledged: state.UrlChangeUnacknowledged,
            LastError: _lastError);

        _currentStatus = snapshot;

        try
        {
            StatusChanged?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            Log(RelayLogLevel.Warning, "Ошибка в подписчике StatusChanged.", ex);
        }
    }

    private TrayHealthState ComputeHealthState(RelayState state)
    {
        if (_circuitBreaker.IsTripped)
        {
            return TrayHealthState.Error;
        }

        if (state.IsPaused)
        {
            return TrayHealthState.Paused;
        }

        if (_hasTelegramError || _hasRenewalError || state.IsDohInAlertState)
        {
            return TrayHealthState.Error;
        }

        if (state.UrlChangeUnacknowledged)
        {
            return TrayHealthState.Warning;
        }

        if (state.ExpiresAt.HasValue &&
            (state.ExpiresAt.Value - _clock.UtcNow).TotalHours < _config.Renewal.WarningThresholdHours)
        {
            return TrayHealthState.Warning;
        }

        return TrayHealthState.Active;
    }

    private bool IsRenewMessageHandled(int messageId)
    {
        lock (_handledRenewMessageIds)
        {
            return _handledRenewMessageIds.Contains(messageId);
        }
    }

    private void MarkRenewMessageHandled(int messageId)
    {
        if (messageId <= 0)
        {
            return;
        }

        lock (_handledRenewMessageIds)
        {
            if (_handledRenewMessageIds.Add(messageId))
            {
                _handledRenewMessageOrder.Enqueue(messageId);
                while (_handledRenewMessageOrder.Count > MaxTrackedRenewMessageIds)
                {
                    var evicted = _handledRenewMessageOrder.Dequeue();
                    _handledRenewMessageIds.Remove(evicted);
                }
            }
        }
    }

    private void Log(RelayLogLevel level, string message, Exception? exception = null)
    {
        _logger?.Invoke(level, message, exception);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
