using FastRelayHelper.Core.Configuration;
using MailKit.Security;
using MimeKit;
using Serilog;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace FastRelayHelper.Notifications;

public sealed class SmtpEmailService
{
    private const int SmtpTimeoutMs = 15_000;

    private readonly AppConfig _config;

    public SmtpEmailService(AppConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public async Task<bool> TrySendEmailAsync(
        string subject,
        string plainTextBody,
        CancellationToken ct = default)
    {
        var smtp = _config.Notifications.Smtp;
        if (!smtp.Enabled)
        {
            return false;
        }

        if (!smtp.IsConfigured)
        {
            Log.Warning("Отправка Email пропущена: секция Notifications.Smtp заполнена не полностью.");
            return false;
        }

        try
        {
            var message = BuildMimeMessage(smtp, subject, plainTextBody);
            var socketOptions = ResolveSocketOptions(smtp);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(SmtpTimeoutMs);
            var token = timeoutCts.Token;

            using var client = new SmtpClient
            {
                Timeout = SmtpTimeoutMs
            };

            try
            {
                await client.ConnectAsync(smtp.Host.Trim(), smtp.Port, socketOptions, token).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(smtp.Username))
                {
                    await client.AuthenticateAsync(
                        smtp.Username.Trim(),
                        smtp.Password ?? string.Empty,
                        token).ConfigureAwait(false);
                }

                await client.SendAsync(message, token).ConfigureAwait(false);
                Log.Information("Email-уведомление '{Subject}' успешно отправлено через {Host}:{Port}.", subject, smtp.Host, smtp.Port);
                return true;
            }
            finally
            {
                if (client.IsConnected)
                {
                    try
                    {
                        await client.DisconnectAsync(quit: true, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Игнорируем ошибку закрытия SMTP-сессии
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(
                ex,
                "Сбой отправки Email '{Subject}' через SMTP-сервер {Host}:{Port}. Работа приложения продолжается.",
                subject,
                smtp.Host,
                smtp.Port);
            return false;
        }
    }

    private static MimeMessage BuildMimeMessage(SmtpConfig smtp, string subject, string body)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.FromAddress.Trim()));

        var recipients = smtp.ToAddress.Split(
            [',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var recipient in recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = subject;
        message.Body = new TextPart("plain")
        {
            Text = body ?? string.Empty
        };

        return message;
    }

    private static SecureSocketOptions ResolveSocketOptions(SmtpConfig smtp)
    {
        if (!smtp.UseSsl)
        {
            return SecureSocketOptions.None;
        }

        return smtp.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;
    }
}
