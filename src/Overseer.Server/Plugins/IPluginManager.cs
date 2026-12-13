using Overseer.Server.Plugins.Models;

namespace Overseer.Server.Plugins;

public interface IPluginManager
{
  Task<IEnumerable<PluginRegistryItem>> GetRegistryItems();
  IEnumerable<PluginRegistryItem> GetInstalledPlugins();

  /// <summary>
  /// Installs or updates a plugin to the latest release offered by the plugin source. The package
  /// location and checksum are resolved on the server; nothing about the package is taken from the caller.
  /// </summary>
  Task<bool> InstallPlugin(string pluginId);

  /// <summary>
  /// Uninstalls a plugin and removes every machine that depends on it.
  /// </summary>
  Task<bool> UninstallPlugin(string pluginId);
  Task<bool> RestartPlugin(string pluginId);

  /// <summary>
  /// Machines that would be removed if the plugin were uninstalled.
  /// </summary>
  IReadOnlyList<PluginMachine> GetMachinesUsingPlugin(string pluginId);
}
