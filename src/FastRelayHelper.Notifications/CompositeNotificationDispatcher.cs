using System.Text;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Services;
using Serilog;

namespace FastRelayHelper.Notifications;

public sealed class CompositeNotificationDispatcher : INotificationDispatcher, IDisposable
{
    private readonly AppConfig _config;
    private readonly WindowsToastService _toastService;
    private readonly SmtpEmailService _emailService;

    public CompositeNotificationDispatcher(
        AppConfig config,
        WindowsToastService toastService,
        SmtpEmailService emailService)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _toastService = toastService ?? throw new ArgumentNullException(nameof(toastService));
        _emailService = emailService ?? throw new ArgumentNullException(nameof(emailService));
    }

    public async Task NotifyUrlChangedAsync(
        string previousUrl,
        string newUrl,
        BotProfileInfo? profile,
        CancellationToken ct = default)
    {
        var toastTitle = "Сменилась DoH-ссылка Fast Relay";
        var toastBody = $"Новая ссылка: {newUrl}\nСкопируйте и обновите вручную в Firefox / LibreWolf.";

        _toastService.ShowToast(toastTitle, toastBody, copyableDohUrl: newUrl);

        var sb = new StringBuilder();
        sb.AppendLine("Обнаружена смена персональной DoH-ссылки в боте @ntgw_smartdns_bot.");
        sb.AppendLine();
        sb.Append("Старая DoH-ссылка: ").AppendLine(previousUrl);
        sb.Append("Новая DoH-ссылка:  ").AppendLine(newUrl);
        sb.Append("DoT-хост:          ").AppendLine(profile?.DotHost ?? "н/д");
        sb.Append("Сервер:            ").AppendLine(profile?.Server ?? "н/д");

        if (profile is not null)
        {
            sb.Append("Активен до:        ").AppendLine(MoscowTime.FormatFull(profile.ExpiresAt));
        }

        sb.AppendLine();
        sb.AppendLine("Напоминание: FastRelayHelper не меняет системные настройки и профили браузеров.");
        sb.AppendLine("Пожалуйста, обновите URL провайдера DNS over HTTPS вручную в настройках Firefox и LibreWolf.");

        await _emailService.TrySendEmailAsync(
            "[FastRelay] СМЕНА DoH-ССЫЛКИ",
            sb.ToString(),
            ct).ConfigureAwait(false);
    }

    public async Task NotifyRoutineRenewalAsync(
        BotProfileInfo profile,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var formattedExpiry = MoscowTime.FormatFull(profile.ExpiresAt);

        if (_config.Notifications.NotifyOnRoutineRenewal)
        {
            _toastService.ShowToast(
                "Доступ Fast Relay продлён",
                $"Активен до: {formattedExpiry} (сервер: {profile.Server})",
                copyableDohUrl: profile.DohUrl);
        }

        if (_config.Notifications.Smtp.SendOnRoutineRenewal)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Бесплатный доступ Smart DNS успешно продлён.");
            sb.AppendLine();
            sb.Append("Активен до: ").AppendLine(formattedExpiry);
            sb.Append("Сервер:     ").AppendLine(profile.Server);
            sb.Append("DoH-ссылка: ").AppendLine(profile.DohUrl);

            if (!string.IsNullOrWhiteSpace(profile.DotHost))
            {
                sb.Append("DoT-хост:   ").AppendLine(profile.DotHost);
            }

            await _emailService.TrySendEmailAsync(
                "[FastRelay] Доступ успешно продлён",
                sb.ToString(),
                ct).ConfigureAwait(false);
        }
    }

    public async Task NotifyAlertAsync(
        string title,
        string toastBody,
        string emailBody,
        CancellationToken ct = default)
    {
        _toastService.ShowToast(title, toastBody);

        var subject = title.StartsWith("[FastRelay]", StringComparison.OrdinalIgnoreCase)
            ? title
            : $"[FastRelay] {title}";

        await _emailService.TrySendEmailAsync(subject, emailBody, ct).ConfigureAwait(false);
    }

    public async Task NotifyTestAsync(
        string? currentDohUrl,
        CancellationToken ct = default)
    {
        var hasUrl = !string.IsNullOrWhiteSpace(currentDohUrl);
        var toastBody = hasUrl
            ? $"Проверка Toast прошла успешно.\nТекущий DoH: {currentDohUrl}"
            : "Проверка Toast прошла успешно. DoH-ссылка ещё не синхронизирована.";

        _toastService.ShowToast(
            "FastRelayHelper — тест уведомлений",
            toastBody,
            copyableDohUrl: hasUrl ? currentDohUrl : null);

        if (!_config.Notifications.Smtp.Enabled)
        {
            Log.Information("Тестовый Toast отправлен. Отправка Email отключена в конфигурации (Notifications.Smtp.Enabled = false).");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Это тестовое уведомление от приложения FastRelayHelper.");
        sb.Append("Время проверки: ").AppendLine(MoscowTime.FormatFull(DateTimeOffset.UtcNow));
        sb.Append("Текущий DoH:    ").AppendLine(hasUrl ? currentDohUrl : "не получен");

        await _emailService.TrySendEmailAsync(
            "[FastRelay] Тест уведомлений",
            sb.ToString(),
            ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _toastService.Dispose();
    }
}
