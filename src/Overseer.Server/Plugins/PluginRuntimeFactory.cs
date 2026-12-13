using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Creates the runtime for a plugin directory. Every plugin runs in its own process; the seam exists
/// so tests can substitute a runtime.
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
