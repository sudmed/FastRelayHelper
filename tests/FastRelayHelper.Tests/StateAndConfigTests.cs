using System.Text;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Services;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class StateAndConfigTests
{
    [Fact]
    public void DohUrlChangeDetector_DistinguishesInitialSyncFromActualChange()
    {
        var detector = new DohUrlChangeDetector();
        var state = new RelayState();

        var first = detector.EvaluateAndApply(state, "https://s2.ntgw-relay.site/dns-query/u123456");
        Assert.Equal(UrlChangeKind.InitialSync, first.Kind);
        Assert.False(first.IsChanged);
        Assert.True(first.IsInitialSync);
        Assert.False(state.UrlChangeUnacknowledged);
        Assert.Null(state.PreviousDohUrl);

        var secondSame = detector.EvaluateAndApply(state, "https://s2.ntgw-relay.site/dns-query/u123456");
        Assert.Equal(UrlChangeKind.None, secondSame.Kind);
        Assert.False(state.UrlChangeUnacknowledged);

        var changed = detector.EvaluateAndApply(state, "https://s3.ntgw-relay.site/dns-query/u123456");
        Assert.Equal(UrlChangeKind.Changed, changed.Kind);
        Assert.True(changed.IsChanged);
        Assert.Equal("https://s2.ntgw-relay.site/dns-query/u123456", changed.PreviousUrl);
        Assert.Equal("https://s3.ntgw-relay.site/dns-query/u123456", changed.CurrentUrl);
        Assert.Equal("https://s2.ntgw-relay.site/dns-query/u123456", state.PreviousDohUrl);
        Assert.Equal("https://s3.ntgw-relay.site/dns-query/u123456", state.CurrentDohUrl);
        Assert.True(state.UrlChangeUnacknowledged);
    }

    [Fact]
    public void AlertDeduplicator_FiltersByMessageWatermarkAndNormalizedSha256()
    {
        var deduplicator = new AlertDeduplicator();
        var state = new RelayState();

        Assert.True(deduplicator.ShouldAlertAndRecord(state, 100, "📢 Уведомление Smart DNS: сбой узла"));
        Assert.Equal(100, state.LastProcessedMessageId);

        Assert.False(deduplicator.ShouldAlertAndRecord(state, 99, "Другое старое сообщение"));
        Assert.False(deduplicator.ShouldAlertAndRecord(state, 101, "  📢 уведомление   SMART dns:\nсбой узла "));

        Assert.True(deduplicator.ShouldAlertAndRecord(state, 100, "📢 Уведомление Smart DNS: узел восстановлен", isEdited: true));
    }

    [Fact]
    public void ConfigLoader_DeepMergesAppSettingsAndSecrets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "FastRelayTests_" + Guid.NewGuid().ToString("N"));
        var baseDir = Path.Combine(tempRoot, "app");
        var localAppData = Path.Combine(tempRoot, "localappdata");
        var dataDir = Path.Combine(localAppData, AppPaths.AppFolderName);

        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            File.WriteAllText(
                Path.Combine(baseDir, "appsettings.json"),
                """
                {
                  "PortableMode": false,
                  "Telegram": {
                    "BotUsername": "ntgw_smartdns_bot",
                    "MinButtonDelayMs": 2200
                  },
                  "Notifications": {
                    "Smtp": {
                      "Port": 587,
                      "SendOnRoutineRenewal": true
                    }
                  }
                }
                """,
                Encoding.UTF8);

            File.WriteAllText(
                Path.Combine(dataDir, "secrets.json"),
                """
                {
                  "Telegram": {
                    "ApiId": 1234567,
                    "ApiHash": "0123456789abcdef0123456789abcdef"
                  },
                  "Notifications": {
                    "Smtp": {
                      "Enabled": true,
                      "Host": "smtp.yandex.ru",
                      "FromAddress": "bot@yandex.ru",
                      "ToAddress": "me@yandex.ru"
                    }
                  }
                }
                """,
                Encoding.UTF8);

            var (config, paths) = ConfigLoader.Load(baseDir, localAppData);

            Assert.True(config.HasTelegramCredentials);
            Assert.Equal(1234567, config.Telegram.ApiId);
            Assert.Equal("ntgw_smartdns_bot", config.Telegram.BotUsername);
            Assert.Equal(2200, config.Telegram.MinButtonDelayMs);
            Assert.True(config.Notifications.Smtp.IsConfigured);
            Assert.Equal(587, config.Notifications.Smtp.Port);
            Assert.True(config.Notifications.Smtp.SendOnRoutineRenewal);
            Assert.Equal(dataDir, paths.DataDirectory);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task JsonStateStore_RecoversFromCorruptedJsonAndPersistsAtomically()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "FastRelayStateTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var statePath = Path.Combine(tempDir, "state.json");

        try
        {
            await File.WriteAllTextAsync(statePath, "{ broken json !!!");

            var warningTriggered = false;
            using var store = new JsonStateStore(statePath, (_, _) => warningTriggered = true);

            var recovered = await store.LoadAsync();
            Assert.True(warningTriggered);
            Assert.Null(recovered.CurrentDohUrl);
            Assert.True(File.Exists(statePath + ".corrupt"));

            await store.UpdateAsync(s =>
            {
                s.CurrentDohUrl = "https://s2.ntgw-relay.site/dns-query/u999";
                s.Server = "s2";
            });

            var reloaded = await store.LoadAsync();
            Assert.Equal("https://s2.ntgw-relay.site/dns-query/u999", reloaded.CurrentDohUrl);
            Assert.Equal("s2", reloaded.Server);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
