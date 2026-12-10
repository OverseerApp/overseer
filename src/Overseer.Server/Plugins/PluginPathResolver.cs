namespace Overseer.Server.Plugins;

/// <summary>
/// Resolves where plugins are installed and where they may write.
/// </summary>
public sealed class PluginPathResolver : IPluginDataPathProvider
{
  readonly string _root;
  readonly string _dataRoot;

  public PluginPathResolver()
    : this(PluginUtilities.GetPluginsPath(), Path.Combine(PluginUtilities.GetPluginsPath(), ".data")) { }

  public PluginPathResolver(string root, string dataRoot)
  {
    _root = root;
    _dataRoot = dataRoot;
  }

  public string Root => _root;

  public string[] PluginDirectories() => Directory.Exists(_root) ? Directory.GetDirectories(_root) : [];

  public string For(string pluginId)
  {
    var path = Path.Combine(_dataRoot, Sanitize(pluginId));
    Directory.CreateDirectory(path);
    return path;
  }

  public string InstallDirectory(string pluginId) => Path.Combine(_root, Sanitize(pluginId));

  static string Sanitize(string value)
  {
    foreach (var invalid in Path.GetInvalidFileNameChars())
      value = value.Replace(invalid, '_');

    return value;
  }
}
