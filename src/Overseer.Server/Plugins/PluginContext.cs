using System.Collections.Concurrent;
using System.Text.Json;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Channels;

namespace Overseer.Server.Plugins;

/// <summary>
/// The host half of <see cref="IPluginContext"/>. Deliberately narrow: a plugin gets a status sink,
/// HTTP, logging and settings, and nothing else. No service provider is reachable from here.
/// </summary>
public sealed class PluginContext(
  PluginDescriptor descriptor,
  IMachineStatusChannel statusChannel,
  IPluginLogger logger,
  IPluginSettingsStore settings,
  Func<string?, HttpClient> httpClientFactory
) : IPluginContext
{
  public PluginDescriptor Descriptor { get; } = descriptor;

  public IMachineStatusSink CreateStatusSink(int machineId) => new ChannelStatusSink(machineId, statusChannel);

  public HttpClient CreateHttpClient(string? name = null) => httpClientFactory(name);

  public IPluginLogger Logs { get; } = logger;

  public IPluginSettingsStore Settings { get; } = settings;

  /// <summary>
  /// Routes published statuses into the machine status channel, tagging each with the machine the
  /// provider was started for so a misbehaving plugin cannot update someone else's machine.
  /// </summary>
  sealed class ChannelStatusSink(int machineId, IMachineStatusChannel channel) : IMachineStatusSink
  {
    public async ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
    {
      ArgumentNullException.ThrowIfNull(status);

      if (status.MachineId != machineId)
        status = status with { MachineId = machineId };

      await channel.WriteAsync(status, cancellationToken);
    }
  }
}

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
