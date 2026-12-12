namespace Overseer.Server.Plugins.Models;

/// <summary>
/// A plugin as seen by the registry and the client.
/// </summary>
/// <param name="Id">Stable plugin id, matching the <c>id</c> in the plugin's manifest. Used for install, uninstall and restart.</param>
/// <param name="Version">Latest version available from the plugin source, null when the source has none.</param>
/// <param name="IsAvailableInRegistry">False for installed plugins the source no longer offers.</param>
/// <param name="Sha256">Checksum of the latest package, supplied by the plugin source. Never trusted from a package.</param>
/// <param name="Contract">Contract range the plugin declares, used to explain incompatibility to the user.</param>
/// <param name="State">Runtime state of the installed plugin, null when not installed.</param>
/// <param name="StatusMessage">Why the plugin is faulted or incompatible, when it is.</param>
public record PluginRegistryItem(
  string Id,
  string Name,
  string Author,
  string Description,
  string GithubRepository,
  string License,
  string? Version,
  bool? IsInstalled,
  string? InstalledVersion,
  bool? IsUpdateAvailable,
  bool? IsAvailableInRegistry,
  string? Sha256 = null,
  string? Contract = null,
  PluginState? State = null,
  string? StatusMessage = null
);
