using System.Text.Json;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// Server-side stand-in for a provider whose real implementation lives in a plugin host process.
///
/// Callers above <see cref="IPluginRuntime"/> cannot tell the difference: commands become requests and
/// statuses arrive as notifications routed back through the sink the caller supplied.
///
/// The provider outlives the plugin process. It resolves the runtime's current connection on every
/// call and remembers how it was started, so after a crash the runtime can start it again in the new
/// process and callers holding it keep working.
/// </summary>
sealed class RemoteMachineProvider(
  string providerId,
  string machineType,
  Func<JsonRpcConnection> connection,
  Action notifyAlive,
  Action<string> onDisposed
) : IMachineProvider
{
  readonly SemaphoreSlim _lifecycle = new(1, 1);
  IMachineStatusSink? _sink;
  Machine? _machine;
  int _intervalMs;
  bool _started;

  public string MachineType { get; } = machineType;

  /// <summary>
  /// The machine this provider was started for. Status notifications are routed by provider id when
  /// the host knows it, and by machine id otherwise (a plugin may publish through a sink it created
  /// from the context, which only knows the machine).
  /// </summary>
  public int MachineId { get; private set; } = -1;

  /// <summary>
  /// True once the plugin accepted the start and until the provider is stopped. A crash does not
  /// clear it; it marks the providers the runtime has to start again.
  /// </summary>
  internal bool IsStarted => _started;

  public async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      // Starting twice would leave the first plugin-side provider running and unreachable.
      if (_started)
        await StopCoreAsync(cancellationToken);

      _sink = sink;
      MachineId = machine.Id;

      await InvokeStartAsync(machine, intervalMs, cancellationToken);

      // Only remembered once the plugin accepted it, so a start that crashes the plugin is not
      // replayed into the restarted process and turned into a crash loop.
      _machine = machine;
      _intervalMs = intervalMs;
      _started = true;
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  /// <summary>
  /// Starts the provider again in a restarted plugin process with the arguments it was last started with.
  /// </summary>
  internal async ValueTask RestoreAsync(CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      if (!_started || _machine is null)
        return;

      await InvokeStartAsync(_machine, _intervalMs, cancellationToken);
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      await StopCoreAsync(cancellationToken);
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  async ValueTask StopCoreAsync(CancellationToken cancellationToken)
  {
    if (!_started)
      return;

    _started = false;
    _machine = null;
    _sink = null;

    try
    {
      await connection().InvokeAsync(RpcMethods.StopProvider, new StopProviderRequest(providerId), cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or PluginLoadException or RpcRemoteException or OverseerException or OperationCanceledException)
    {
      // The process is gone or restarting; there is nothing left to stop.
    }
  }

  async ValueTask InvokeStartAsync(Machine machine, int intervalMs, CancellationToken cancellationToken)
  {
    await connection().InvokeAsync(
      RpcMethods.StartProvider,
      new StartProviderRequest(providerId, MachineType, JsonSerializer.SerializeToElement(machine, RpcJson.Options), intervalMs),
      cancellationToken
    );

    notifyAlive();
  }

  public async ValueTask PauseJobAsync(CancellationToken cancellationToken = default)
  {
    await connection().InvokeAsync(RpcMethods.PauseJob, new ProviderRequest(providerId), cancellationToken);
    notifyAlive();
  }

  public async ValueTask ResumeJobAsync(CancellationToken cancellationToken = default)
  {
    await connection().InvokeAsync(RpcMethods.ResumeJob, new ProviderRequest(providerId), cancellationToken);
    notifyAlive();
  }

  public async ValueTask CancelJobAsync(CancellationToken cancellationToken = default)
  {
    await connection().InvokeAsync(RpcMethods.CancelJob, new ProviderRequest(providerId), cancellationToken);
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

  public async ValueTask DisposeAsync()
  {
    await StopAsync();

    // Unregistered so the runtime stops routing statuses to it by machine id and does not restore it.
    onDisposed(providerId);
  }
}

/// <summary>
/// Server-side stand-in for a plugin's configuration provider.
/// </summary>
sealed class RemoteMachineConfigurationProvider(
  string machineType,
  JsonRpcConnection connection,
  Action notifyAlive,
  CertificateRejectionTracker certificateRejections
) : IMachineConfigurationProvider
{
  public string MachineType { get; } = machineType;

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var mark = certificateRejections.Mark();
    JsonElement response;
    try
    {
      response = await connection.InvokeAsync(
        RpcMethods.ConfigureMachine,
        new ConfigureMachineRequest(machineType, JsonSerializer.SerializeToElement(machine, RpcJson.Options)),
        cancellationToken
      );
    }
    catch (RpcRemoteException) when (certificateRejections.RejectedSince(mark) is { } certificate)
    {
      // The plugin failed because the server refused the printer's certificate. Report it the way the
      // client expects so the user can choose to trust it and retry.
      throw new OverseerException("certificate_exception", certificate);
    }

    notifyAlive();

    var element = response.TryGetProperty("machine", out var inner) ? inner : response;
    return element.Deserialize<Machine>(RpcJson.Options) ?? throw new InvalidOperationException("The plugin returned no machine configuration.");
  }
}

/// <summary>
/// Server-side stand-in for a failure detection analyzer. Only verdicts cross the pipe; camera frames
/// stay inside the plugin process, which is the whole point of running it out of process.
///
/// Like <see cref="RemoteMachineProvider"/>, it resolves the current connection on every call and
/// remembers the stream it was started on, so the runtime can start it again after a crash.
/// </summary>
sealed class RemoteFailureDetectionAnalyzer(
  string analyzerId,
  Func<JsonRpcConnection> connection,
  Action notifyAlive,
  Action<string> onDisposed
) : IFailureDetectionAnalyzer
{
  readonly SemaphoreSlim _lifecycle = new(1, 1);
  string? _url;
  bool _started;

  internal bool IsStarted => _started;

  public async ValueTask StartAsync(string url, CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      // Callers start the analyzer before every frame. Each start makes the plugin build a new
      // analyzer and camera stream, discarding the history a verdict depends on, so only a change of
      // stream is passed through.
      if (_started && _url == url)
        return;

      if (_started)
        await StopCoreAsync(cancellationToken);

      await InvokeStartAsync(url, cancellationToken);
      _url = url;
      _started = true;
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  /// <summary>
  /// Starts the analyzer again in a restarted plugin process on the stream it was last started on.
  /// </summary>
  internal async ValueTask RestoreAsync(CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      if (!_started || _url is null)
        return;

      try
      {
        await InvokeStartAsync(_url, cancellationToken);
      }
      catch
      {
        // Leave it stopped so the caller's next StartAsync tries again instead of analyzing frames
        // for an analyzer the new process never created.
        _started = false;
        throw;
      }
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try
    {
      await StopCoreAsync(cancellationToken);
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  async ValueTask StopCoreAsync(CancellationToken cancellationToken)
  {
    if (!_started)
      return;

    _started = false;
    _url = null;

    try
    {
      await connection().InvokeAsync(RpcMethods.StopAnalysis, new StopAnalysisRequest(analyzerId), cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or PluginLoadException or RpcRemoteException or OverseerException or OperationCanceledException)
    {
      // The process is gone or restarting; nothing to stop.
    }
  }

  async ValueTask InvokeStartAsync(string url, CancellationToken cancellationToken)
  {
    await connection().InvokeAsync(RpcMethods.StartAnalysis, new StartAnalysisRequest(analyzerId, url), cancellationToken);
    notifyAlive();
  }

  public async Task<FailureDetectionAnalysisResult?> AnalyzeAsync(CancellationToken cancellationToken = default)
  {
    var result = await connection().InvokeAsync(RpcMethods.AnalyzeFrame, new AnalyzerRequest(analyzerId), cancellationToken);
    notifyAlive();

    return result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
      ? null
      : result.Deserialize<FailureDetectionAnalysisResult>(RpcJson.Options);
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync();
    onDisposed(analyzerId);
  }
}
