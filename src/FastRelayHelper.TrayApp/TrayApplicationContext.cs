using System.Diagnostics;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Services;
using FastRelayHelper.Notifications;
using Microsoft.Win32;
using Serilog;

namespace FastRelayHelper.TrayApp;

public sealed class TrayApplicationContext : ApplicationContext
{
    private const int MaxNotifyIconTooltipLength = 63;

    private readonly AppPaths _paths;
    private readonly RelayOrchestrator _orchestrator;
    private readonly ITelegramRelayClient _telegramClient;
    private readonly WindowsToastService _toastService;
    private readonly CompositeNotificationDispatcher _notificationDispatcher;
    private readonly DohHttpProbeClient _dohProbeClient;
    private readonly JsonStateStore _stateStore;

    private readonly Control _marshalControl;
    private readonly TrayIconSet _iconSet;
    private readonly ContextMenuStrip _contextMenu;
    private readonly NotifyIcon _notifyIcon;
    private readonly CancellationTokenSource _shutdownCts = new();

    private readonly ToolStripMenuItem _statusHeaderItem;
    private readonly ToolStripMenuItem _copyDohItem;
    private readonly ToolStripMenuItem _checkRenewNowItem;
    private readonly ToolStripMenuItem _checkServersItem;
    private readonly ToolStripMenuItem _testNotificationsItem;
    private readonly ToolStripMenuItem _openFolderItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _pauseResumeItem;
    private readonly ToolStripMenuItem _exitItem;

    private bool _isShuttingDown;

