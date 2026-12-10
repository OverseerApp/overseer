using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Builds the <see cref="IPluginContext"/> handed to a plugin. Exists so the runtime does not need
/// to reach into the service provider, and so the out-of-process host can supply a marshalling
/// context through the same seam.
/// </summary>
public interface IPluginContextProvider
{
  IPluginContext CreateContext(PluginManifest manifest);
}
