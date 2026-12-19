using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Services;
using FastRelayHelper.Telegram;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class RelayOrchestratorTests
{
    [Fact]
    public async Task StartAsync_PerformsSilentInitialSync_WithoutFalseUrlChangeAlert()
    {
        var harness = new OrchestratorTestHarness();
        harness.Telegram.CurrentServer = "s2";
        harness.Telegram.CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456";
        harness.Telegram.CurrentExpiresAt = harness.Clock.UtcNow.AddHours(36);

        await using var orchestrator = harness.CreateOrchestrator();
        await orchestrator.StartAsync();

        var state = await harness.StateStore.LoadAsync();
        Assert.Equal("https://s2.ntgw-relay.site/dns-query/u123456", state.CurrentDohUrl);
        Assert.False(state.UrlChangeUnacknowledged);
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);
        Assert.Empty(harness.Notifications.UrlChanges);
        Assert.Empty(harness.Notifications.Alerts);
    }

    [Fact]
    public async Task ReactiveRenewal_ClicksOnlySafeRenewButton_VerifiesProfileAndSendsRoutineNotification()
    {
        var harness = new OrchestratorTestHarness();
        var initialExpiry = harness.Clock.UtcNow.AddHours(7);

        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = initialExpiry
        });

        harness.Telegram.CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456";
        harness.Telegram.CurrentExpiresAt = initialExpiry;
        harness.Telegram.OnRenewClicked = () =>
        {
            harness.Telegram.CurrentExpiresAt = harness.Clock.UtcNow.AddHours(48);
        };

        await using var orchestrator = harness.CreateOrchestrator();

        var prompt = new BotIncomingMessage(
            Id: 50,
            Timestamp: harness.Clock.UtcNow,
            Text: "⏰ До окончания вашего доступа осталось менее 8 часов. Нажмите кнопку ниже, чтобы продлить доступ на 2 дня.",
            Buttons:
            [
                new BotInlineButton("❤️ Поддержать проект", [1]),
                new BotInlineButton("🔄 Продлить доступ (2 дн.)", [2])
            ]);

        await orchestrator.ProcessIncomingMessageAsync(prompt);

        var state = await harness.StateStore.LoadAsync();
        Assert.True(state.ExpiresAt > initialExpiry.AddHours(40));
        Assert.Single(harness.Notifications.RoutineRenewals);
        Assert.Empty(harness.Notifications.Alerts);
        Assert.DoesNotContain(harness.Telegram.ClickedButtonLabels, b => b.Contains("Поддержать", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(harness.Telegram.ClickedButtonLabels, b => b.Contains("Продлить", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);
    }

    [Fact]
    public async Task UrlChange_SetsYellowWarningAndNotifies_UntilAcknowledged()
    {
        var harness = new OrchestratorTestHarness();
        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = harness.Clock.UtcNow.AddHours(30)
        });

        harness.Telegram.CurrentServer = "s3";
        harness.Telegram.CurrentDohUrl = "https://s3.ntgw-relay.site/dns-query/u123456";
        harness.Telegram.CurrentExpiresAt = harness.Clock.UtcNow.AddHours(30);

        await using var orchestrator = harness.CreateOrchestrator();
        await orchestrator.CheckAndRenewNowAsync(isManualUserAction: true);

        Assert.Single(harness.Notifications.UrlChanges);
        Assert.Equal("https://s2.ntgw-relay.site/dns-query/u123456", harness.Notifications.UrlChanges[0].OldUrl);
        Assert.Equal("https://s3.ntgw-relay.site/dns-query/u123456", harness.Notifications.UrlChanges[0].NewUrl);
        Assert.Equal(TrayHealthState.Warning, orchestrator.CurrentStatus.HealthState);
        Assert.True(orchestrator.CurrentStatus.UrlChangeUnacknowledged);

        await orchestrator.AcknowledgeUrlChangeAsync();

        Assert.False(orchestrator.CurrentStatus.UrlChangeUnacknowledged);
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);
    }

    [Fact]
    public async Task ProactiveCheck_WhenUserAlreadyRenewedOnPhone_UpdatesStateWithoutSpendingCircuitBreaker()
    {
        var harness = new OrchestratorTestHarness();
        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = harness.Clock.UtcNow.AddHours(4)
        });

        harness.Telegram.CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456";
        harness.Telegram.CurrentExpiresAt = harness.Clock.UtcNow.AddHours(45);

        await using var orchestrator = harness.CreateOrchestrator();
        await orchestrator.CheckAndRenewNowAsync(isManualUserAction: false);

        var state = await harness.StateStore.LoadAsync();
        Assert.Equal(0, harness.CircuitBreaker.AttemptsInWindow);
        Assert.True((state.ExpiresAt!.Value - harness.Clock.UtcNow).TotalHours > 44);
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);
    }

    [Fact]
    public async Task RenewalFailure_WhenCaptchaReturned_SetsRedErrorLogsDumpAndSendsEmergencyAlert()
    {
        var harness = new OrchestratorTestHarness();
        var initialExpiry = harness.Clock.UtcNow.AddHours(5);

        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = initialExpiry
        });

        harness.Telegram.CurrentExpiresAt = initialExpiry;
        harness.Telegram.OnRenewClicked = () =>
        {
            harness.Telegram.OverrideProfileScreenText = "🤖 Проверка безопасности: нажмите на правильный символ";
        };

        await using var orchestrator = harness.CreateOrchestrator();

        var prompt = new BotIncomingMessage(
            Id: 77,
            Timestamp: harness.Clock.UtcNow,
            Text: "⏰ До окончания вашего доступа осталось менее 8 часов.",
            Buttons: [new BotInlineButton("🔄 Продлить доступ (2 дн.)", [5])]);

        await orchestrator.ProcessIncomingMessageAsync(prompt);

        Assert.Equal(TrayHealthState.Error, orchestrator.CurrentStatus.HealthState);
        Assert.Single(harness.Notifications.Alerts);
        Assert.Contains("Проверка безопасности", harness.Notifications.Alerts[0].EmailBody);
        Assert.Contains(harness.Logs, l => l.Level == RelayLogLevel.Error && l.Message.Contains("Проверка безопасности"));
    }

    [Fact]
    public async Task CircuitBreaker_TripsOnFourthAttempt_PausesAndSetsRedErrorState()
    {
        var harness = new OrchestratorTestHarness();
        var expiry = harness.Clock.UtcNow.AddHours(5);

        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = expiry
        });

        harness.CircuitBreaker.TryRecordAttempt();
        harness.CircuitBreaker.TryRecordAttempt();
        harness.CircuitBreaker.TryRecordAttempt();

        await using var orchestrator = harness.CreateOrchestrator();

        var prompt = new BotIncomingMessage(
            Id: 90,
            Timestamp: harness.Clock.UtcNow,
            Text: "⏰ До окончания вашего доступа осталось менее 8 часов.",
            Buttons: [new BotInlineButton("🔄 Продлить доступ (2 дн.)", [9])]);

        await orchestrator.ProcessIncomingMessageAsync(prompt);

        var state = await harness.StateStore.LoadAsync();
        Assert.True(harness.CircuitBreaker.IsTripped);
        Assert.True(state.IsPaused);
        Assert.Equal(TrayHealthState.Error, orchestrator.CurrentStatus.HealthState);
        Assert.DoesNotContain(harness.Telegram.ClickedButtonLabels, b => b.Contains("Продлить"));
        Assert.Single(harness.Notifications.Alerts);
        Assert.Contains("Circuit Breaker", harness.Notifications.Alerts[0].Title);
    }

    [Fact]
    public async Task DohHealthcheck_AlertsOnceAtThresholdWithServerStatus_AndNotifiesRecovery()
    {
        var harness = new OrchestratorTestHarness();
        harness.Config.DohHealthcheck.FailureThreshold = 3;

        await harness.StateStore.SaveAsync(new RelayState
        {
            CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u123456",
            Server = "s2",
            ExpiresAt = harness.Clock.UtcNow.AddHours(30)
        });

        harness.DohProbe.NextResult = new DohProbeResult(false, 502, null, TimeSpan.FromMilliseconds(50), "HTTP 502 (Bad Gateway)");

        await using var orchestrator = harness.CreateOrchestrator();

        await orchestrator.RunDohHealthcheckOnceAsync();
        await orchestrator.RunDohHealthcheckOnceAsync();
        Assert.Empty(harness.Notifications.Alerts);
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);

        await orchestrator.RunDohHealthcheckOnceAsync();
        Assert.Single(harness.Notifications.Alerts);
        Assert.Equal(TrayHealthState.Error, orchestrator.CurrentStatus.HealthState);
        Assert.Contains("Основной узел (S2)", harness.Notifications.Alerts[0].EmailBody);

        await orchestrator.RunDohHealthcheckOnceAsync();
        Assert.Single(harness.Notifications.Alerts);

        harness.DohProbe.NextResult = new DohProbeResult(true, 200, 0, TimeSpan.FromMilliseconds(35));
        await orchestrator.RunDohHealthcheckOnceAsync();

        Assert.Equal(2, harness.Notifications.Alerts.Count);
        Assert.Contains("восстановлен", harness.Notifications.Alerts[1].Title);
        Assert.Equal(TrayHealthState.Active, orchestrator.CurrentStatus.HealthState);
    }

    private sealed class OrchestratorTestHarness
    {
        public AppConfig Config { get; } = new()
        {
            Renewal = new RenewalConfig
            {
                PostVerifyMinDelayMs = 0,
                PostVerifyMaxDelayMs = 0,
                ResumeDelaySeconds = 0,
                MaxAttemptsPerHour = 3
            }
        };

        public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 18, 18, 0, 0, TimeSpan.Zero));
        public InMemoryStateStore StateStore { get; } = new();
        public FakeTelegramRelayClient Telegram { get; }
        public FakeNotificationDispatcher Notifications { get; } = new();
        public FakeDohProbeClient DohProbe { get; } = new();
        public RenewalCircuitBreaker CircuitBreaker { get; }
        public List<(RelayLogLevel Level, string Message)> Logs { get; } = [];

        public OrchestratorTestHarness()
        {
            Telegram = new FakeTelegramRelayClient(Clock);
            CircuitBreaker = new RenewalCircuitBreaker(Clock, Config.Renewal.MaxAttemptsPerHour);
        }

        public RelayOrchestrator CreateOrchestrator() =>
            new(
                Config,
                StateStore,
                Telegram,
                Notifications,
                DohProbe,
                CircuitBreaker,
                Clock,
                (lvl, msg, _) => Logs.Add((lvl, msg)),
                navigationStepDelay: TimeSpan.Zero);
    }

    private sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public DateTimeOffset LocalNow => UtcNow.ToOffset(TimeSpan.FromHours(3));
    }

    private sealed class InMemoryStateStore : IStateStore
    {
        private RelayState _state = new();

        public Task<RelayState> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult(_state.Clone());

        public Task SaveAsync(RelayState state, CancellationToken ct = default)
        {
            _state = state.Clone();
            return Task.CompletedTask;
        }

        public Task<RelayState> UpdateAsync(Action<RelayState> mutator, CancellationToken ct = default)
        {
            var copy = _state.Clone();
            mutator(copy);
            _state = copy.Clone();
            return Task.FromResult(copy);
        }
    }

    private sealed class FakeTelegramRelayClient(IClock clock) : ITelegramRelayClient
    {
        private readonly List<BotIncomingMessage> _messages = [];
        private int _nextId = 1;

        public bool IsConnected { get; private set; } = true;
        public string CurrentServer { get; set; } = "s2";
        public string CurrentDohUrl { get; set; } = "https://s2.ntgw-relay.site/dns-query/u123456";
        public DateTimeOffset CurrentExpiresAt { get; set; } = clock.UtcNow.AddHours(48);
        public string? OverrideProfileScreenText { get; set; }
        public Action? OnRenewClicked { get; set; }
        public List<string> ClickedButtonLabels { get; } = [];

        public event Func<BotIncomingMessage, Task>? BotMessageReceived;

        public Task ConnectAsync(Func<string, CancellationToken, Task<string?>>? authPromptAsync = null, CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task ReconnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<BotIncomingMessage>> GetRecentMessagesAsync(int limit = 6, CancellationToken ct = default)
        {
            IReadOnlyList<BotIncomingMessage> slice = _messages.TakeLast(limit).ToList();
            return Task.FromResult(slice);
        }

        public Task SendCommandAsync(string command, CancellationToken ct = default)
        {
            if (command == "/start")
            {
                _messages.Add(new BotIncomingMessage(
                    Id: _nextId++,
                    Timestamp: clock.UtcNow,
                    Text: "Главное меню Smart DNS",
                    Buttons:
                    [
                        new BotInlineButton("Мой статус и ссылки", [10]),
                        new BotInlineButton("Статус серверов", [11]),
                        new BotInlineButton("Сбросить ключ", [12]),
                        new BotInlineButton("Деактивировать", [13])
                    ]));
            }

            return Task.CompletedTask;
        }

        public Task ClickInlineButtonAsync(int messageId, BotInlineButton button, CancellationToken ct = default)
        {
            ClickedButtonLabels.Add(button.Text);

            if (button.Text.Contains("Продлить", StringComparison.OrdinalIgnoreCase))
            {
                OnRenewClicked?.Invoke();
                return Task.CompletedTask;
            }

            var idx = _messages.FindIndex(m => m.Id == messageId);
            if (button.Text.Contains("Мой статус и ссылки", StringComparison.OrdinalIgnoreCase))
            {
                var msk = MoscowTime.Convert(CurrentExpiresAt);
                var text = OverrideProfileScreenText ??
                           $"👤 Мой профиль\nСтатус: Базовый (2 дн.)\nСервер: {CurrentServer}\nКлюч: u123456\n" +
                           $"Активен до: {msk:dd.MM.yyyy HH:mm} (мск)\n\n🌐 DoH: {CurrentDohUrl}\n📱 DoT: u123456.{CurrentServer}.ntgw-relay.site";

                var edited = new BotIncomingMessage(messageId, clock.UtcNow, text, [], IsEdited: true);
                if (idx >= 0)
                {
                    _messages[idx] = edited;
                }
                else
                {
                    _messages.Add(edited);
                }
            }
            else if (button.Text.Contains("Статус серверов", StringComparison.OrdinalIgnoreCase))
            {
                const string srvText = "Статус серверов:\n🟢 Основной узел (S2): активен\n🔴 Резервный шлюз: перегружен\nОбновлено: 22:03";
                var edited = new BotIncomingMessage(messageId, clock.UtcNow, srvText, [], IsEdited: true);
                if (idx >= 0)
                {
                    _messages[idx] = edited;
                }
                else
                {
                    _messages.Add(edited);
                }
            }

            _ = BotMessageReceived;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeNotificationDispatcher : INotificationDispatcher
    {
        public List<(string OldUrl, string NewUrl, BotProfileInfo? Profile)> UrlChanges { get; } = [];
        public List<BotProfileInfo> RoutineRenewals { get; } = [];
        public List<(string Title, string ToastBody, string EmailBody)> Alerts { get; } = [];

        public Task NotifyUrlChangedAsync(string previousUrl, string newUrl, BotProfileInfo? profile, CancellationToken ct = default)
        {
            UrlChanges.Add((previousUrl, newUrl, profile));
            return Task.CompletedTask;
        }

        public Task NotifyRoutineRenewalAsync(BotProfileInfo profile, CancellationToken ct = default)
        {
            RoutineRenewals.Add(profile);
            return Task.CompletedTask;
        }

        public Task NotifyAlertAsync(string title, string toastBody, string emailBody, CancellationToken ct = default)
        {
            Alerts.Add((title, toastBody, emailBody));
            return Task.CompletedTask;
        }

        public Task NotifyTestAsync(string? currentDohUrl, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeDohProbeClient : IDohProbeClient
    {
        public DohProbeResult NextResult { get; set; } = new(true, 200, 0, TimeSpan.FromMilliseconds(20));

        public Task<DohProbeResult> ProbeAsync(string dohUrl, string probeDomain, CancellationToken ct = default) =>
            Task.FromResult(NextResult);
    }
}
