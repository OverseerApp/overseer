using System.Text.Json;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.PluginHost;

/// <summary>
/// The host half of <see cref="IPluginContext"/>. Everything a plugin asks the host for is
/// marshalled over the pipe: statuses become <c>statusUpdated</c> notifications, log calls become
/// <c>log</c> notifications, and settings round-trip as requests.
/// </summary>
sealed class HostPluginContext(
  PluginDescriptor descriptor,
  JsonRpcConnection connection,
  Func<string?, HttpClient> httpClientFactory
) : IPluginContext
{
  public PluginDescriptor Descriptor { get; } = descriptor;

  public IMachineStatusSink CreateStatusSink(int machineId) => new MarshallingStatusSink(connection, machineId);

  public HttpClient CreateHttpClient(string? name = null) => httpClientFactory(name);

  public IPluginLogger Logs { get; } = new PipePluginLogger(connection);

  public IPluginSettingsStore Settings { get; } = new RemoteSettingsStore(connection);

  sealed class MarshallingStatusSink(JsonRpcConnection connection, int machineId) : IMachineStatusSink
  {
    public async ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
    {
      ArgumentNullException.ThrowIfNull(status);

      // The server re-checks the machine id, but stamp it here so a plugin cannot accidentally
      // publish for the wrong machine.
      if (status.MachineId != machineId)
        status = status with { MachineId = machineId };

      await connection.NotifyAsync(RpcMethods.StatusUpdated, new StatusUpdatedNotification(string.Empty, status), cancellationToken);
    }
  }

  sealed class PipePluginLogger(JsonRpcConnection connection) : IPluginLogger
  {
    void Send(string level, string message, Exception? exception) =>
      // Logging must never block or fail the plugin, so notifications are fire-and-forget.
      _ = connection.NotifyAsync(RpcMethods.Log, new LogNotification(level, message, exception?.ToString()));

    public void Debug(string message) => Send("debug", message, null);

    public void Info(string message) => Send("info", message, null);

    public void Warn(string message) => Send("warn", message, null);

    public void Error(string message, Exception? exception = null) => Send("error", message, exception);
  }

  sealed class RemoteSettingsStore(JsonRpcConnection connection) : IPluginSettingsStore
  {
    public async Task<T?> GetAsync<T>(string key, T? defaultValue = default, CancellationToken cancellationToken = default)
    {
      var response = await connection.InvokeAsync(
        RpcMethods.GetSettings,
        new GetSettingsRequest(key, defaultValue is null ? null : JsonSerializer.SerializeToElement(defaultValue, RpcJson.Options)),
        cancellationToken
      );

      if (response.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        return defaultValue;

      var value = response.TryGetProperty("value", out var inner) ? inner : response;
      return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? defaultValue : value.Deserialize<T>(RpcJson.Options);
    }

    public async Task SetAsync<T>(string key, T? value, CancellationToken cancellationToken = default)
    {
      if (value is null)
      {
        await connection.InvokeAsync(RpcMethods.RemoveSettings, new RemoveSettingsRequest(key), cancellationToken);
        return;
      }

      await connection.InvokeAsync(
        RpcMethods.SetSettings,
        new SetSettingsRequest(key, JsonSerializer.SerializeToElement(value, RpcJson.Options)),
        cancellationToken
      );
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
      connection.InvokeAsync(RpcMethods.RemoveSettings, new RemoveSettingsRequest(key), cancellationToken);
  }
}
