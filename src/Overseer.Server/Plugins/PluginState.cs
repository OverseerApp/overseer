using System.Text.Json.Serialization;

namespace Overseer.Server.Plugins;

/// <summary>
/// Lifecycle state of a loaded plugin.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PluginState>))]
public enum PluginState
{
  /// <summary>
  /// Present on disk but not loaded.
  /// </summary>
  NotLoaded,

  /// <summary>
  /// Loaded and serving requests.
  /// </summary>
  Running,

  /// <summary>
  /// The manifest was rejected: malformed, or the contract range does not include the host.
  /// </summary>
  Incompatible,

  /// <summary>
  /// Loading or startup threw. The plugin is quarantined until restarted.
  /// </summary>
  Faulted,

  /// <summary>
  /// The plugin process died and is being restarted with backoff, or has exhausted its retries.
  /// </summary>
  Degraded,

  /// <summary>
  /// Uninstall was requested; the plugin will be removed once its process has exited.
  /// </summary>
  PendingRemoval,
}
