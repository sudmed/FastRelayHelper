using System.Text;
using System.Text.Json;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Services;

public sealed class JsonStateStore : IStateStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _stateFilePath;
    private readonly Action<string, Exception>? _onWarning;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    public JsonStateStore(string stateFilePath, Action<string, Exception>? onWarning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        _stateFilePath = Path.GetFullPath(stateFilePath);
        _onWarning = onWarning;
    }

    public async Task<RelayState> LoadAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadInternalAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task SaveAsync(RelayState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteInternalAsync(state, ct).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<RelayState> UpdateAsync(Action<RelayState> mutator, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadInternalAsync(ct).ConfigureAwait(false);
            mutator(current);
            await WriteInternalAsync(current, ct).ConfigureAwait(false);
            return current.Clone();
        }
        finally
        {
            _mutex.Release();
        }
    }

    public void Dispose()
    {
        _mutex.Dispose();
    }

    private async Task<RelayState> ReadInternalAsync(CancellationToken ct)
    {
        if (!File.Exists(_stateFilePath))
        {
            return new RelayState();
        }

        try
        {
            var json = await File.ReadAllTextAsync(_stateFilePath, Utf8NoBom, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new RelayState();
            }

            return JsonSerializer.Deserialize<RelayState>(json, JsonOptions) ?? new RelayState();
        }
        catch (JsonException ex)
        {
            _onWarning?.Invoke($"Повреждён файл состояния '{_stateFilePath}', создаётся чистое состояние.", ex);
            TryBackupCorruptedFile();
            return new RelayState();
        }
        catch (IOException ex)
        {
            _onWarning?.Invoke($"Ошибка чтения файла состояния '{_stateFilePath}', используется состояние по умолчанию.", ex);
            return new RelayState();
        }
    }

    private async Task WriteInternalAsync(RelayState state, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _stateFilePath + ".tmp";
        var json = JsonSerializer.Serialize(state, JsonOptions);

        await using (var stream = new FileStream(
                         tempPath,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         bufferSize: 4096,
                         useAsync: true))
        {
            var bytes = Utf8NoBom.GetBytes(json);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, _stateFilePath, overwrite: true);
    }

    private void TryBackupCorruptedFile()
    {
        try
        {
            var backupPath = _stateFilePath + ".corrupt";
            File.Move(_stateFilePath, backupPath, overwrite: true);
        }
        catch
        {
            // Игнорируем сбой резервного переименования повреждённого файла
        }
    }
}
