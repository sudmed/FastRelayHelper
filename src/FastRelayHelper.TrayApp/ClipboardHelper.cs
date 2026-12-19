using System.Runtime.InteropServices;
using Serilog;

namespace FastRelayHelper.TrayApp;

public static class ClipboardHelper
{
    private const int MaxAttempts = 5;
    private const int RetryDelayMs = 40;

    public static bool TrySetText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                Clipboard.SetText(text.Trim(), TextDataFormat.UnicodeText);
                return true;
            }
            catch (ExternalException ex)
            {
                if (attempt == MaxAttempts)
                {
                    Log.Warning(
                        ex,
                        "Не удалось записать ссылку в буфер обмена после {MaxAttempts} попыток.",
                        MaxAttempts);
                    return false;
                }

                Thread.Sleep(RetryDelayMs);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Непредвиденная ошибка при копировании в буфер обмена.");
                return false;
            }
        }

        return false;
    }
}
