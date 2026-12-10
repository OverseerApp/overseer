namespace Overseer.Server.Plugins.Models;

/// <summary>
/// A plugin as seen by the registry and the client.
/// </summary>
/// <param name="Sha256">Checksum of the published package, supplied by the registry. Never trusted from a package.</param>
/// <param name="Contract">Contract range the plugin declares, used to explain incompatibility to the user.</param>
/// <param name="State">Runtime state of the installed plugin, null when not installed.</param>
/// <param name="StatusMessage">Why the plugin is faulted or incompatible, when it is.</param>
public record PluginRegistryItem(
  string Name,
  string Author,
  string Description,
  string GithubRepository,
  string License,
  string? Version,
  string? DownloadUrl,
  bool? IsInstalled,
  string? InstalledVersion,
  bool? IsUpdateAvailable,
  bool? IsAvailableInRegistry,
  string? Sha256 = null,
  string? Contract = null,
  PluginState? State = null,
  string? StatusMessage = null
);
