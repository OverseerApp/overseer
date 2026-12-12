namespace Overseer.Server.Plugins.Sources;

/// <summary>
/// Where the server discovers and downloads plugins from. Production uses the public GitHub registry;
/// local development can point at a mock plugin server instead.
/// </summary>
public interface IPluginSource
{
  /// <summary>
  /// The curated list of plugins. Entries without a valid id are dropped.
  /// </summary>
  Task<IReadOnlyList<PluginRegistryEntry>> GetRegistryAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// The latest installable release of a plugin, or null when there is none. A release is only
  /// returned when the source can supply its SHA-256 checksum.
  /// </summary>
  Task<PluginRelease?> GetLatestReleaseAsync(PluginRegistryEntry entry, CancellationToken cancellationToken = default);

  /// <summary>
  /// Opens the release package. Implementations refuse URLs that do not belong to the source.
  /// </summary>
  Task<Stream> OpenPackageAsync(PluginRelease release, CancellationToken cancellationToken = default);
}

public sealed record PluginRegistryEntry(
  string Id,
  string Name,
  string? Author,
  string? Description,
  string? License,
  string? GithubRepository,
  string? Contract
);

/// <param name="Sha256">Lowercase hex SHA-256 of the package, supplied by the source, never by the package.</param>
public sealed record PluginRelease(string PluginId, string Version, Uri PackageUrl, string Sha256);