    public TrayApplicationContext(
        AppPaths paths,
        RelayOrchestrator orchestrator,
        ITelegramRelayClient telegramClient,
        WindowsToastService toastService,
        CompositeNotificationDispatcher notificationDispatcher,
        DohHttpProbeClient dohProbeClient,
        JsonStateStore stateStore)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _telegramClient = telegramClient ?? throw new ArgumentNullException(nameof(telegramClient));
        _toastService = toastService ?? throw new ArgumentNullException(nameof(toastService));
        _notificationDispatcher = notificationDispatcher ?? throw new ArgumentNullException(nameof(notificationDispatcher));
        _dohProbeClient = dohProbeClient ?? throw new ArgumentNullException(nameof(dohProbeClient));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));

        _marshalControl = new Control();
        _marshalControl.CreateControl();
        _ = _marshalControl.Handle;

        _iconSet = new TrayIconSet();

        _statusHeaderItem = new ToolStripMenuItem("Активен до: --.-- --:-- | Сервер: --")
        {
            Enabled = false
        };

        _copyDohItem = new ToolStripMenuItem("Скопировать DoH-ссылку", null, OnCopyDohClicked)
        {
            Enabled = false
        };

        _checkRenewNowItem = new ToolStripMenuItem("Проверить статус / продлить сейчас", null, OnCheckAndRenewClicked);
        _checkServersItem = new ToolStripMenuItem("Проверить статус серверов", null, OnCheckServersClicked);
        _testNotificationsItem = new ToolStripMenuItem("Тест уведомлений (Toast + Email)", null, OnTestNotificationsClicked);
        _openFolderItem = new ToolStripMenuItem("Открыть папку логов и конфига", null, OnOpenDataFolderClicked);

        _autoStartItem = new ToolStripMenuItem("Автозапуск с Windows", null, OnToggleAutoStartClicked)
        {
            Checked = AutoStartRegistryHelper.IsEnabled()
        };

        _pauseResumeItem = new ToolStripMenuItem("Пауза / Возобновить", null, OnTogglePauseClicked);
        _exitItem = new ToolStripMenuItem("Выход", null, OnExitClicked);

        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.AddRange(
        [
            _statusHeaderItem,
            new ToolStripSeparator(),
            _copyDohItem,
            _checkRenewNowItem,
            _checkServersItem,
            _testNotificationsItem,
            new ToolStripSeparator(),
            _openFolderItem,
            _autoStartItem,
            _pauseResumeItem,
            new ToolStripSeparator(),
            _exitItem
        ]);

        _contextMenu.Opening += (_, _) =>
        {
            _autoStartItem.Checked = AutoStartRegistryHelper.IsEnabled();
        };

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconSet.GetIcon(TrayHealthState.Active),
            Text = FormatSafeTooltip(_orchestrator.CurrentStatus),
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += OnCopyDohClicked;

        _orchestrator.StatusChanged += OnOrchestratorStatusChanged;
        _toastService.CopyDohUrlRequested += OnToastCopyDohUrlRequested;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        ApplyStatusSnapshotToUi(_orchestrator.CurrentStatus);

        _ = StartOrchestratorBackgroundAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isShuttingDown)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _toastService.CopyDohUrlRequested -= OnToastCopyDohUrlRequested;
            _orchestrator.StatusChanged -= OnOrchestratorStatusChanged;

            _notifyIcon.Visible = false;
            _notifyIcon.Icon = null;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
            _iconSet.Dispose();
            _marshalControl.Dispose();
            _shutdownCts.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task StartOrchestratorBackgroundAsync()
    {
        try
        {
            await _orchestrator.StartAsync(PromptTelegramAuthOnUiThreadAsync, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // Остановка приложения
        }
        catch (OperationCanceledException)
        {
            Log.Warning("Вход в Telegram отменён пользователем. Завершение приложения.");
            MarshalToUiThread(InitiateShutdown);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Критическая ошибка при запуске оркестратора.");
        }
    }

    private Task<string?> PromptTelegramAuthOnUiThreadAsync(string requestedStep, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var registration = ct.Register(() => tcs.TrySetCanceled(ct));

        MarshalToUiThread(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                using var authForm = new TelegramAuthForm(requestedStep);
                var result = authForm.ShowDialog();
                tcs.TrySetResult(result == DialogResult.OK ? authForm.EnteredValue : null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                registration.Dispose();
            }
        });

        return tcs.Task;
    }

    private void OnOrchestratorStatusChanged(OrchestratorStatusSnapshot snapshot)
    {
        MarshalToUiThread(() => ApplyStatusSnapshotToUi(snapshot));
    }

    private void ApplyStatusSnapshotToUi(OrchestratorStatusSnapshot snapshot)
    {
        if (_isShuttingDown)
        {
            return;
        }

        _notifyIcon.Icon = _iconSet.GetIcon(snapshot.HealthState);
        _notifyIcon.Text = FormatSafeTooltip(snapshot);

        var expiryStr = snapshot.ExpiresAt.HasValue
            ? MoscowTime.FormatShort(snapshot.ExpiresAt.Value)
            : "--.-- --:--";
        var serverStr = string.IsNullOrWhiteSpace(snapshot.Server) ? "--" : snapshot.Server;

        _statusHeaderItem.Text = $"Активен до: {expiryStr} | Сервер: {serverStr}";
        _copyDohItem.Enabled = !string.IsNullOrWhiteSpace(snapshot.CurrentDohUrl);
        _pauseResumeItem.Checked = snapshot.IsPaused;
    }

    private static string FormatSafeTooltip(OrchestratorStatusSnapshot snapshot)
    {
        var stateLabel = snapshot.HealthState switch
        {
            TrayHealthState.Active => "Активен",
            TrayHealthState.Warning => snapshot.UrlChangeUnacknowledged ? "Новый URL" : "Истекает",
            TrayHealthState.Error => "Ошибка",
            TrayHealthState.Paused => "Пауза",
            _ => "Статус"
        };

        var serverLabel = string.IsNullOrWhiteSpace(snapshot.Server) ? "--" : snapshot.Server.Trim();
        var expiryLabel = snapshot.ExpiresAt.HasValue
            ? $"{MoscowTime.FormatShort(snapshot.ExpiresAt.Value)} МСК"
            : "--";

        var raw = $"FastRelay: {stateLabel} | {serverLabel} | До: {expiryLabel}";
        return raw.Length <= MaxNotifyIconTooltipLength
            ? raw
            : string.Concat(raw.AsSpan(0, MaxNotifyIconTooltipLength - 1), "…");
    }

    private void OnToastCopyDohUrlRequested(string dohUrl)
    {
        MarshalToUiThread(() =>
        {
            if (ClipboardHelper.TrySetText(dohUrl))
            {
                Log.Information("DoH-ссылка скопирована в буфер обмена через кнопку Windows Toast.");
                RunFireAndForget(() => _orchestrator.AcknowledgeUrlChangeAsync(_shutdownCts.Token), "AcknowledgeUrlChange");
            }
        });
    }

    private void OnCopyDohClicked(object? sender, EventArgs e)
    {
        var url = _orchestrator.CurrentStatus.CurrentDohUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (ClipboardHelper.TrySetText(url))
        {
            Log.Information("DoH-ссылка скопирована в буфер обмена из меню трея.");
            RunFireAndForget(() => _orchestrator.AcknowledgeUrlChangeAsync(_shutdownCts.Token), "AcknowledgeUrlChange");
        }
    }

    private void OnCheckAndRenewClicked(object? sender, EventArgs e)
    {
        RunFireAndForget(
            () => _orchestrator.CheckAndRenewNowAsync(isManualUserAction: true, _shutdownCts.Token),
            "ManualCheckAndRenew");
    }

    private void OnCheckServersClicked(object? sender, EventArgs e)
    {
        RunFireAndForget(
            () => _orchestrator.CheckServerStatusNowAsync(notifyUser: true, _shutdownCts.Token),
            "ManualCheckServers");
    }

    private void OnTestNotificationsClicked(object? sender, EventArgs e)
    {
        RunFireAndForget(
            () => _orchestrator.SendTestNotificationAsync(_shutdownCts.Token),
            "TestNotifications");
    }

    private void OnOpenDataFolderClicked(object? sender, EventArgs e)
    {
        try
        {
            _paths.EnsureDirectories();
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_paths.DataDirectory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось открыть папку данных {DataDirectory}.", _paths.DataDirectory);
        }
    }

    private void OnToggleAutoStartClicked(object? sender, EventArgs e)
    {
        var targetState = !AutoStartRegistryHelper.IsEnabled();
        if (AutoStartRegistryHelper.TrySetEnabled(targetState))
        {
            _autoStartItem.Checked = targetState;
        }
        else
        {
            MessageBox.Show(
                "Не удалось обновить настройку автозапуска в реестре Windows.",
                "FastRelayHelper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void OnTogglePauseClicked(object? sender, EventArgs e)
    {
        RunFireAndForget(
            () => _orchestrator.TogglePauseAsync(_shutdownCts.Token),
            "TogglePause");
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || _isShuttingDown)
        {
            return;
        }

        RunFireAndForget(
            () => _orchestrator.HandleSystemResumeAsync(skipDelay: false, _shutdownCts.Token),
            "SystemResume");
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        InitiateShutdown();
    }

    private void InitiateShutdown()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        Log.Information("Запрошен штатный выход из FastRelayHelper...");

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _toastService.CopyDohUrlRequested -= OnToastCopyDohUrlRequested;
        _orchestrator.StatusChanged -= OnOrchestratorStatusChanged;

        _notifyIcon.Visible = false;
        _shutdownCts.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                await _orchestrator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ошибка при остановке RelayOrchestrator.");
            }

            try
            {
                await _telegramClient.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ошибка при закрытии WTelegramRelayClient.");
            }

            _dohProbeClient.Dispose();
            _notificationDispatcher.Dispose();
            _stateStore.Dispose();

            MarshalToUiThread(() =>
            {
                _notifyIcon.Icon = null;
                _notifyIcon.Dispose();
                _contextMenu.Dispose();
                _iconSet.Dispose();
                _marshalControl.Dispose();
                _shutdownCts.Dispose();
                ExitThread();
            });
        });
    }

    private void MarshalToUiThread(Action action)
    {
        if (_marshalControl.IsDisposed)
        {
            return;
        }

        if (_marshalControl.InvokeRequired)
        {
            try
            {
                _marshalControl.BeginInvoke(action);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
        else
        {
            action();
        }
    }

    private void RunFireAndForget(Func<Task> taskFactory, string operationName)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await taskFactory().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка фоновой операции {OperationName}.", operationName);
            }
        });
    }
}
