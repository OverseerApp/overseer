using System.IO;
using System.Text.Json;
using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Reads and validates <c>plugin.json</c> manifests.
/// </summary>
public static class PluginManifestReader
{
  public const string FileName = "plugin.json";

  static readonly JsonSerializerOptions Options = new()
  {
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
  };

  public static string PathFor(string pluginDirectory) => Path.Combine(pluginDirectory, FileName);

  /// <summary>
  /// Comparison for path containment checks. Linux filesystems are case-sensitive, so a sibling that
  /// differs only by case is a different directory and must not pass a case-insensitive prefix check.
  /// </summary>
  internal static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  /// <summary>
  /// Reads a manifest, returning null when it is missing or unreadable.
  /// </summary>
  public static PluginManifest? TryRead(string pluginDirectory) => TryRead(pluginDirectory, out _);

  /// <summary>
  /// Reads a manifest, returning null when it is missing or unreadable. <paramref name="exists"/>
  /// tells the two apart: a manifest that exists but cannot be read is a broken plugin, not a remnant.
  /// </summary>
  public static PluginManifest? TryRead(string pluginDirectory, out bool exists)
  {
    var path = PathFor(pluginDirectory);
    exists = File.Exists(path);
    if (!exists)
      return null;

    try
    {
      return JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), Options);
    }
    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>
  /// Validates the fields the host needs in order to load a plugin.
  /// </summary>
  public static IReadOnlyList<string> Validate(PluginManifest manifest, string pluginDirectory)
  {
    var errors = new List<string>();

    if (string.IsNullOrWhiteSpace(manifest.Id))
      errors.Add("Manifest is missing 'id'.");

    if (string.IsNullOrWhiteSpace(manifest.Version))
      errors.Add("Manifest is missing 'version'.");

    if (string.IsNullOrWhiteSpace(manifest.Entry))
      errors.Add("Manifest is missing 'entry'.");

    if (string.IsNullOrWhiteSpace(manifest.EntryType))
      errors.Add("Manifest is missing 'entryType'.");

    // The entry must stay inside the plugin directory; a manifest is attacker-controllable input.
    if (!string.IsNullOrWhiteSpace(manifest.Entry))
    {
      var root = Path.GetFullPath(pluginDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      var entry = Path.GetFullPath(Path.Combine(pluginDirectory, manifest.Entry));
      if (!entry.StartsWith(root, PathComparison))
        errors.Add($"Manifest 'entry' resolves outside the plugin directory: {manifest.Entry}");
      else if (!File.Exists(entry))
        errors.Add($"Manifest 'entry' does not exist: {manifest.Entry}");
    }

    if (!manifest.IsCompatibleWith(Version.Parse(PluginContract.Version)))
      errors.Add(
        $"Plugin requires contract {manifest.Contract.Min}"
          + (string.IsNullOrWhiteSpace(manifest.Contract.Max) ? "" : $" - {manifest.Contract.Max}")
          + $", but this Overseer implements {PluginContract.Version}."
      );

    return errors;
  }

  public static void Write(PluginManifest manifest, string pluginDirectory)
  {
    File.WriteAllText(PathFor(pluginDirectory), JsonSerializer.Serialize(manifest, Options));
  }
}
