using System.Collections.Concurrent;
using log4net;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;
using Overseer.Server.Plugins;

namespace Overseer.Server.Machines;

/// <summary>
/// Resolves and caches machine providers through the plugin runtime manager.
///
/// Providers are created per machine and cached for as long as that machine is monitored. All plugin
/// interaction goes through <see cref="PluginRuntimeManager"/>, so this class never touches plugin
/// types or assemblies directly.
/// </summary>
public class MachineProviderManager(PluginRuntimeManager pluginRuntimeManager) : IAsyncDisposable
{
  static readonly ILog Log = LogManager.GetLogger(typeof(MachineProviderManager));

  readonly ConcurrentDictionary<int, (string MachineType, IMachineProvider Provider)> _providerCache = new();

  public IDictionary<string, IEnumerable<MachineMetadata>> GetMachineMetadata() => pluginRuntimeManager.GetMachineMetadata();

  public async Task<Machine> ConfigureMachine(Machine machine)
  {
    if (string.IsNullOrWhiteSpace(machine.MachineType))
      throw new InvalidOperationException("Machine type must be specified");

    var configProvider = await pluginRuntimeManager.CreateConfigurationProviderAsync(machine.MachineType);
    return await configProvider.ConfigureAsync(machine);
  }

  public async Task<IMachineProvider?> GetProviderAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(machine.MachineType))
      throw new InvalidOperationException("Machine type must be specified");

    if (_providerCache.TryGetValue(machine.Id, out var cached))
      return cached.Provider;

    try
    {
      var provider = await pluginRuntimeManager.CreateProviderAsync(machine, cancellationToken);
      return _providerCache.GetOrAdd(machine.Id, (machine.MachineType, provider)).Provider;
    }
    catch (Exception ex)
    {
      Log.Error($"Error creating provider for machine {machine.Id} of type {machine.MachineType}", ex);
      return null;
    }
  }

  public IEnumerable<IMachineProvider> GetProviders() => _providerCache.Values.Select(c => c.Provider);

  public void RemoveProvider(int machineId)
  {
    if (!_providerCache.TryRemove(machineId, out var cached))
      return;

    _ = StopQuietlyAsync(cached.Provider, machineId);
  }

  /// <summary>
  /// Drops the providers for the given machine types so the next monitoring pass creates them from
  /// the plugin as it is now, after it was installed, updated, restarted or removed.
  /// </summary>
  public void RemoveProviders(IEnumerable<string> machineTypes)
  {
    var types = new HashSet<string>(machineTypes, StringComparer.OrdinalIgnoreCase);
    foreach (var (machineId, cached) in _providerCache)
    {
      if (types.Contains(cached.MachineType))
        RemoveProvider(machineId);
    }
  }

  async Task StopQuietlyAsync(IMachineProvider provider, int machineId)
  {
    try
    {
      await provider.StopAsync();
      await provider.DisposeAsync();
    }
    catch (Exception ex)
    {
      Log.Warn($"Error stopping provider for machine {machineId}: {ex.Message}");
    }
  }

  public async ValueTask DisposeAsync()
  {
    foreach (var (_, provider) in _providerCache.Values)
    {
      try
      {
        await provider.StopAsync();
        await provider.DisposeAsync();
      }
      catch (Exception ex)
      {
        Log.Warn($"Error stopping provider during shutdown: {ex.Message}");
      }
    }

    _providerCache.Clear();
  }
}
