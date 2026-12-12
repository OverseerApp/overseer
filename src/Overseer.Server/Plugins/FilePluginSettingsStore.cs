using System.Collections.Concurrent;
using System.Text.Json;
using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// File backed per-plugin settings. One JSON document per plugin under the plugin's data directory.
/// </summary>
public sealed class FilePluginSettingsStore(string directory) : IPluginSettingsStore
{
  static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

  readonly SemaphoreSlim _gate = new(1, 1);
  readonly string _file = Path.Combine(directory, "settings.json");

  public async Task<T?> GetAsync<T>(string key, T? defaultValue = default, CancellationToken cancellationToken = default)
  {
    var values = await ReadAsync(cancellationToken);
    return values.TryGetValue(key, out var element) ? element.Deserialize<T>() : defaultValue;
  }

  public async Task SetAsync<T>(string key, T? value, CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var values = ReadUnsafe();
      if (value is null)
        values.TryRemove(key, out _);
      else
        values[key] = JsonSerializer.SerializeToElement(value);

      Directory.CreateDirectory(directory);
      await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(values, Options), cancellationToken);
    }
    finally
    {
      _gate.Release();
    }
  }

  public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => SetAsync<string?>(key, null, cancellationToken);

  async Task<ConcurrentDictionary<string, JsonElement>> ReadAsync(CancellationToken cancellationToken)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      return ReadUnsafe();
    }
    finally
    {
      _gate.Release();
    }
  }

  ConcurrentDictionary<string, JsonElement> ReadUnsafe()
  {
    if (!File.Exists(_file))
      return [];

    try
    {
      return JsonSerializer.Deserialize<ConcurrentDictionary<string, JsonElement>>(File.ReadAllText(_file)) ?? [];
    }
    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
    {
      return [];
    }
  }
}
