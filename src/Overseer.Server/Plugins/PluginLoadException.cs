namespace Overseer.Server.Plugins;

/// <summary>
/// Raised when a plugin cannot be loaded or fails while running. Surfaced to the UI through
/// <c>PluginsApi</c> rather than allowed to reach a hosted service.
/// </summary>
public class PluginLoadException(string pluginId, string message, Exception? inner = null)
  : Exception($"Plugin '{pluginId}': {message}", inner)
{
  public string PluginId { get; } = pluginId;
}
