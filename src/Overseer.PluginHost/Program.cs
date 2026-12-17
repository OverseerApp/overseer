using System.Text.Json;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;

namespace Overseer.PluginHost;

/// <summary>
/// Loads exactly one Overseer plugin and serves it over a named pipe. The server owns the pipe,
/// launches this process, and passes the pipe name plus a nonce that proves the connection is the one
/// it is waiting for.
///
/// The process exits when the server asks it to, when the pipe breaks, or when the parent process
/// disappears. The last one matters: an orphaned plugin process would keep printers polled forever.
/// </summary>
public static class Program
{
  static async Task<int> Main(string[] args)
  {
    var options = HostOptions.Parse(args);
    if (options is null)
    {
      await Console.Error.WriteLineAsync("usage: Overseer.PluginHost --pipe <name> --plugin <directory> --nonce <token> --parent-pid <pid>");
      return 2;
    }

    using var lifetime = new CancellationTokenSource();

    try
    {
      return await RunAsync(options, lifetime);
    }
    catch (Exception ex)
    {
      await Console.Error.WriteLineAsync($"Plugin host failed: {ex}");
      return 1;
    }
  }

  static async Task<int> RunAsync(HostOptions options, CancellationTokenSource lifetime)
  {
    using var pipe = PluginPipes.CreateClient(options.PipeName);
    await pipe.ConnectAsync(TimeSpan.FromSeconds(30), lifetime.Token);

    await using var connection = new JsonRpcConnection(pipe, pipe);
    connection.Start();

    var manifest = LoadManifest(options.PluginDirectory);
    var contract = Version.Parse(PluginContract.Version);
    if (!manifest.IsCompatibleWith(contract))
    {
      await Console.Error.WriteLineAsync(
        $"Plugin '{manifest.Id}' requires contract {manifest.Contract.Min}" +
        (string.IsNullOrWhiteSpace(manifest.Contract.Max) ? "" : $"-{manifest.Contract.Max}") +
        $" but this host implements {contract}."
      );
      return 3;
    }

    using var httpFactory = new HostHttpClientFactory(connection);
    var plugin = PluginLoader.Create(options.PluginDirectory, manifest);
    var context = new HostPluginContext(
      new PluginDescriptor(manifest.Id, manifest.Name, manifest.Version, manifest.Capabilities),
      connection,
      httpFactory.Create
    );

    var providers = new ProviderRegistry();
    var analyzers = new AnalyzerRegistry();
    var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    RegisterHandlers(connection, plugin, context, providers, analyzers, shutdown);

    // Announce ourselves with the nonce only once every handler is in place. The server treats the
    // ready frame as "you may call me now", and it also proves this peer is the one the server is
    // waiting for - a mismatch closes the pipe before any plugin code would have been reachable.
    await connection.NotifyAsync(RpcMethods.Ready, new ReadyNotification(options.PluginId, options.Nonce), lifetime.Token);

    // Watch the parent so we never outlive the server that launched us.
    _ = MonitorParentAsync(options.ParentProcessId, lifetime, shutdown);

    // Heartbeats let the server's watchdog tell a slow plugin from a dead one.
    _ = HeartbeatAsync(connection, options.PluginId, lifetime.Token);

    connection.TransportFailed += _ => shutdown.TrySetResult();

    await shutdown.Task.WaitAsync(lifetime.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await SafeStopAsync(plugin, providers, analyzers);
    return 0;
  }

  static void RegisterHandlers(
    JsonRpcConnection connection,
    IOverseerPlugin plugin,
    IPluginContext context,
    ProviderRegistry providers,
    AnalyzerRegistry analyzers,
    TaskCompletionSource shutdown
  )
  {
    // The plugin is initialized and started only when the server asks. Its context reads settings
    // from the server, and the server registers those handlers after the handshake and before it
    // sends Initialize, so running plugin code any earlier would fail those calls.
    Task<PluginDescriptor>? initialization = null;
    var initializationGate = new Lock();

    async Task<PluginDescriptor> InitializePluginAsync()
    {
      var descriptor = plugin.Initialize(context);
      await plugin.StartAsync(connection.ConnectionToken);
      return descriptor;
    }

    connection.RegisterHandler(RpcMethods.Initialize, async _ =>
    {
      lock (initializationGate)
        initialization ??= InitializePluginAsync();

      var descriptor = await initialization;
      var machineTypes = descriptor.Capabilities.HasFlag(PluginCapabilities.MachineProvider) ? plugin.GetMachineTypes() : [];
      return new InitializeResponse(descriptor, machineTypes, descriptor.Capabilities);
    });

    connection.RegisterHandler(RpcMethods.GetMachineTypes, _ => Task.FromResult<object?>(plugin.GetMachineTypes()));

    connection.RegisterHandler(RpcMethods.ConfigureMachine, async message =>
    {
      var request = Deserialize<ConfigureMachineRequest>(message.Params!.Value);
      var configProvider = plugin.CreateConfigurationProvider(request.MachineType)
        ?? throw new InvalidOperationException($"No configuration provider for machine type '{request.MachineType}'.");

      try
      {
        var machine = Deserialize<Machine>(request.Machine);
        var configured = await configProvider.ConfigureAsync(machine, connection.ConnectionToken);
        return new ConfigureMachineResponse(JsonSerializer.SerializeToElement(configured, RpcJson.Options));
      }
      finally
      {
        if (configProvider is IAsyncDisposable asyncDisposable)
          await asyncDisposable.DisposeAsync();
        else if (configProvider is IDisposable disposable)
          disposable.Dispose();
      }
    });

    connection.RegisterHandler(RpcMethods.StartProvider, async message =>
    {
      var request = Deserialize<StartProviderRequest>(message.Params!.Value);
      var provider = plugin.CreateProvider(request.MachineType)
        ?? throw new InvalidOperationException($"No provider for machine type '{request.MachineType}'.");

      var machine = Deserialize<Machine>(request.Machine);
      var sink = new ProviderStatusSink(connection, request.ProviderId, machine.Id);

      try
      {
        await provider.StartAsync(machine, request.IntervalMs, sink, connection.ConnectionToken);
      }
      catch
      {
        await provider.DisposeAsync();
        throw;
      }

      providers.Add(request.ProviderId, provider);
      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.StopProvider, async message =>
    {
      var request = Deserialize<StopProviderRequest>(message.Params!.Value);
      if (providers.TryRemove(request.ProviderId, out var provider))
      {
        await provider.StopAsync(connection.ConnectionToken);
        await provider.DisposeAsync();
      }

      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.PauseJob, async message =>
    {
      var request = Deserialize<ProviderRequest>(message.Params!.Value);
      await providers.Get(request.ProviderId).PauseJobAsync(connection.ConnectionToken);
      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.ResumeJob, async message =>
    {
      var request = Deserialize<ProviderRequest>(message.Params!.Value);
      await providers.Get(request.ProviderId).ResumeJobAsync(connection.ConnectionToken);
      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.CancelJob, async message =>
    {
      var request = Deserialize<ProviderRequest>(message.Params!.Value);
      await providers.Get(request.ProviderId).CancelJobAsync(connection.ConnectionToken);
      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.StartAnalysis, async message =>
    {
      var request = Deserialize<StartAnalysisRequest>(message.Params!.Value);
      var analyzer = plugin.CreateFailureDetectionAnalyzer()
        ?? throw new InvalidOperationException("This plugin does not provide a failure detection analyzer.");

      await analyzer.StartAsync(request.Url, connection.ConnectionToken);
      analyzers.Add(request.AnalyzerId, analyzer);
      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.StopAnalysis, async message =>
    {
      var request = Deserialize<StopAnalysisRequest>(message.Params!.Value);
      if (analyzers.TryRemove(request.AnalyzerId, out var analyzer))
      {
        await analyzer.StopAsync(connection.ConnectionToken);
        await analyzer.DisposeAsync();
      }

      return (object?)null;
    });

    connection.RegisterHandler(RpcMethods.AnalyzeFrame, async message =>
    {
      var request = Deserialize<AnalyzerRequest>(message.Params!.Value);
      return await analyzers.Get(request.AnalyzerId).AnalyzeAsync(connection.ConnectionToken);
    });

    connection.RegisterHandler(RpcMethods.Shutdown, _ =>
    {
      shutdown.TrySetResult();
      return Task.FromResult<object?>(null);
    });
  }

  static PluginManifest LoadManifest(string directory)
  {
    var path = Path.Combine(directory, "plugin.json");
    if (!File.Exists(path))
      throw new FileNotFoundException("The plugin directory does not contain plugin.json.");

    var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), RpcJson.Options)
      ?? throw new InvalidOperationException("plugin.json could not be read.");

    return manifest;
  }

  static T Deserialize<T>(JsonElement element) => element.Deserialize<T>(RpcJson.Options)!;

  static async Task SafeStopAsync(IOverseerPlugin plugin, ProviderRegistry providers, AnalyzerRegistry analyzers)
  {
    foreach (var provider in providers.DrainAll())
    {
      try
      {
        await provider.StopAsync();
      }
      catch { }

      try
      {
        await provider.DisposeAsync();
      }
      catch { }
    }

    foreach (var analyzer in analyzers.DrainAll())
    {
      try
      {
        await analyzer.StopAsync();
      }
      catch { }

      try
      {
        await analyzer.DisposeAsync();
      }
      catch { }
    }

    try
    {
      await plugin.StopAsync();
    }
    catch
    {
      // Stop must not throw, but a plugin that misbehaves must not prevent a clean exit either.
    }

    try
    {
      await plugin.DisposeAsync();
    }
    catch
    {
      // Same as above.
    }
  }

  static async Task MonitorParentAsync(int parentPid, CancellationTokenSource lifetime, TaskCompletionSource shutdown)
  {
    System.Diagnostics.Process? parent;
    try
    {
      parent = ParentProcess.Attach(parentPid);
    }
    catch
    {
      return;
    }

    if (parent is null)
      return;

    try
    {
      await parent.WaitForExitAsync(lifetime.Token);
    }
    catch (OperationCanceledException)
    {
      return;
    }

    // The server is gone. Exit rather than keep printers polled by an ownerless process.
    shutdown.TrySetResult();
    await lifetime.CancelAsync();
  }

  static async Task HeartbeatAsync(JsonRpcConnection connection, string pluginId, CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
    try
    {
      while (await timer.WaitForNextTickAsync(cancellationToken))
        await connection.NotifyAsync(RpcMethods.Heartbeat, new HeartbeatNotification(pluginId), cancellationToken);
    }
    catch (OperationCanceledException)
    {
      // Normal shutdown.
    }
    catch
    {
      // A failed heartbeat means the pipe is gone; the reader loop reports it.
    }
  }

  /// <summary>
  /// Tags status updates with the provider that produced them so the server can route them even
  /// though the plugin's own sink has no idea which machine it belongs to.
  /// </summary>
  sealed class ProviderStatusSink(JsonRpcConnection connection, string providerId, int machineId) : IMachineStatusSink
  {
    public async ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
    {
      ArgumentNullException.ThrowIfNull(status);

      if (status.MachineId != machineId)
        status = status with { MachineId = machineId };

      await connection.NotifyAsync(RpcMethods.StatusUpdated, new StatusUpdatedNotification(providerId, status), cancellationToken);
    }
  }

  sealed class ProviderRegistry
  {
    readonly Dictionary<string, IMachineProvider> _providers = [];
    readonly Lock _gate = new();

    public void Add(string id, IMachineProvider provider)
    {
      lock (_gate)
        _providers[id] = provider;
    }

    public bool TryRemove(string id, out IMachineProvider provider)
    {
      lock (_gate)
        return _providers.Remove(id, out provider!);
    }

    public IMachineProvider Get(string id)
    {
      lock (_gate)
        return _providers.TryGetValue(id, out var provider)
          ? provider
          : throw new InvalidOperationException($"No provider with id '{id}'.");
    }

    public IReadOnlyList<IMachineProvider> DrainAll()
    {
      lock (_gate)
      {
        var items = _providers.Values.ToArray();
        _providers.Clear();
        return items;
      }
    }
  }

  sealed class AnalyzerRegistry
  {
    readonly Dictionary<string, IFailureDetectionAnalyzer> _analyzers = [];
    readonly Lock _gate = new();

    public void Add(string id, IFailureDetectionAnalyzer analyzer)
    {
      lock (_gate)
        _analyzers[id] = analyzer;
    }

    public bool TryRemove(string id, out IFailureDetectionAnalyzer analyzer)
    {
      lock (_gate)
        return _analyzers.Remove(id, out analyzer!);
    }

    public IFailureDetectionAnalyzer Get(string id)
    {
      lock (_gate)
        return _analyzers.TryGetValue(id, out var analyzer)
          ? analyzer
          : throw new InvalidOperationException($"No analyzer with id '{id}'.");
    }

    public IReadOnlyList<IFailureDetectionAnalyzer> DrainAll()
    {
      lock (_gate)
      {
        var items = _analyzers.Values.ToArray();
        _analyzers.Clear();
        return items;
      }
    }
  }
}
