using System.Text.Json;
using Overseer.Server.Channels;
using Overseer.Server.Data;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Machines;

public class MachineManager(IDataContext context, MachineProviderManager machineProviderManager, IRestartMonitoringChannel restartMonitoringChannel)
  : IMachineManager
{
  readonly IRepository<Machine> _machines = context.Repository<Machine>();
  readonly MachineProviderManager _machineProviderManager = machineProviderManager;

  public Machine GetMachine(int id)
  {
    return _machines.GetById(id);
  }

  public IReadOnlyList<Machine> GetMachines(bool maskSensitiveData = false)
  {
    var machines = _machines.GetAll().ToList();
    if (!maskSensitiveData)
      return machines;

    var allMetadata = _machineProviderManager.GetMachineMetadata();
    return
    [
      .. machines.Select(m =>
      {
        if (string.IsNullOrWhiteSpace(m.MachineType))
          return m;

        // Without metadata (plugin faulted, restarting or incompatible) sensitivity is unknown, so every value is masked.
        var machineMetadata = allMetadata.TryGetValue(m.MachineType, out var typeMetadata)
          ? typeMetadata.ToDictionary(md => md.PropertyName, md => md)
          : null;
        var masked = new MachinePropertyBag();
        foreach (var p in m.Properties)
        {
          if (machineMetadata is null || (machineMetadata.TryGetValue(p.Key, out var metadata) && metadata.IsSensitive))
          {
            var value = RawText(p.Value);
            masked[p.Key] = JsonSerializer.SerializeToElement(new string('*', value.Length));
          }
          else
          {
            masked[p.Key] = p.Value;
          }
        }
        m.Properties = masked;

        return m;
      }),
    ];
  }

  public async Task<Machine> CreateMachine(Machine machine)
  {
    //load any default configuration that will be retrieved from the machine.
    var configuredMachine = await _machineProviderManager.ConfigureMachine(machine);

    //The new machine will be added to the end of the list
    configuredMachine.SortIndex = _machines.Count() + 1;

    //if the configuration is updated with data from the machine then store the configuration.
    _machines.Create(configuredMachine);
    await restartMonitoringChannel.Dispatch();

    return configuredMachine;
  }

  public async Task<Machine> UpdateMachine(Machine machine)
  {
    var existingMachine = GetMachine(machine.Id) ?? throw new OverseerException("machine_not_found");

    var allMetadata = _machineProviderManager.GetMachineMetadata();
    if (!allMetadata.TryGetValue(existingMachine.MachineType!, out var typeMetadata))
      throw new OverseerException("machine_provider_unavailable");

    var machineMetadata = typeMetadata.ToDictionary(md => md.PropertyName, md => md);

    // if any of the sensitive properties contains *s then we should keep the existing value instead of updating it with the masked value
    var preserved = new MachinePropertyBag();
    foreach (var p in machine.Properties)
    {
      if (
        machineMetadata.TryGetValue(p.Key, out var metadata)
        && metadata.IsSensitive
        && p.Value.ValueKind == JsonValueKind.String
        && p.Value.GetString()?.All(c => c == '*') == true
        && existingMachine.Properties.TryGetValue(p.Key, out var existingValue)
      )
      {
        preserved[p.Key] = existingValue;
      }
      else
      {
        preserved[p.Key] = p.Value;
      }
    }
    machine.Properties = preserved;

    var configuredMachine = await _machineProviderManager.ConfigureMachine(machine);
    _machines.Update(configuredMachine);

    await restartMonitoringChannel.Dispatch();
    return configuredMachine;
  }

  public Machine? DeleteMachine(int machineId)
  {
    var machine = GetMachine(machineId);
    if (machine == null)
      return null;

    _machines.Delete(machineId);
    return machine;
  }

  public void SortMachines(List<int> sortOrder)
  {
    var machines = _machines.GetAll().ToList();
    machines.ForEach(m => m.SortIndex = sortOrder.IndexOf(m.Id));

    _machines.Update(machines);
  }

  public IDictionary<string, IEnumerable<MachineMetadata>> GetMachineMetadata()
  {
    return _machineProviderManager.GetMachineMetadata();
  }

  /// <summary>
  /// Best-effort display text for a stored property value, used when masking sensitive values.
  /// </summary>
  static string RawText(JsonElement value) => value.ValueKind switch
  {
    JsonValueKind.String => value.GetString() ?? string.Empty,
    JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
    _ => value.GetRawText(),
  };

  public async Task EnableMonitoring(int machineId)
  {
    var machine = GetMachine(machineId);
    if (machine == null)
      return;

    machine.Disabled = false;
    _machines.Update(machine);
    await restartMonitoringChannel.Dispatch();
  }

  public async Task DisableMonitoring(int machineId)
  {
    var machine = GetMachine(machineId);
    if (machine == null)
      return;

    machine.Disabled = true;
    _machines.Update(machine);
    await restartMonitoringChannel.Dispatch();
  }
}
