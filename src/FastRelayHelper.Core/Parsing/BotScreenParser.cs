using System.Globalization;
using System.Text.RegularExpressions;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;
using FastRelayHelper.Core.Services;

namespace FastRelayHelper.Core.Parsing;

public sealed class BotScreenParser
{
    private static readonly string[] DateFormats =
    [
        "dd.MM.yyyy HH:mm",
        "d.MM.yyyy H:mm",
        "d.MM.yyyy HH:mm",
        "dd.MM.yyyy H:mm"
    ];

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private readonly BotPatternsConfig _patterns;

    public BotScreenParser(BotPatternsConfig? patterns = null)
    {
        _patterns = patterns ?? new BotPatternsConfig();
    }

    public bool TryParseProfile(string? text, out BotProfileInfo? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var expiresMatch = Match(text, _patterns.ExpiresAtLineRegex);
        var dohMatch = Match(text, _patterns.DohUrlRegex);

        if (!expiresMatch.Success || !dohMatch.Success)
        {
            return false;
        }

        var rawDate = expiresMatch.Groups["date"].Success
            ? expiresMatch.Groups["date"].Value.Trim()
            : string.Empty;

        if (!TryParseMoscowDateTime(rawDate, out var expiresAt))
        {
            return false;
        }

        var dohUrl = (dohMatch.Groups["url"].Success ? dohMatch.Groups["url"].Value : string.Empty)
            .Trim()
            .TrimEnd('.', ',', ';', ')');

        if (!Uri.TryCreate(dohUrl, UriKind.Absolute, out var parsedUri) ||
            !string.Equals(parsedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var server = ExtractOptionalGroup(text, _patterns.ServerLineRegex, "value") ?? "unknown";
        var key = ExtractOptionalGroup(text, _patterns.KeyLineRegex, "value");
        var status = ExtractOptionalGroup(text, _patterns.StatusLineRegex, "value");
        var dotHost = ExtractOptionalGroup(text, _patterns.DotHostRegex, "host");

        profile = new BotProfileInfo(
            Server: server,
            ExpiresAt: expiresAt,
            DohUrl: dohUrl,
            DotHost: dotHost,
            Key: key,
            PlanStatus: status);

        return true;
    }

    public static bool TryParseMoscowDateTime(string? rawDate, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(rawDate))
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                rawDate.Trim(),
                DateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedDate))
        {
            return false;
        }

        var unspecified = DateTime.SpecifyKind(parsedDate, DateTimeKind.Unspecified);
        var offset = MoscowTime.TimeZone.GetUtcOffset(unspecified);
        result = new DateTimeOffset(unspecified, offset);
        return true;
    }

    public bool TryParseServerStatus(string? text, out ServerStatusInfo? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!Match(text, _patterns.ServerStatusHeaderRegex).Success)
        {
            return false;
        }

        var nodeRegex = CreateRegex(_patterns.ServerNodeLineRegex);
        var nodes = new List<ServerNodeStatus>();
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var line in lines)
        {
            var m = nodeRegex.Match(line);
            if (m.Success)
            {
                nodes.Add(new ServerNodeStatus(
                    Indicator: m.Groups["icon"].Value.Trim(),
                    Name: m.Groups["name"].Value.Trim(),
                    StateText: m.Groups["state"].Value.Trim()));
            }
        }

        if (nodes.Count == 0)
        {
            return false;
        }

        var updatedAt = ExtractOptionalGroup(text, _patterns.ServerUpdatedLineRegex, "time");
        status = new ServerStatusInfo(nodes, updatedAt, text.Trim());
        return true;
    }

    public BotInlineButton? FindRenewButton(IEnumerable<BotInlineButton>? buttons) =>
        BotButtonGuard.FindSafeCallbackButton(buttons, _patterns.RenewButtonRegex);

    public BotInlineButton? FindProfileButton(IEnumerable<BotInlineButton>? buttons) =>
        BotButtonGuard.FindSafeCallbackButton(buttons, _patterns.ProfileButtonRegex);

    public BotInlineButton? FindServerStatusButton(IEnumerable<BotInlineButton>? buttons) =>
        BotButtonGuard.FindSafeCallbackButton(buttons, _patterns.ServerStatusButtonRegex);

    private static string? ExtractOptionalGroup(string text, string pattern, string groupName)
    {
        var match = Match(text, pattern);
        if (!match.Success || !match.Groups[groupName].Success)
        {
            return null;
        }

        var val = match.Groups[groupName].Value.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }

    private static Match Match(string input, string pattern) =>
        CreateRegex(pattern).Match(input);

    private static Regex CreateRegex(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, RegexTimeout);
}
