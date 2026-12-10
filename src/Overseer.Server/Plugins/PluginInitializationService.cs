using log4net;
using Overseer.Server.Machines;

namespace Overseer.Server.Plugins;

/// <summary>
/// Loads installed plugins during startup, before monitoring begins.
///
/// Loading happens here rather than during service registration so that a broken plugin is reported
/// as a faulted plugin instead of taking down startup.
/// </summary>
public class PluginInitializationService(PluginRuntimeManager runtimeManager, IMonitoringService monitoringService) : IHostedService
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginInitializationService));

  public async Task StartAsync(CancellationToken cancellationToken)
  {
    try
    {
      await runtimeManager.InitializeAsync(cancellationToken);
    }
    catch (Exception ex)
    {
      Log.Error("Plugin initialization failed; Overseer will continue without the affected plugins.", ex);
    }

    // Monitoring needs providers, which need loaded plugins, so it starts here rather than in Program.
    await monitoringService.StartMonitoringAsync(cancellationToken);
  }

  public async Task StopAsync(CancellationToken cancellationToken) => await monitoringService.StopMonitoringAsync(cancellationToken);
}
