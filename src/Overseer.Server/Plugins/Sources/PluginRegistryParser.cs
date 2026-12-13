using System.Text.Json;
using log4net;

namespace Overseer.Server.Plugins.Sources;

static class PluginRegistryParser
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginRegistryParser));

  public static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
  };

  /// <summary>
  /// Parses a registry document, dropping entries that lack a usable id or name and duplicate ids.
  /// </summary>
  public static IReadOnlyList<PluginRegistryEntry> Parse(string json)
  {
    var entries = JsonSerializer.Deserialize<List<PluginRegistryEntry?>>(json, JsonOptions) ?? [];
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var result = new List<PluginRegistryEntry>();

    foreach (var entry in entries)
    {
      if (entry is null)
        continue;

      if (!PluginIdentity.IsValidId(entry.Id) || string.IsNullOrWhiteSpace(entry.Name))
      {
        Log.Warn($"Ignoring plugin registry entry '{entry.Name}' with missing or invalid id '{entry.Id}'.");
        continue;
      }

      if (!seen.Add(entry.Id))
      {
        Log.Warn($"Ignoring duplicate plugin registry entry for id '{entry.Id}'.");
        continue;
      }

      result.Add(entry);
    }

    return result;
  }
}
