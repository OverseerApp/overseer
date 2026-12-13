namespace Overseer.Server.Plugins;

/// <summary>
/// Per-plugin writable directory, kept outside the install directory so updates can replace it wholesale.
/// </summary>
public interface IPluginDataPathProvider
{
  string For(string pluginId);
}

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

  /// <summary>
  /// Scratch space for downloads and extraction. It lives under the plugins root so the final move
  /// into place never crosses volumes (the root is a mounted volume in containers).
  /// </summary>
  public string StagingRoot => Path.Combine(_root, ".staging");

  /// <summary>
  /// Installed plugin directories. Dot-prefixed directories (plugin data, staging) are server-owned
  /// and never plugins; plugin ids cannot start with a dot.
  /// </summary>
  public string[] PluginDirectories() =>
    Directory.Exists(_root) ? [.. Directory.GetDirectories(_root).Where(d => !Path.GetFileName(d).StartsWith('.'))] : [];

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
