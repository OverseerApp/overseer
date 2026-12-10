using System.Collections.Concurrent;
using log4net;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Plugins;

/// <summary>
/// Owns every loaded plugin and is the only place the rest of the server talks to plugins through.
///
/// Responsibilities: discover installed plugins, load/unload them (hot swap), keep the
/// machine-type-to-plugin map current, and hand out providers. Nothing above this interface touches
/// plugin assemblies or plugin types.
/// </summary>
public sealed class PluginRuntimeManager(PluginPathResolver paths, IPluginContextProvider contextProvider) : IAsyncDisposable
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginRuntimeManager));

  readonly ConcurrentDictionary<string, IPluginRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
  readonly SemaphoreSlim _loadGate = new(1, 1);

  /// <summary>
  /// machineType -> pluginId, rebuilt whenever a plugin is loaded or unloaded.
  /// </summary>
  ConcurrentDictionary<string, string> _machineTypeIndex = new(StringComparer.OrdinalIgnoreCase);

  public IReadOnlyCollection<IPluginRuntime> Runtimes => [.. _runtimes.Values];

  /// <summary>
  /// Discovers and loads every installed plugin. A plugin that fails to load is recorded as
  /// Faulted/Incompatible and does not prevent the others from loading.
  /// </summary>
  public async Task InitializeAsync(CancellationToken cancellationToken = default)
  {
    var directories = paths.PluginDirectories();
    Log.Info($"Discovering plugins in {paths.Root} ({directories.Length} candidate directories)");

    foreach (var directory in directories)
    {
      var manifest = PluginManifestReader.TryRead(directory);

      // A directory with no manifest is not a plugin, or is the remnant of an interrupted uninstall.
      if (manifest is null)
      {
        Log.Warn($"Removing plugin directory without a manifest: {directory}");
        TryDelete(directory);
        continue;
      }

      await LoadDirectoryAsync(directory, cancellationToken);
    }

    RebuildMachineTypeIndex();
  }

  /// <summary>
  /// Loads a single plugin directory and makes its machine types available. Used by install and by
  /// re-enabling a plugin, so neither needs a restart.
  /// </summary>
  public async Task<IPluginRuntime> LoadDirectoryAsync(string directory, CancellationToken cancellationToken = default)
  {
    await _loadGate.WaitAsync(cancellationToken);
    try
    {
      var manifest = PluginManifestReader.TryRead(directory);
      var key = manifest?.Id ?? Path.GetFileName(directory);

      if (_runtimes.TryGetValue(key, out var existing) && existing.State == PluginState.Running)
        return existing;

      var runtime = CreateRuntime(directory);
      try
      {
        await runtime.LoadAsync(cancellationToken);
      }
      catch (PluginLoadException)
      {
        // Keep the runtime so the UI can show why it failed instead of silently dropping it.
        _runtimes[key] = runtime;
        throw;
      }

      _runtimes[key] = runtime;
      RebuildMachineTypeIndex();
      return runtime;
    }
    finally
    {
      _loadGate.Release();
    }
  }

  /// <summary>
  /// Unloads a plugin and removes its machine types from the index.
  /// </summary>
  public async Task<bool> UnloadAsync(string pluginId, CancellationToken cancellationToken = default)
  {
    await _loadGate.WaitAsync(cancellationToken);
    try
    {
      if (!_runtimes.TryRemove(pluginId, out var runtime))
        return false;

      await runtime.UnloadAsync(cancellationToken);
      RebuildMachineTypeIndex();
      Log.Info($"Unloaded plugin {pluginId}");
      return true;
    }
    finally
    {
      _loadGate.Release();
    }
  }

  public IPluginRuntime? Find(string pluginId) => _runtimes.GetValueOrDefault(pluginId);

  public IPluginRuntime? FindByMachineType(string machineType) =>
    _machineTypeIndex.TryGetValue(machineType, out var pluginId) ? _runtimes.GetValueOrDefault(pluginId) : null;

  /// <summary>
  /// Machine type metadata for the client, keyed by machine type.
  /// </summary>
  public IDictionary<string, IEnumerable<MachineMetadata>> GetMachineMetadata()
  {
    var result = new Dictionary<string, IEnumerable<MachineMetadata>>(StringComparer.OrdinalIgnoreCase);

    foreach (var descriptor in MachineTypeDescriptors())
      result[descriptor.Name] = [.. descriptor.Properties.Select(ToMetadata)];

    return result;
  }

  public IEnumerable<MachineTypeDescriptor> MachineTypeDescriptors()
  {
    foreach (var runtime in _runtimes.Values.Where(r => r.State == PluginState.Running))
    {
      IReadOnlyList<MachineTypeDescriptor> descriptors;
      try
      {
        descriptors = runtime.GetMachineTypes();
      }
      catch (Exception ex)
      {
        Log.Error($"Plugin {runtime.Manifest.Id} failed to describe its machine types", ex);
        continue;
      }

      foreach (var descriptor in descriptors)
        yield return descriptor;
    }
  }

  public async Task<IMachineProvider> CreateProviderAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(machine.MachineType))
      throw new InvalidOperationException("Machine type must be specified");

    var runtime = FindByMachineType(machine.MachineType)
      ?? throw new InvalidOperationException($"No plugin provides machine type '{machine.MachineType}'.");

    return await runtime.CreateProviderAsync(machine.MachineType, machine, cancellationToken);
  }

  public async Task<IMachineConfigurationProvider> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default)
  {
    var runtime = FindByMachineType(machineType)
      ?? throw new InvalidOperationException($"No plugin provides machine type '{machineType}'.");

    return await runtime.CreateConfigurationProviderAsync(machineType, cancellationToken)
      ?? throw new InvalidOperationException($"No configuration provider found for machine type {machineType}");
  }

  public async Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default)
  {
    foreach (var runtime in _runtimes.Values.Where(r => r.State == PluginState.Running))
    {
      try
      {
        var analyzer = await runtime.CreateFailureDetectionAnalyzerAsync(cancellationToken);
        if (analyzer is not null)
          return analyzer;
      }
      catch (Exception ex)
      {
        Log.Error($"Plugin {runtime.Manifest.Id} failed to provide a failure detection analyzer", ex);
      }
    }

    return null;
  }

  public bool ProvidesMachineType(string machineType) => _machineTypeIndex.ContainsKey(machineType);

  IPluginRuntime CreateRuntime(string directory) => new InProcessPluginRuntime(directory, contextProvider);

  void RebuildMachineTypeIndex()
  {
    var index = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    foreach (var runtime in _runtimes.Values.Where(r => r.State == PluginState.Running))
    {
      try
      {
        foreach (var descriptor in runtime.GetMachineTypes())
        {
          if (index.TryGetValue(descriptor.Name, out var existing))
          {
            Log.Warn(
              $"Machine type '{descriptor.Name}' is provided by both '{existing}' and '{runtime.Manifest.Id}'. Keeping '{existing}'; uninstall or disable one of them."
            );
            continue;
          }

          index[descriptor.Name] = runtime.Manifest.Id;
        }
      }
      catch (Exception ex)
      {
        Log.Error($"Plugin {runtime.Manifest.Id} failed to describe its machine types", ex);
      }
    }

    _machineTypeIndex = index;
  }

  static MachineMetadata ToMetadata(MachinePropertyDescriptor property) =>
    new()
    {
      PropertyName = property.PropertyName,
      DisplayName = property.DisplayName,
      DisplayType = property.DisplayType,
      Description = property.Description,
      IsRequired = property.IsRequired,
      IsSensitive = property.IsSensitive,
      IsIgnored = property.IsIgnored,
    };

  static void TryDelete(string directory)
  {
    try
    {
      Directory.Delete(directory, true);
    }
    catch (Exception ex)
    {
      Log.Warn($"Could not remove plugin directory {directory}: {ex.Message}");
    }
  }

  public async ValueTask DisposeAsync()
  {
    foreach (var runtime in _runtimes.Values)
    {
      try
      {
        await runtime.UnloadAsync();
      }
      catch (Exception ex)
      {
        Log.Warn($"Error unloading plugin {runtime.Manifest?.Id} during shutdown: {ex.Message}");
      }
    }

    _runtimes.Clear();
  }
}
