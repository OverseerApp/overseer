using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Overseer.Server.Integration;
using Overseer.Server.Plugins;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// Covers <see cref="PluginLoader"/> directly, in process, so the assembly-load behaviour is observed
/// without a host process in the way.
/// </summary>
public class PluginLoaderTests
{
  static readonly string TestPluginDirectory = Path.Combine(AppContext.BaseDirectory, "test-plugins", "test-plugin");

  [Fact]
  public void ThePluginContextSurvivesGarbageCollection()
  {
    // Only a weak handle is kept, because the bug only shows when nothing strong is left. The host
    // keeps the plugin instance alive, and an instance does not by itself keep its context alive.
    var contextRef = LoadPluginAndForgetTheContext();

    for (var i = 0; i < 3; i++)
    {
      GC.Collect();
      GC.WaitForPendingFinalizers();
    }

    Assert.True(contextRef.TryGetTarget(out var context), "The plugin's AssemblyLoadContext was collected.");
    Assert.True(context!.IsCollectible);

    // Still alive means still usable: resolving through it must not throw the
    // "AssemblyLoadContext is unloading or was already unloaded" the plugin used to hit.
    var reloaded = context.LoadFromAssemblyPath(Path.Combine(TestPluginDirectory, "TestPlugin.dll"));
    Assert.Equal("TestPlugin", reloaded.GetName().Name);
  }

  /// <summary>
  /// Loads the test plugin the way the host does and hands back only a weak handle, so no local
  /// keeps the plugin's context reachable once this method returns.
  /// </summary>
  [MethodImpl(MethodImplOptions.NoInlining)]
  static WeakReference<AssemblyLoadContext> LoadPluginAndForgetTheContext()
  {
    var plugin = PluginLoader.Create(TestPluginDirectory, LoadManifest());
    var context = AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly)!;

    Assert.NotNull(plugin);
    Assert.True(context.IsCollectible);

    return new WeakReference<AssemblyLoadContext>(context);
  }

  static PluginManifest LoadManifest() => PluginManifestReader.TryRead(TestPluginDirectory)!;
}
