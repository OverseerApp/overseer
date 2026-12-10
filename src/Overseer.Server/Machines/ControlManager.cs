using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Machines;

public class ControlManager(IMachineManager machineManager, MachineProviderManager machineProviderManager) : IControlManager
{
  public Task Pause(int machineId) => Execute(machineId, static p => p.PauseJobAsync());

  public Task Resume(int machineId) => Execute(machineId, static p => p.ResumeJobAsync());

  public Task Cancel(int machineId) => Execute(machineId, static p => p.CancelJobAsync());

  async Task Execute(int machineId, Func<IMachineProvider, ValueTask> action)
  {
    var provider = await machineProviderManager.GetProviderAsync(machineManager.GetMachine(machineId));
    if (provider != null)
    {
      await action(provider);
    }
  }
}
