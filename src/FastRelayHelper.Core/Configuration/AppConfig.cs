using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Configuration;

public sealed class AppConfig
{
    public bool PortableMode { get; set; }
    public TelegramConfig Telegram { get; set; } = new();
    public ProxyConfig Proxy { get; set; } = new();
    public RenewalConfig Renewal { get; set; } = new();
    public DohHealthcheckConfig DohHealthcheck { get; set; } = new();
    public NotificationsConfig Notifications { get; set; } = new();
    public BotPatternsConfig Patterns { get; set; } = new();

    public bool HasTelegramCredentials =>
        Telegram.ApiId > 0 &&
        !string.IsNullOrWhiteSpace(Telegram.ApiHash) &&
        !Telegram.ApiHash.Contains("YOUR_", StringComparison.OrdinalIgnoreCase);
}

public sealed class TelegramConfig
{
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = string.Empty;
    public string? PhoneNumber { get; set; }
    public string BotUsername { get; set; } = "ntgw_smartdns_bot";
    public int MinButtonDelayMs { get; set; } = 2000;
    public int MaxButtonDelayMs { get; set; } = 5000;

    public string NormalizedBotUsername => BotUsername.Trim().TrimStart('@');
}

public sealed class ProxyConfig
{
    public ProxyType Type { get; set; } = ProxyType.None;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 1080;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int ConnectTimeoutSeconds { get; set; } = 15;

    public bool IsEnabled => Type != ProxyType.None && !string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535;
}

public sealed class RenewalConfig
{
    public double ProactiveThresholdHours { get; set; } = 7.5;
    public double WarningThresholdHours { get; set; } = 8.0;
    public int CheckIntervalMinutes { get; set; } = 15;
    public int PostVerifyMinDelayMs { get; set; } = 3000;
    public int PostVerifyMaxDelayMs { get; set; } = 5000;
    public int ResumeDelaySeconds { get; set; } = 8;
    public int AnnouncementRecheckDelaySeconds { get; set; } = 90;
    public int MaxAttemptsPerHour { get; set; } = 3;
}

public sealed class DohHealthcheckConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 30;
    public int FailureThreshold { get; set; } = 3;
    public string ProbeDomain { get; set; } = "check.ntgw-relay.site";
    public int TimeoutSeconds { get; set; } = 10;
}

public sealed class NotificationsConfig
{
    public bool ToastEnabled { get; set; } = true;
    public bool NotifyOnRoutineRenewal { get; set; }
    public string? CustomSoundPath { get; set; }
    public QuietHoursConfig QuietHours { get; set; } = new();
    public SmtpConfig Smtp { get; set; } = new();
}

public sealed class QuietHoursConfig
{
    public bool Enabled { get; set; } = true;
    public string Start { get; set; } = "23:00";
    public string End { get; set; } = "08:00";
}

public sealed class SmtpConfig
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
    public string ToAddress { get; set; } = string.Empty;
    public bool SendOnRoutineRenewal { get; set; } = true;

    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(Host) &&
        Port is > 0 and <= 65535 &&
        !string.IsNullOrWhiteSpace(FromAddress) &&
        !string.IsNullOrWhiteSpace(ToAddress);
}

public sealed class BotPatternsConfig
{
    public string MainMenuTextRegex { get; set; } = "(Главное меню|Выберите действие|Добро пожаловать)";
    public string ProfileButtonRegex { get; set; } = "Мой статус и ссылки";
    public string ServerStatusButtonRegex { get; set; } = "Статус серверов";
    public string RenewButtonRegex { get; set; } = "продлить";
    public string BackButtonRegex { get; set; } = "Назад";
    public string RefreshButtonRegex { get; set; } = "Обновить";

    public string ProfileHeaderRegex { get; set; } = "Мой профиль";
    public string StatusLineRegex { get; set; } = @"Статус:\s*(?<value>.+)";
    public string ServerLineRegex { get; set; } = @"Сервер:\s*(?<value>\S+)";
    public string KeyLineRegex { get; set; } = @"Ключ:\s*(?<value>\S+)";
    public string ExpiresAtLineRegex { get; set; } = @"Активен до:\s*(?<date>\d{1,2}\.\d{2}\.\d{4}\s+\d{1,2}:\d{2})";
    public string DohUrlRegex { get; set; } = @"DoH:\s*(?<url>https://\S+)";
    public string DotHostRegex { get; set; } = @"DoT:\s*(?<host>[a-zA-Z0-9._-]+)";

    public string RenewalPromptTextRegex { get; set; } = @"(осталось менее\s*\d+\s*час|Нажмите кнопку ниже,\s*чтобы продлить)";
    public string RenewalConfirmationTextRegex { get; set; } = @"(доступ(?:\s+успешно)?\s+продл[её]н|успешно продлили|продление выполнено)";

    public string ServerStatusHeaderRegex { get; set; } = @"Статус серверов\s*:";
    public string ServerNodeLineRegex { get; set; } = @"^(?<icon>🟢|🟡|🔴|⚪)\s*(?<name>[^:]+):\s*(?<state>.+)$";
    public string ServerUpdatedLineRegex { get; set; } = @"Обновлено:\s*(?<time>\d{1,2}:\d{2})";

    public string ServiceAnnouncementHeaderRegex { get; set; } = @"Уведомление\s+Smart\s*DNS";
    public string ServiceAnnouncementKeywordsRegex { get; set; } = "(проблем|отключаю|блокировк|ТСПУ|сбой|переезд|недоступен|новый адрес)";
}
