using System.Text.Json;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// Server-side stand-in for a provider whose real implementation lives in a plugin host process.
///
/// Callers above <see cref="IPluginRuntime"/> cannot tell the difference: commands become requests and
/// statuses arrive as notifications routed back through the sink the caller supplied.
/// </summary>
sealed class RemoteMachineProvider(
  string providerId,
  string machineType,
  JsonRpcConnection connection,
  Action notifyAlive
) : IMachineProvider
{
  IMachineStatusSink? _sink;
  bool _started;

  public string MachineType { get; } = machineType;

  /// <summary>
  /// The machine this provider was started for. Status notifications are routed by provider id when
  /// the host knows it, and by machine id otherwise (a plugin may publish through a sink it created
  /// from the context, which only knows the machine).
  /// </summary>
  public int MachineId { get; private set; } = -1;

  public async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    _sink = sink;
    MachineId = machine.Id;

    await connection.InvokeAsync(
      RpcMethods.StartProvider,
      new StartProviderRequest(providerId, machineType, JsonSerializer.SerializeToElement(machine, RpcJson.Options), intervalMs),
      cancellationToken
    );

    _started = true;
    notifyAlive();
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (!_started)
      return;

    _started = false;
    _sink = null;

    try
    {
      await connection.InvokeAsync(RpcMethods.StopProvider, new StopProviderRequest(providerId), cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or RpcRemoteException or OperationCanceledException)
    {
      // The process is already gone; there is nothing left to stop.
    }
  }

  public async ValueTask PauseJobAsync(CancellationToken cancellationToken = default)
  {
    await connection.InvokeAsync(RpcMethods.PauseJob, new ProviderRequest(providerId), cancellationToken);
    notifyAlive();
  }

  public async ValueTask ResumeJobAsync(CancellationToken cancellationToken = default)
  {
    await connection.InvokeAsync(RpcMethods.ResumeJob, new ProviderRequest(providerId), cancellationToken);
    notifyAlive();
  }

  public async ValueTask CancelJobAsync(CancellationToken cancellationToken = default)
  {
    await connection.InvokeAsync(RpcMethods.CancelJob, new ProviderRequest(providerId), cancellationToken);
    notifyAlive();
  }

  /// <summary>
  /// Called by the runtime when a status notification arrives for this provider.
  /// </summary>
  internal async ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
  {
    var sink = _sink;
    if (sink is null)
      return;

    await sink.PublishAsync(status, cancellationToken);
  }

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Server-side stand-in for a plugin's configuration provider.
/// </summary>
sealed class RemoteMachineConfigurationProvider(string machineType, JsonRpcConnection connection, Action notifyAlive) : IMachineConfigurationProvider
{
  public string MachineType { get; } = machineType;

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var response = await connection.InvokeAsync(
      RpcMethods.ConfigureMachine,
      new ConfigureMachineRequest(machineType, JsonSerializer.SerializeToElement(machine, RpcJson.Options)),
      cancellationToken
    );

    notifyAlive();

    var element = response.TryGetProperty("machine", out var inner) ? inner : response;
    return element.Deserialize<Machine>(RpcJson.Options) ?? throw new InvalidOperationException("The plugin returned no machine configuration.");
  }
}

/// <summary>
/// Server-side stand-in for a failure detection analyzer. Only verdicts cross the pipe; camera frames
/// stay inside the plugin process, which is the whole point of running it out of process.
/// </summary>
sealed class RemoteFailureDetectionAnalyzer(string analyzerId, JsonRpcConnection connection, Action notifyAlive) : IFailureDetectionAnalyzer
{
  bool _started;

  public async ValueTask StartAsync(string url, CancellationToken cancellationToken = default)
  {
    await connection.InvokeAsync(RpcMethods.StartAnalysis, new StartAnalysisRequest(analyzerId, url), cancellationToken);
    _started = true;
    notifyAlive();
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (!_started)
      return;

    _started = false;

    try
    {
      await connection.InvokeAsync(RpcMethods.StopAnalysis, new StopAnalysisRequest(analyzerId), cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or RpcRemoteException or OperationCanceledException)
    {
      // The process is gone; nothing to stop.
    }
  }

  public async Task<FailureDetectionAnalysisResult?> AnalyzeAsync(CancellationToken cancellationToken = default)
  {
    var result = await connection.InvokeAsync(RpcMethods.AnalyzeFrame, new AnalyzerRequest(analyzerId), cancellationToken);
    notifyAlive();

    return result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
      ? null
      : result.Deserialize<FailureDetectionAnalysisResult>(RpcJson.Options);
  }

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
