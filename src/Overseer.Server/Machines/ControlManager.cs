using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Machines;

public class ControlManager(IMachineManager machineManager, MachineProviderManager machineProviderManager) : IControlManager
{
  public Task Pause(int machineId) => Execute(machineId, static p => p.PauseJobAsync());

  public Task Resume(int machineId) => Execute(machineId, static p => p.ResumeJobAsync());

  public Task Cancel(int machineId) => Execute(machineId, static p => p.CancelJobAsync());

  async Task Execute(int machineId, Func<IMachineProvider, ValueTask> action)
  {
    var machine = machineManager.GetMachine(machineId) ?? throw new OverseerException("machine_not_found");
    var provider = await machineProviderManager.GetProviderAsync(machine) ?? throw new OverseerException("machine_provider_unavailable");
    await action(provider);
  }
}
