using System.Collections.Concurrent;
using log4net;
using Overseer.Server.Channels;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Plugins;
using IConfigurationManager = Overseer.Server.Settings.IConfigurationManager;

namespace Overseer.Server.Machines;

public interface IMonitoringService : IAsyncDisposable
{
  Task StartMonitoringAsync(CancellationToken cancellationToken = default);
  Task StopMonitoringAsync(CancellationToken cancellationToken = default);
  Task RestartMonitoringAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Starts and stops machine providers as monitoring is enabled or disabled.
///
/// Every call into a provider is contained: a plugin that throws must degrade that one machine, not
/// abort the monitoring pass or take down the server.
/// </summary>
public sealed class MonitoringService(
  IMachineManager machineManager,
  IConfigurationManager configurationManager,
  MachineProviderManager providerManager,
  IMachineStatusChannel machineStatusChannel
) : IMonitoringService
{
  static readonly ILog Log = LogManager.GetLogger(typeof(MonitoringService));

  readonly ConcurrentDictionary<IMachineProvider, byte> _active = new();

  public async Task StartMonitoringAsync(CancellationToken cancellationToken = default)
  {
    Log.Info("Starting monitoring service");
    var interval = configurationManager.GetApplicationSettings().Interval;

    foreach (var machine in machineManager.GetMachines())
    {
      if (cancellationToken.IsCancellationRequested)
        break;

      if (machine.Disabled)
      {
        Log.Info($"Skipping disabled machine {machine.Name}");
        providerManager.RemoveProvider(machine.Id);
        continue;
      }

      try
      {
        var provider = await providerManager.GetProviderAsync(machine, cancellationToken);
        if (provider is null)
          continue;

        await provider.StartAsync(machine, interval, new ChannelStatusSink(machineStatusChannel), cancellationToken);
        _active.TryAdd(provider, 0);
      }
      catch (Exception ex)
      {
        Log.Error($"Failed to start monitoring for machine {machine.Name}: {ex.Message}", ex);
      }
    }
  }

  public async Task StopMonitoringAsync(CancellationToken cancellationToken = default)
  {
    Log.Info("Stopping monitoring service");

    foreach (var provider in _active.Keys)
    {
      try
      {
        await provider.StopAsync(cancellationToken);
      }
      catch (Exception ex)
      {
        Log.Warn($"Error stopping provider: {ex.Message}");
      }
      finally
      {
        _active.TryRemove(provider, out _);
      }
    }
  }

  public async Task RestartMonitoringAsync(CancellationToken cancellationToken = default)
  {
    Log.Info("Restarting monitoring service");
    await StopMonitoringAsync(cancellationToken);
    await StartMonitoringAsync(cancellationToken);
  }

  public async ValueTask DisposeAsync() => await StopMonitoringAsync();

  /// <summary>
  /// Forwards provider status updates into the status channel. Never throws, so a slow or failed
  /// consumer cannot surface inside a provider's loop.
  /// </summary>
  sealed class ChannelStatusSink(IMachineStatusChannel channel) : IMachineStatusSink
  {
    public async ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
    {
      try
      {
        await channel.WriteAsync(status, cancellationToken);
      }
      catch (Exception ex)
      {
        Log.Error("Failed to publish machine status", ex);
      }
    }
  }
}
