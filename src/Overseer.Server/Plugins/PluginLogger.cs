using log4net;
using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Routes plugin log output into the host log with the plugin id attached, so a noisy or misbehaving
/// plugin is attributable without exposing the host logger itself.
/// </summary>
public sealed class PluginLogger(string pluginId) : IPluginLogger
{
  readonly ILog _log = LogManager.GetLogger($"Overseer.Plugin.{pluginId}");

  public void Debug(string message) => _log.Debug(message);

  public void Info(string message) => _log.Info(message);

  public void Warn(string message) => _log.Warn(message);

  public void Error(string message, Exception? exception = null)
  {
    if (exception is null)
      _log.Error(message);
    else
      _log.Error(message, exception);
  }
}
