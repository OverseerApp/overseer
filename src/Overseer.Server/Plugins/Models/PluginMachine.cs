namespace Overseer.Server.Plugins.Models;

/// <summary>
/// A machine that depends on a plugin, as shown to the user before the plugin is uninstalled.
/// </summary>
public sealed record PluginMachine(int Id, string Name, string MachineType);
