using System.Media;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Services;
using Microsoft.Toolkit.Uwp.Notifications;
using Serilog;

namespace FastRelayHelper.Notifications;

public sealed class WindowsToastService : IDisposable
{
    public const string ActionKey = "action";
    public const string CopyDohAction = "copy_doh";
    public const string UrlKey = "url";

    private const int MaxTitleLength = 120;
    private const int MaxBodyLength = 320;

    private readonly AppConfig _config;
    private readonly QuietHoursEvaluator _quietHoursEvaluator;
    private bool _activationSubscribed;
    private bool _disposed;

    public WindowsToastService(AppConfig config, QuietHoursEvaluator quietHoursEvaluator)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _quietHoursEvaluator = quietHoursEvaluator ?? throw new ArgumentNullException(nameof(quietHoursEvaluator));

        SubscribeActivation();
    }

    public event Action<string>? CopyDohUrlRequested;

    public void ShowToast(string title, string body, string? copyableDohUrl = null)
    {
        if (_disposed || !_config.Notifications.ToastEnabled)
        {
            return;
        }

        var safeTitle = Truncate(title, MaxTitleLength);
        var safeBody = Truncate(body, MaxBodyLength);
        var isQuiet = _quietHoursEvaluator.IsQuietNow(_config.Notifications.QuietHours);
        var customWavPath = ResolveValidCustomSoundPath(_config.Notifications.CustomSoundPath);

        try
        {
            var builder = new ToastContentBuilder()
                .AddText(safeTitle)
                .AddText(safeBody);

            if (!string.IsNullOrWhiteSpace(copyableDohUrl))
            {
                builder.AddButton(new ToastButton()
                    .SetContent("Скопировать ссылку")
                    .AddArgument(ActionKey, CopyDohAction)
                    .AddArgument(UrlKey, copyableDohUrl.Trim()));
            }

            if (isQuiet || customWavPath is not null)
            {
                builder.AddAudio(new ToastAudio { Silent = true });
            }

            builder.Show();

            if (!isQuiet && customWavPath is not null)
            {
                _ = Task.Run(() => PlayCustomWav(customWavPath));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось показать Windows Toast уведомление '{Title}'.", safeTitle);
        }
    }

    public static bool TryExtractCopyDohUrl(string? rawArguments, out string? dohUrl)
    {
        dohUrl = null;
        if (string.IsNullOrWhiteSpace(rawArguments))
        {
            return false;
        }

        try
        {
            var parsed = ToastArguments.Parse(rawArguments);
            if (parsed.TryGetValue(ActionKey, out var action) &&
                string.Equals(action, CopyDohAction, StringComparison.OrdinalIgnoreCase) &&
                parsed.TryGetValue(UrlKey, out var url) &&
                !string.IsNullOrWhiteSpace(url))
            {
                dohUrl = url.Trim();
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось разобрать аргументы активации Toast.");
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_activationSubscribed)
        {
            try
            {
                ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ошибка отписки от ToastNotificationManagerCompat.OnActivated.");
            }

            _activationSubscribed = false;
        }
    }

    private void SubscribeActivation()
    {
        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
            _activationSubscribed = true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось подписаться на интерактивную активацию Windows Toast.");
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        if (!TryExtractCopyDohUrl(e.Argument, out var dohUrl) || string.IsNullOrWhiteSpace(dohUrl))
        {
            return;
        }

        try
        {
            CopyDohUrlRequested?.Invoke(dohUrl);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка при обработке нажатия кнопки копирования DoH-ссылки из Toast.");
        }
    }

    private static string? ResolveValidCustomSoundPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return null;
        }

        var candidate = configuredPath.Trim();
        if (!Path.IsPathRooted(candidate))
        {
            candidate = Path.Combine(AppContext.BaseDirectory, candidate);
        }

        if (!File.Exists(candidate))
        {
            Log.Warning("Указанный пользовательский звуковой файл не найден: {SoundPath}.", candidate);
            return null;
        }

        return candidate;
    }

    private static void PlayCustomWav(string wavPath)
    {
        try
        {
            using var player = new SoundPlayer(wavPath);
            player.PlaySync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось воспроизвести звуковой файл {SoundPath}.", wavPath);
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength
            ? trimmed
            : string.Concat(trimmed.AsSpan(0, maxLength - 1), "…");
    }
}
