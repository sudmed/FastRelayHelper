using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FastRelayHelper.Core.Configuration;

public static class ConfigLoader
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static (AppConfig Config, AppPaths Paths) Load(
        string? baseDirectory = null,
        string? localAppDataOverride = null)
    {
        var resolvedBaseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        var appSettingsPath = Path.Combine(resolvedBaseDir, "appsettings.json");
        var rootObject = ReadJsonObjectOrEmpty(appSettingsPath);

        var portableFromBase = ReadPortableFlag(rootObject);
        var defaultLocalAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Path.GetFullPath(localAppDataOverride);

        var candidateDataDir = portableFromBase
            ? resolvedBaseDir
            : Path.Combine(defaultLocalAppData, AppPaths.AppFolderName);

        var dataSecretsPath = Path.Combine(candidateDataDir, "secrets.json");
        var baseSecretsPath = Path.Combine(resolvedBaseDir, "secrets.json");

        string activeSecretsPath;
        if (File.Exists(dataSecretsPath))
        {
            activeSecretsPath = dataSecretsPath;
        }
        else if (File.Exists(baseSecretsPath))
        {
            activeSecretsPath = baseSecretsPath;
        }
        else
        {
            activeSecretsPath = dataSecretsPath;
        }

        if (File.Exists(activeSecretsPath))
        {
            var secretsObject = ReadJsonObjectOrEmpty(activeSecretsPath);
            MergeJsonObjects(rootObject, secretsObject);
        }

        var config = rootObject.Deserialize<AppConfig>(SerializerOptions) ?? new AppConfig();

        var finalDataDir = config.PortableMode
            ? resolvedBaseDir
            : Path.Combine(defaultLocalAppData, AppPaths.AppFolderName);

        if (!File.Exists(activeSecretsPath))
        {
            activeSecretsPath = Path.Combine(finalDataDir, "secrets.json");
        }

        var paths = new AppPaths(resolvedBaseDir, finalDataDir, activeSecretsPath);
        return (config, paths);
    }

    public static void MergeJsonObjects(JsonObject target, JsonObject overrideObject)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(overrideObject);

        foreach (var kvp in overrideObject)
        {
            if (kvp.Value is null)
            {
                target[kvp.Key] = null;
                continue;
            }

            if (kvp.Value is JsonObject overrideChild &&
                target.TryGetPropertyValue(kvp.Key, out var existingNode) &&
                existingNode is JsonObject targetChild)
            {
                MergeJsonObjects(targetChild, overrideChild);
            }
            else
            {
                target[kvp.Key] = kvp.Value.DeepClone();
            }
        }
    }

    private static JsonObject ReadJsonObjectOrEmpty(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return [];
        }

        var content = File.ReadAllText(filePath);
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var node = JsonNode.Parse(content, nodeOptions: null, DocumentOptions);
        return node as JsonObject ?? [];
    }

    private static bool ReadPortableFlag(JsonObject root)
    {
        foreach (var kvp in root)
        {
            if (string.Equals(kvp.Key, nameof(AppConfig.PortableMode), StringComparison.OrdinalIgnoreCase) &&
                kvp.Value is JsonValue val &&
                val.TryGetValue<bool>(out var flag))
            {
                return flag;
            }
        }

        return false;
    }
}
