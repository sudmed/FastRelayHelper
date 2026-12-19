using System.Diagnostics;
using System.Text;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Services;
using FastRelayHelper.Notifications;
using FastRelayHelper.Telegram;
using Serilog;

namespace FastRelayHelper.TrayApp;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\FastRelayHelper_SingleInstance";

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        using var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "FastRelayHelper уже запущен и работает в системном трее.",
                "FastRelayHelper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        AppConfig config;
        AppPaths paths;
        try
        {
            (config, paths) = ConfigLoader.Load();
            paths.EnsureDirectories();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Ошибка загрузки конфигурации:\n{ex.Message}",
                "FastRelayHelper — ошибка конфигурации",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        ConfigureLogging(paths);
        RegisterGlobalExceptionHandlers();

        try
        {
            Log.Information("Запуск FastRelayHelper. Папка данных: {DataDirectory}", paths.DataDirectory);

            if (!config.HasTelegramCredentials)
            {
                HandleMissingTelegramSecrets(paths);
                return;
            }

            var clock = new SystemClock();
            var stateStore = new JsonStateStore(
                paths.StateFilePath,
                static (msg, ex) => Log.Warning(ex, "{Message}", msg));

            var circuitBreaker = new RenewalCircuitBreaker(clock, config.Renewal.MaxAttemptsPerHour);
            var telegramClient = new WTelegramRelayClient(config, paths.TelegramSessionPath);
            var quietHoursEvaluator = new QuietHoursEvaluator(clock);
            var toastService = new WindowsToastService(config, quietHoursEvaluator);
            var emailService = new SmtpEmailService(config);
            var notificationDispatcher = new CompositeNotificationDispatcher(config, toastService, emailService);
            var dohProbeClient = new DohHttpProbeClient(timeoutSeconds: config.DohHealthcheck.TimeoutSeconds);

            var orchestrator = new RelayOrchestrator(
                config,
                stateStore,
                telegramClient,
                notificationDispatcher,
                dohProbeClient,
                circuitBreaker,
                clock,
                ForwardOrchestratorLog);

            using var context = new TrayApplicationContext(
                paths,
                orchestrator,
                telegramClient,
                toastService,
                notificationDispatcher,
                dohProbeClient,
                stateStore);

            Application.Run(context);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Необработанная критическая ошибка верхнего уровня.");
            MessageBox.Show(
                $"Критическая ошибка приложения:\n{ex.Message}\n\nПодробности записаны в журнал логов.",
                "FastRelayHelper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            Log.Information("FastRelayHelper завершил работу.");
            Log.CloseAndFlush();
        }
    }

    private static void ConfigureLogging(AppPaths paths)
    {
        var logFilePattern = Path.Combine(paths.LogsDirectory, "fastrelay-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                path: logFilePattern,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private static void RegisterGlobalExceptionHandlers()
    {
        Application.ThreadException += static (_, args) =>
        {
            Log.Error(args.Exception, "Необработанное исключение в UI-потоке WinForms.");
        };

        AppDomain.CurrentDomain.UnhandledException += static (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                Log.Fatal(ex, "Необработанное исключение домена приложения (IsTerminating={IsTerminating}).", args.IsTerminating);
            }
        };

        TaskScheduler.UnobservedTaskException += static (_, args) =>
        {
            Log.Error(args.Exception, "Ненаблюдаемое исключение фоновой задачи TaskScheduler.");
            args.SetObserved();
        };
    }

    private static void ForwardOrchestratorLog(RelayLogLevel level, string message, Exception? exception)
    {
        switch (level)
        {
            case RelayLogLevel.Info:
                Log.Information("{Message}", message);
                break;

            case RelayLogLevel.Warning:
                if (exception is not null)
                {
                    Log.Warning(exception, "{Message}", message);
                }
                else
                {
                    Log.Warning("{Message}", message);
                }
                break;

            case RelayLogLevel.Error:
                if (exception is not null)
                {
                    Log.Error(exception, "{Message}", message);
                }
                else
                {
                    Log.Error("{Message}", message);
                }
                break;
        }
    }

    private static void HandleMissingTelegramSecrets(AppPaths paths)
    {
        Log.Warning("Остановка запуска: не заполнены Telegram.ApiId и Telegram.ApiHash (ожидаемый путь: {SecretsPath}).", paths.SecretsPath);

        var secretsExists = File.Exists(paths.SecretsPath);
        var promptMessage = secretsExists
            ? $"В файле секретов не заполнены действительные значения Telegram.ApiId и Telegram.ApiHash:\n{paths.SecretsPath}\n\n" +
              "Получите ApiId и ApiHash на https://my.telegram.org (раздел API development tools), сохраните файл и запустите FastRelayHelper снова.\n\n" +
              "Открыть папку с secrets.json сейчас?"
            : $"Для подключения к Telegram необходимо указать ApiId и ApiHash в файле:\n{paths.SecretsPath}\n\n" +
              "Получите их на https://my.telegram.org (раздел API development tools).\n\n" +
              "Создать шаблон secrets.json из secrets.example.json и открыть папку сейчас?";

        var answer = MessageBox.Show(
            promptMessage,
            "FastRelayHelper — настройка Telegram API",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Information);

        if (answer != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var targetFolder = Path.GetDirectoryName(paths.SecretsPath) ?? paths.DataDirectory;
            Directory.CreateDirectory(targetFolder);

            if (!secretsExists)
            {
                if (File.Exists(paths.SecretsExamplePath))
                {
                    File.Copy(paths.SecretsExamplePath, paths.SecretsPath, overwrite: false);
                }
                else
                {
                    File.WriteAllText(
                        paths.SecretsPath,
                        """
                        {
                          "Telegram": {
                            "ApiId": 0,
                            "ApiHash": "YOUR_TELEGRAM_API_HASH",
                            "PhoneNumber": "+79000000000"
                          }
                        }
                        """,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{targetFolder}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось подготовить шаблон secrets.json или открыть проводник.");
            MessageBox.Show(
                $"Не удалось создать secrets.json:\n{ex.Message}",
                "FastRelayHelper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }
}
