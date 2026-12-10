using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Decides how a plugin directory is hosted. The default gives every plugin its own process; the
/// in-process runtime remains available for tests and for hosts that cannot spawn processes.
/// </summary>
public interface IPluginRuntimeFactory
{
  IPluginRuntime Create(string pluginDirectory);
}

/// <summary>
/// Runs each plugin in a dedicated <c>Overseer.PluginHost</c> process over a named pipe.
/// </summary>
public sealed class OutOfProcessPluginRuntimeFactory(
  IPluginDataPathProvider dataPaths,
  ICertificateExceptionNotifier certificateNotifier
) : IPluginRuntimeFactory
{
  public IPluginRuntime Create(string pluginDirectory)
  {
    var manifest = PluginManifestReader.TryRead(pluginDirectory);
    var settings = new FilePluginSettingsStore(dataPaths.For(manifest?.Id ?? Path.GetFileName(pluginDirectory)));

    return new OutOfProcessPluginRuntime(pluginDirectory, settings, certificateNotifier);
  }
}

/// <summary>
/// Loads plugin assemblies into the server process. Fastest, but a crash takes the server down with it.
/// </summary>
public sealed class InProcessPluginRuntimeFactory(IPluginContextProvider contextProvider) : IPluginRuntimeFactory
{
  public IPluginRuntime Create(string pluginDirectory) => new InProcessPluginRuntime(pluginDirectory, contextProvider);
}
