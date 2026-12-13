using System.Collections.Concurrent;
using System.Text.Json;
using log4net;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// Runs a plugin inside its own <c>Overseer.PluginHost</c> process and talks to it over a named pipe.
///
/// This is the runtime that gives a plugin its crash isolation: a stack overflow, an OOM, or a native
/// access violation inside Emgu.CV takes down only this process, and the supervisor restarts it.
/// </summary>
public sealed class OutOfProcessPluginRuntime(
  string pluginDirectory,
  IPluginSettingsStore settingsStore,
  ICertificateExceptionNotifier certificateNotifier
) : IPluginRuntime
{
  static readonly ILog Log = LogManager.GetLogger(typeof(OutOfProcessPluginRuntime));

  static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

  /// <summary>
  /// How long the plugin's Initialize/StartAsync may take. Generous because analyzers load models there.
  /// </summary>
  static readonly TimeSpan InitializeTimeout = TimeSpan.FromMinutes(2);

  readonly ConcurrentDictionary<string, RemoteMachineProvider> _providers = [];
  readonly ConcurrentDictionary<string, RemoteFailureDetectionAnalyzer> _analyzers = [];
  readonly CertificateRejectionTracker _certificateRejections = new();
  readonly SemaphoreSlim _gate = new(1, 1);
  PluginProcessSupervisor? _supervisor;
  IReadOnlyList<MachineTypeDescriptor> _machineTypes = [];
  PluginCapabilities _capabilities;
  int _idCounter;

  public PluginManifest Manifest { get; private set; } = null!;

  public PluginState State { get; private set; } = PluginState.NotLoaded;

  public string? StatusMessage { get; private set; }

  public async Task LoadAsync(CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      if (State == PluginState.Running)
        return;

      var manifest = PluginManifestReader.TryRead(pluginDirectory);
      if (manifest is null)
      {
        State = PluginState.Incompatible;
        StatusMessage = "No readable plugin.json manifest found.";
        throw new PluginLoadException(Path.GetFileName(pluginDirectory), StatusMessage);
      }

      Manifest = manifest;

      var errors = PluginManifestReader.Validate(manifest, pluginDirectory);
      if (errors.Count > 0)
      {
        State = PluginState.Incompatible;
        StatusMessage = string.Join(" ", errors);
        throw new PluginLoadException(manifest.Id, StatusMessage);
      }

      _supervisor = new PluginProcessSupervisor(manifest.Id, pluginDirectory, StartupTimeout);
      _supervisor.ConnectionLost += OnConnectionLost;

      try
      {
        await ConnectAndInitializeAsync(_supervisor, cancellationToken);

        State = PluginState.Running;
        StatusMessage = null;
        Log.Info($"Loaded plugin {manifest.Id} v{manifest.Version} out of process ({_capabilities}).");
      }
      catch (Exception ex)
      {
        State = PluginState.Faulted;
        StatusMessage = ex.Message;
        Log.Error($"Failed to load plugin {manifest.Id} out of process", ex);
        await UnloadCoreAsync();

        if (ex is PluginLoadException || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
          throw;

        // Callers keep a failed runtime (so the UI can show why and offer a restart) only for load
        // failures; an RPC or I/O error from initialization is one too.
        throw new PluginLoadException(manifest.Id, ex.Message, ex);
      }
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task UnloadAsync(CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      await UnloadCoreAsync();
      State = PluginState.NotLoaded;
      StatusMessage = null;
    }
    finally
    {
      _gate.Release();
    }
  }

  public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes()
  {
    if (State != PluginState.Running)
      throw new PluginLoadException(Manifest?.Id ?? "plugin", "Plugin is not loaded.");

    return _machineTypes;
  }

  public async Task<IMachineProvider> CreateProviderAsync(string machineType, Machine machine, CancellationToken cancellationToken = default)
  {
    RequireConnection();

    var providerId = NextId("provider");
    var provider = new RemoteMachineProvider(providerId, machineType, RequireConnection, NotifyAlive, id => _providers.TryRemove(id, out _));
    _providers[providerId] = provider;

    // Fail fast if the plugin cannot serve this machine type; StartAsync does the real work later.
    if (!_machineTypes.Any(t => string.Equals(t.Name, machineType, StringComparison.OrdinalIgnoreCase)))
    {
      _providers.TryRemove(providerId, out _);
      throw new PluginLoadException(Manifest.Id, $"Plugin does not provide a provider for machine type '{machineType}'.");
    }

    return provider;
  }

  public Task<IMachineConfigurationProvider?> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default)
  {
    var connection = RequireConnection();

    if (!_machineTypes.Any(t => string.Equals(t.Name, machineType, StringComparison.OrdinalIgnoreCase)))
      return Task.FromResult<IMachineConfigurationProvider?>(null);

    return Task.FromResult<IMachineConfigurationProvider?>(
      new RemoteMachineConfigurationProvider(machineType, connection, NotifyAlive, _certificateRejections)
    );
  }

  public Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default)
  {
    RequireConnection();

    if (!_capabilities.HasFlag(PluginCapabilities.FailureDetectionAnalyzer))
      return Task.FromResult<IFailureDetectionAnalyzer?>(null);

    var analyzerId = NextId("analyzer");
    var analyzer = new RemoteFailureDetectionAnalyzer(analyzerId, RequireConnection, NotifyAlive, id => _analyzers.TryRemove(id, out _));
    _analyzers[analyzerId] = analyzer;
    return Task.FromResult<IFailureDetectionAnalyzer?>(analyzer);
  }

  public PluginHealth GetHealth() =>
    new(State, StatusMessage, _supervisor?.IsParked ?? false, _supervisor?.RestartCount ?? 0);

  /// <summary>
  /// Restarts the plugin process after a crash and re-establishes the connection.
  /// </summary>
  public Task<bool> RestartAsync(CancellationToken cancellationToken = default) => RestartAsync(false, cancellationToken);

  /// <param name="manual">
  /// True when a person asked for the restart. Manual restarts clear the backoff so a parked plugin
  /// gets another chance; crash-driven restarts keep escalating until the plugin is parked.
  /// </param>
  public async Task<bool> RestartAsync(bool manual, CancellationToken cancellationToken = default)
  {
    if (!await RestartProcessAsync(manual, cancellationToken))
      return false;

    await RestoreProvidersAsync(cancellationToken);
    return true;
  }

  async Task<bool> RestartProcessAsync(bool manual, CancellationToken cancellationToken)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      if (_supervisor is null)
      {
        _supervisor = new PluginProcessSupervisor(Manifest.Id, pluginDirectory, StartupTimeout);
        _supervisor.ConnectionLost += OnConnectionLost;
      }

      if (manual)
        _supervisor.ResetBackoff();

      if (!await _supervisor.RestartAsync(cancellationToken))
      {
        State = PluginState.Faulted;
        StatusMessage = "The plugin keeps crashing and has been parked. Restart it manually.";
        return false;
      }

      await ConnectAndInitializeAsync(_supervisor, cancellationToken);

      State = PluginState.Running;
      StatusMessage = null;
      Log.Info($"Restarted plugin {Manifest.Id} (attempt {_supervisor.RestartCount}).");
      return true;
    }
    finally
    {
      _gate.Release();
    }
  }

  /// <summary>
  /// Completes the handshake, registers the server's handlers and initializes the plugin. The
  /// handlers go in before Initialize because the plugin may read its settings while it initializes.
  /// </summary>
  async Task ConnectAndInitializeAsync(PluginProcessSupervisor supervisor, CancellationToken cancellationToken)
  {
    var connection = await supervisor.StartAsync(cancellationToken);
    connection.SetNotificationHandler(message => HandleNotificationAsync(message));
    connection.RegisterHandler(RpcMethods.GetSettings, HandleGetSettingsAsync);
    connection.RegisterHandler(RpcMethods.SetSettings, HandleSetSettingsAsync);
    connection.RegisterHandler(RpcMethods.RemoveSettings, HandleRemoveSettingsAsync);
    connection.RegisterHandler(RpcMethods.CertificateException, HandleCertificateExceptionAsync);

    // The handshake has its own timeout, but the host keeps heartbeating while plugin code runs, so
    // the watchdog would never catch an Initialize that hangs.
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(InitializeTimeout);

    JsonElement response;
    try
    {
      response = await connection.InvokeAsync(
        RpcMethods.Initialize,
        new InitializeRequest(
          Manifest.Id,
          PluginContract.Version,
          Manifest.Capabilities,
          // The host reads and writes settings through the server, so the directory is only a hint.
          null
        ),
        timeout.Token
      );
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      throw new PluginLoadException(Manifest.Id, $"The plugin did not finish initializing within {InitializeTimeout.TotalSeconds:0} seconds.");
    }

    var initialized = response.Deserialize<InitializeResponse>(RpcJson.Options)
      ?? throw new PluginLoadException(Manifest.Id, "The plugin host returned no initialization data.");

    _machineTypes = initialized.MachineTypes;
    _capabilities = initialized.Capabilities;
  }

  /// <summary>
  /// Starts every provider and analyzer that was running before the crash in the new process. They
  /// keep their ids, so status routing and the callers holding them carry on unchanged.
  /// </summary>
  async Task RestoreProvidersAsync(CancellationToken cancellationToken)
  {
    foreach (var provider in _providers.Values.Where(p => p.IsStarted))
    {
      try
      {
        await provider.RestoreAsync(cancellationToken);
      }
      catch (Exception ex)
      {
        Log.Error($"Could not restart the provider for machine {provider.MachineId} after plugin {Manifest?.Id} restarted", ex);
      }
    }

    foreach (var analyzer in _analyzers.Values.Where(a => a.IsStarted))
    {
      try
      {
        await analyzer.RestoreAsync(cancellationToken);
      }
      catch (Exception ex)
      {
        Log.Error($"Could not restart a failure detection analyzer after plugin {Manifest?.Id} restarted", ex);
      }
    }
  }

  async Task PublishOfflineAsync()
  {
    foreach (var provider in _providers.Values.Where(p => p.IsStarted))
    {
      try
      {
        await provider.PublishAsync(new MachineStatus { MachineId = provider.MachineId, State = MachineState.Offline });
      }
      catch (Exception ex)
      {
        Log.Warn($"Failed to mark machine {provider.MachineId} offline: {ex.Message}");
      }
    }
  }

  async Task HandleNotificationAsync(JsonRpcMessage message)
  {
    switch (message.Method)
    {
      case RpcMethods.Heartbeat:
        _supervisor?.RecordHeartbeat();
        break;

      case RpcMethods.StatusUpdated:
        await HandleStatusAsync(message);
        _supervisor?.RecordHeartbeat();
        break;

      case RpcMethods.Log:
        HandleLog(message);
        break;

      case RpcMethods.ProviderFaulted:
        if (message.Params?.Deserialize<ProviderFaultedNotification>(RpcJson.Options) is { } faulted)
        {
          Log.Error($"Plugin {Manifest?.Id} reported a provider fault: {faulted.Message}");
          if (_providers.TryGetValue(faulted.ProviderId, out var provider))
            _providers.TryRemove(faulted.ProviderId, out _);
        }

        break;
    }
  }

  async Task HandleStatusAsync(JsonRpcMessage message)
  {
    var notification = message.Params?.Deserialize<StatusUpdatedNotification>(RpcJson.Options);
    if (notification is null)
      return;

    // A provider started through the runtime is identified by its provider id. A sink a plugin made
    // from the context only knows the machine, so fall back to matching on that.
    var provider =
      _providers.GetValueOrDefault(notification.ProviderId)
      ?? _providers.Values.FirstOrDefault(p => p.MachineId == notification.Status.MachineId);

    if (provider is null)
      return;

    try
    {
      await provider.PublishAsync(notification.Status);
    }
    catch (Exception ex)
    {
      Log.Warn($"Failed to deliver a status update from {Manifest?.Id}: {ex.Message}");
    }
  }

  void HandleLog(JsonRpcMessage message)
  {
    var entry = message.Params?.Deserialize<LogNotification>(RpcJson.Options);
    if (entry is null)
      return;

    var text = $"[{Manifest?.Id}] {entry.Message}";
    switch (entry.Level)
    {
      case "debug":
        Log.Debug(text);
        break;
      case "warn":
        Log.Warn(text);
        break;
      case "error":
        Log.Error(text, entry.Exception is null ? null : new PluginLogException(entry.Exception));
        break;
      default:
        Log.Info(text);
        break;
    }
  }

  void OnConnectionLost(string reason)
  {
    State = PluginState.Degraded;
    StatusMessage = reason;

    // The machines this plugin serves stop reporting while it is down; say so rather than leave
    // their last status on screen. Sequenced before the restart so a restored provider's first
    // status cannot be overtaken by the offline one.
    _ = RecoverAsync();
  }

  async Task RecoverAsync()
  {
    await PublishOfflineAsync();
    await RestartAfterCrashAsync();
  }

  async Task RestartAfterCrashAsync()
  {
    // A failed LoadAsync already parked itself as Faulted; restarting from there would loop forever
    // because each attempt builds a fresh supervisor and resets the backoff counter.
    if (State == PluginState.Faulted)
      return;

    try
    {
      await RestartAsync(false);
    }
    catch (Exception ex)
    {
      State = PluginState.Faulted;
      StatusMessage = ex.Message;
      Log.Error($"Could not restart plugin {Manifest?.Id} after it crashed", ex);
    }
  }

  async Task UnloadCoreAsync()
  {
    // The process is going away, so there is nothing to stop plugin-side; the providers only need
    // to stop routing statuses.
    _providers.Clear();

    // Analyzers belong to their job sentinels, which stop and dispose them; once the process is gone
    // there is nothing left to restart them into.
    _analyzers.Clear();

    if (_supervisor is not null)
    {
      await _supervisor.DisposeAsync();
      _supervisor = null;
    }
  }

  JsonRpcConnection RequireConnection()
  {
    var connection = _supervisor?.Connection;
    if (connection is null || State is not (PluginState.Running or PluginState.Degraded))
      throw new PluginLoadException(Manifest?.Id ?? "plugin", "Plugin is not loaded.");

    return connection;
  }

  void NotifyAlive() => _supervisor?.RecordHeartbeat();

  string NextId(string prefix) => $"{prefix}-{Interlocked.Increment(ref _idCounter)}";

  async Task<object?> HandleGetSettingsAsync(JsonRpcMessage message)
  {
    var request = message.Params?.Deserialize<GetSettingsRequest>(RpcJson.Options);
    if (request is null)
      return new SettingsResponse(null);

    var value = await settingsStore.GetAsync(request.Key, (JsonElement?)null);
    return new SettingsResponse(value);
  }

  async Task<object?> HandleSetSettingsAsync(JsonRpcMessage message)
  {
    var request = message.Params?.Deserialize<SetSettingsRequest>(RpcJson.Options);
    if (request is not null)
      await settingsStore.SetAsync(request.Key, request.Value);

    return null;
  }

  async Task<object?> HandleRemoveSettingsAsync(JsonRpcMessage message)
  {
    var request = message.Params?.Deserialize<RemoveSettingsRequest>(RpcJson.Options);
    if (request is not null)
      await settingsStore.RemoveAsync(request.Key);

    return null;
  }

  Task<object?> HandleCertificateExceptionAsync(JsonRpcMessage message)
  {
    var details = message.Params?.Deserialize<CertificateExceptionNotification>(RpcJson.Options);
    if (details is null)
      return Task.FromResult<object?>(false);

    if (certificateNotifier.IsExcluded(details.Thumbprint))
      return Task.FromResult<object?>(true);

    // Remembered so a configuration request that fails because of it can ask the user to trust it.
    _certificateRejections.Record(details);
    return Task.FromResult<object?>(false);
  }

  public async ValueTask DisposeAsync() => await UnloadAsync();

  /// <summary>
  /// Wraps a serialized exception from a plugin so it lands in the server log with its text intact.
  /// </summary>
  sealed class PluginLogException(string text) : Exception(text);
}

/// <summary>
/// The server's view of which certificates the user has already accepted. The plugin host asks this
/// before trusting a self-signed certificate so the policy stays in one place.
/// </summary>
public interface ICertificateExceptionNotifier
{
  bool IsExcluded(string thumbprint);
}
