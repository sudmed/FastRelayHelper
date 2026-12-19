namespace FastRelayHelper.Core.Configuration;

public sealed class AppPaths
{
    public const string AppFolderName = "FastRelayHelper";

    public AppPaths(string baseDirectory, string dataDirectory, string secretsPath)
    {
        BaseDirectory = Path.GetFullPath(baseDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        SecretsPath = Path.GetFullPath(secretsPath);
        AppSettingsPath = Path.Combine(BaseDirectory, "appsettings.json");
        SecretsExamplePath = Path.Combine(BaseDirectory, "secrets.example.json");
        StateFilePath = Path.Combine(DataDirectory, "state.json");
        TelegramSessionPath = Path.Combine(DataDirectory, "telegram.session");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
    }

    public string BaseDirectory { get; }
    public string DataDirectory { get; }
    public string AppSettingsPath { get; }
    public string SecretsPath { get; }
    public string SecretsExamplePath { get; }
    public string StateFilePath { get; }
    public string TelegramSessionPath { get; }
    public string LogsDirectory { get; }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
