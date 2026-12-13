using Overseer.Server.Models;

namespace Overseer.Server.System
{
  public interface ISystemManager
  {
    /// <summary>
    /// Checks GitHub releases for a newer version of Overseer. Overseer runs as a container image, so
    /// this only reports what is available; applying an update means pulling a new image, which the
    /// server cannot do to itself.
    /// </summary>
    Task<UpdateInfo> CheckForUpdates();
  }
}
