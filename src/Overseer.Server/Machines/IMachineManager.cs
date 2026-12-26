using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Machines
{
  public interface IMachineManager
  {
    IDictionary<string, IEnumerable<MachineMetadata>> GetMachineMetadata();
    Task<Machine> CreateMachine(Machine machine);
    Task<Machine?> DeleteMachine(int machineId);
    Task<int> DeleteMachines(IReadOnlyCollection<int> machineIds);
    Machine GetMachine(int id);
    IReadOnlyList<Machine> GetMachines(bool maskSensitiveData = false);
    Task<Machine> UpdateMachine(Machine machine);
    void SortMachines(List<int> sortOrder);
    Task EnableMonitoring(int machineId);
    Task DisableMonitoring(int machineId);
  }
}
