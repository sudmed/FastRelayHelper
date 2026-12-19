using System.Text;

namespace FastRelayHelper.Core.Models;

public sealed record BotInlineButton(
    string Text,
    byte[]? CallbackData,
    string? Url = null)
{
    public bool IsCallback => CallbackData is { Length: > 0 };
}

public sealed record BotIncomingMessage(
    int Id,
    DateTimeOffset Timestamp,
    string Text,
    IReadOnlyList<BotInlineButton> Buttons,
    bool IsEdited = false)
{
    public string FormatDiagnosticDump()
    {
        var sb = new StringBuilder();
        sb.Append("MessageId=").Append(Id)
          .Append(", Edited=").Append(IsEdited)
          .AppendLine()
          .AppendLine("Text:")
          .AppendLine(string.IsNullOrWhiteSpace(Text) ? "<пусто>" : Text);

        if (Buttons.Count > 0)
        {
            sb.AppendLine("Buttons:");
            foreach (var btn in Buttons)
            {
                var kind = btn.IsCallback ? "callback" : (btn.Url is not null ? "url" : "other");
                sb.Append("  - [").Append(btn.Text).Append("] (").Append(kind).AppendLine(")");
            }
        }
        else
        {
            sb.AppendLine("Buttons: <нет>");
        }

        return sb.ToString().TrimEnd();
    }
}

public sealed record BotProfileInfo(
    string Server,
    DateTimeOffset ExpiresAt,
    string DohUrl,
    string? DotHost = null,
    string? Key = null,
    string? PlanStatus = null);

public sealed record ServerNodeStatus(
    string Indicator,
    string Name,
    string StateText)
{
    public bool IsHealthy => Indicator == "🟢";
}

public sealed record ServerStatusInfo(
    IReadOnlyList<ServerNodeStatus> Nodes,
    string? UpdatedAtText,
    string RawText)
{
    public bool AllHealthy => Nodes.Count > 0 && Nodes.All(n => n.IsHealthy);

    public string FormatSummary()
    {
        if (Nodes.Count == 0)
        {
            return RawText;
        }

        var lines = Nodes.Select(n => $"{n.Indicator} {n.Name}: {n.StateText}").ToList();
        if (!string.IsNullOrWhiteSpace(UpdatedAtText))
        {
            lines.Add($"Обновлено: {UpdatedAtText}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
