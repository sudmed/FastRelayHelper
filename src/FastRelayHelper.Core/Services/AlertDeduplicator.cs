using System.Security.Cryptography;
using System.Text;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Services;

public sealed class AlertDeduplicator
{
    private const int MaxStoredHashes = 50;

    public bool ShouldAlertAndRecord(
        RelayState state,
        int messageId,
        string? text,
        bool isEdited = false)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!isEdited && messageId > 0 && messageId <= state.LastProcessedMessageId)
        {
            return false;
        }

        var hash = ComputeNormalizedHash(text);
        AdvanceWatermark(state, messageId);

        if (state.RecentAlertHashes.Contains(hash, StringComparer.Ordinal))
        {
            return false;
        }

        state.RecentAlertHashes.Add(hash);
        while (state.RecentAlertHashes.Count > MaxStoredHashes)
        {
            state.RecentAlertHashes.RemoveAt(0);
        }

        return true;
    }

    public static void AdvanceWatermark(RelayState state, int messageId)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (messageId > state.LastProcessedMessageId)
        {
            state.LastProcessedMessageId = messageId;
        }
    }

    public static string ComputeNormalizedHash(string text)
    {
        var sb = new StringBuilder(text.Length);
        var prevWhitespace = true;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevWhitespace)
                {
                    sb.Append(' ');
                    prevWhitespace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevWhitespace = false;
            }
        }

        var normalized = sb.ToString().Trim();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hashBytes);
    }
}
