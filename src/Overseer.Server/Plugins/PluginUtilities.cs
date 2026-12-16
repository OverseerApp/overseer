using System.Reflection;
using log4net;

namespace Overseer.Server.Plugins;

public static class PluginUtilities
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginUtilities));

  public static string GetPluginsPath()
  {
    // In a container the install directory sits next to read-only assemblies, so the plugins
    // directory is pointed at the persistent volume instead.
    var configured = Environment.GetEnvironmentVariable("OVERSEER_PLUGINS_PATH");
    if (!string.IsNullOrWhiteSpace(configured))
      return configured;

    var executingAssembly = Assembly.GetExecutingAssembly();
    var basePath = Path.GetDirectoryName(executingAssembly.Location);
    if (basePath == null)
    {
      Log.Error("Failed to determine executing assembly path.");
      return string.Empty;
    }

    return Path.Combine(basePath, "Plugins");
  }
}
