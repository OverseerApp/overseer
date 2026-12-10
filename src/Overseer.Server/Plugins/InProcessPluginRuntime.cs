using System.Reflection;
using System.Runtime.Loader;
using log4net;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// Loads a plugin into an isolated, collectible <see cref="AssemblyLoadContext"/> inside the server
/// process.
///
/// This is the in-process runtime. It is what the out-of-process host reuses once a plugin needs to
/// run somewhere else, which is why everything it hands out goes through <see cref="IPluginRuntime"/>
/// rather than exposing plugin types to callers.
/// </summary>
public sealed class InProcessPluginRuntime(string pluginDirectory, IPluginContextProvider contextProvider) : IPluginRuntime
{
  static readonly ILog Log = LogManager.GetLogger(typeof(InProcessPluginRuntime));

  AssemblyLoadContext? _loadContext;
  IOverseerPlugin? _plugin;

  public PluginManifest Manifest { get; private set; } = null!;

  public PluginState State { get; private set; } = PluginState.NotLoaded;

  public string? StatusMessage { get; private set; }

  public string PluginDirectory { get; } = pluginDirectory;

  public async Task LoadAsync(CancellationToken cancellationToken = default)
  {
    if (State is PluginState.Running)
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

    try
    {
      var entryPath = Path.GetFullPath(Path.Combine(pluginDirectory, manifest.Entry));
      _loadContext = new PluginAssemblyLoadContext(entryPath);
      var assembly = _loadContext.LoadFromAssemblyPath(entryPath);

      var entryType = assembly.GetType(manifest.EntryType, throwOnError: false);
      if (entryType is null)
        throw new PluginLoadException(manifest.Id, $"Entry type '{manifest.EntryType}' was not found in {manifest.Entry}.");

      if (!typeof(IOverseerPlugin).IsAssignableFrom(entryType))
        throw new PluginLoadException(manifest.Id, $"Entry type '{manifest.EntryType}' does not implement {nameof(IOverseerPlugin)}.");

      if (Activator.CreateInstance(entryType) is not IOverseerPlugin plugin)
        throw new PluginLoadException(manifest.Id, $"Could not create an instance of '{manifest.EntryType}'.");

      _plugin = plugin;
      var descriptor = plugin.Initialize(contextProvider.CreateContext(manifest));
      await plugin.StartAsync(cancellationToken);

      State = PluginState.Running;
      StatusMessage = null;
      Log.Info($"Loaded plugin {manifest.Id} v{manifest.Version} ({descriptor.Capabilities}) from {pluginDirectory}");
    }
    catch (Exception ex)
    {
      await FailAsync(ex);
      throw;
    }
  }

  public async Task UnloadAsync(CancellationToken cancellationToken = default)
  {
    if (_plugin is null)
    {
      State = PluginState.NotLoaded;
      return;
    }

    try
    {
      await _plugin.StopAsync(cancellationToken);
      await _plugin.DisposeAsync();
    }
    catch (Exception ex)
    {
      // A plugin that cannot stop cleanly must not prevent unloading; the assembly context is
      // collectible, so leaking it is the only real cost and it is bounded.
      Log.Warn($"Plugin {Manifest?.Id} raised while stopping: {ex.Message}");
    }
    finally
    {
      _plugin = null;
      State = PluginState.NotLoaded;
      StatusMessage = null;
    }

    // Dropping the last reference lets the collectible context (and the plugin's assemblies) be
    // collected. WeakReference lets us confirm it actually happened without failing the unload.
    var context = Interlocked.Exchange(ref _loadContext, null);
    if (context is not null)
    {
      var weak = new WeakReference(context);
      context.Unload();
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
      if (weak.IsAlive)
        Log.Debug($"Plugin assembly context for '{Manifest?.Id}' is still reachable and will be collected later.");
    }
  }

  public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() => Require().GetMachineTypes();

  public Task<IMachineProvider> CreateProviderAsync(string machineType, Machine machine, CancellationToken cancellationToken = default)
  {
    var provider = Require().CreateProvider(machineType)
      ?? throw new PluginLoadException(Manifest.Id, $"Plugin does not provide a provider for machine type '{machineType}'.");

    return Task.FromResult(provider);
  }

  public Task<IMachineConfigurationProvider?> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default) =>
    Task.FromResult<IMachineConfigurationProvider?>(Require().CreateConfigurationProvider(machineType));

  public Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(Require().CreateFailureDetectionAnalyzer());

  IOverseerPlugin Require()
  {
    if (_plugin is null || State != PluginState.Running)
      throw new PluginLoadException(Manifest?.Id ?? Path.GetFileName(pluginDirectory), "Plugin is not loaded.");

    return _plugin;
  }

  async Task FailAsync(Exception ex)
  {
    State = PluginState.Faulted;
    StatusMessage = ex.Message;
    Log.Error($"Failed to load plugin from {pluginDirectory}", ex);
    await UnloadAsync();
    State = PluginState.Faulted;
  }

  public async ValueTask DisposeAsync() => await UnloadAsync();
}

/// <summary>
/// Loads a plugin's private dependencies from its own folder while sharing the host's copy of the
/// contract assembly. Sharing the contract is what lets plugin and host pass the same types.
/// </summary>
sealed class PluginAssemblyLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: true)
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginAssemblyLoadContext));

  readonly AssemblyDependencyResolver _resolver = new(pluginPath);

  // Types in these assemblies must be the *same* Type identity in host and plugin, otherwise
  // `is IOverseerPlugin` fails and nothing can be passed across the boundary.
  static readonly string[] SharedAssemblies = ["Overseer.Server.Integration"];

  protected override Assembly? Load(AssemblyName assemblyName)
  {
    if (assemblyName?.Name is null)
      return null;

    if (SharedAssemblies.Contains(assemblyName.Name, StringComparer.OrdinalIgnoreCase))
      return null;

    var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
    if (!string.IsNullOrWhiteSpace(resolved))
      return LoadFromAssemblyPath(resolved);

    var pluginDirectory = Path.GetDirectoryName(pluginPath);
    if (pluginDirectory is not null)
    {
      var candidate = Path.Combine(pluginDirectory, $"{assemblyName.Name}.dll");
      if (File.Exists(candidate))
        return LoadFromAssemblyPath(candidate);
    }

    // Fall back to the default context; this is how shared framework assemblies resolve.
    return null;
  }

  protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
  {
    var resolved = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
    if (!string.IsNullOrWhiteSpace(resolved))
      return LoadUnmanagedDllFromPath(resolved);

    Log.Debug($"Unmanaged library '{unmanagedDllName}' was not resolved for {pluginPath}.");
    return IntPtr.Zero;
  }
}
