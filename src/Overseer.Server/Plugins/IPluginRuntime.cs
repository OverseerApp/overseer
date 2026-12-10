using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// A single loaded plugin. Implementations decide <em>where</em> the plugin's code runs; callers
/// above this interface never know or care whether the plugin lives in this process or a child one.
///
/// A runtime owns everything the plugin allocates, so unloading it must release all of it.
/// </summary>
public interface IPluginRuntime : IAsyncDisposable
{
  PluginManifest Manifest { get; }

  PluginState State { get; }

  /// <summary>
  /// Human readable reason for <see cref="State"/> being Faulted or Incompatible.
  /// </summary>
  string? StatusMessage { get; }

  /// <summary>
  /// Loads the plugin and brings it up. Throws <see cref="PluginLoadException"/> when the manifest
  /// is unusable or the plugin fails to start.
  /// </summary>
  Task LoadAsync(CancellationToken cancellationToken = default);

  Task UnloadAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Machine types contributed by this plugin, as reported by the plugin itself.
  /// </summary>
  IReadOnlyList<MachineTypeDescriptor> GetMachineTypes();

  /// <summary>
  /// Creates a provider bound to one machine. The caller owns the returned instance and must dispose it.
  /// </summary>
  Task<IMachineProvider> CreateProviderAsync(string machineType, Machine machine, CancellationToken cancellationToken = default);

  Task<IMachineConfigurationProvider?> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default);

  Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Liveness detail for the UI: whether the plugin's process is alive, restarting, or parked after
  /// repeated crashes. In-process plugins report only their state.
  /// </summary>
  PluginHealth GetHealth() => new(State, StatusMessage, false, 0);
}

/// <summary>
/// Snapshot of a plugin's runtime health, surfaced by <c>GET /api/plugins/{id}/health</c>.
/// </summary>
public sealed record PluginHealth(PluginState State, string? StatusMessage, bool IsParked, int RestartCount);
