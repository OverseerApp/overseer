using Overseer.Server.Data;
using Overseer.Server.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Users;

public class AuthorizationManager(IUserManager userManager, IMachineManager machineManager) : IAuthorizationManager
{
  public InitializationStatus GetInitializationStatus()
  {
    var users = userManager.GetUsers();
    var adminCount = users.Count(u => u.AccessLevel == AccessLevel.Administrator);
    if (adminCount == 0)
    {
      return new() { State = InitializationState.Admin };
    }

    // Once machines exist the installation is set up; a plugin that is restarting, parked or
    // incompatible must not push users back into the setup flow.
    if (machineManager.GetMachines().Count > 0)
    {
      return new() { State = InitializationState.Initialized };
    }

    var machineTypes = machineManager.GetMachineMetadata();
    if (machineTypes.Count == 0)
    {
      return new() { State = InitializationState.Plugins };
    }

    return new() { State = InitializationState.Machines };
  }
}
