using System.Reflection;
using System.Runtime.Loader;
using Overseer.Server.Integration;

namespace Overseer.PluginHost;

/// <summary>
/// Loads a plugin assembly in a collectible context and creates its entry point.
///
/// The contract assembly must come from the default context so <c>is IOverseerPlugin</c> succeeds
/// across the boundary; everything else the plugin brings along is resolved from its own directory.
/// </summary>
sealed class PluginAssemblyLoadContext(string entryAssemblyPath, Assembly sharedContractAssembly) : AssemblyLoadContext(string.Empty, isCollectible: true)
{
  readonly AssemblyName _contractName = sharedContractAssembly.GetName();

  readonly AssemblyDependencyResolver _resolver = new(entryAssemblyPath);

  readonly Dictionary<string, Assembly> _loaded = new(StringComparer.OrdinalIgnoreCase);

  protected override Assembly? Load(AssemblyName assemblyName)
  {
    // The contract must be shared with the host so interface identity matches.
    if (assemblyName.Name == _contractName.Name)
      return sharedContractAssembly;

    if (_loaded.TryGetValue(assemblyName.Name!, out var cached))
      return cached;

    var path = _resolver.ResolveAssemblyToPath(assemblyName);
    if (path is null)
      return null;

    var assembly = LoadFromAssemblyPath(path);
    _loaded[assemblyName.Name!] = assembly;
    return assembly;
  }

  // Native libraries shipped under runtimes/<rid>/native (ONNX Runtime, Emgu.CV) are not on the
  // host's probing paths, so they are resolved from the plugin's deps.json as well.
  protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
  {
    var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
    return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
  }
}

static class PluginLoader
{
  public static IOverseerPlugin Create(string pluginDirectory, PluginManifest manifest)
  {
    var entryPath = Path.Combine(pluginDirectory, manifest.Entry);
    if (!File.Exists(entryPath))
      throw new FileNotFoundException($"Entry assembly '{manifest.Entry}' was not found in the plugin directory.");

    var context = new PluginAssemblyLoadContext(entryPath, typeof(IOverseerPlugin).Assembly);
    var assembly = context.LoadFromAssemblyPath(entryPath);

    var entryType = assembly.GetType(manifest.EntryType, throwOnError: false)
      ?? throw new TypeLoadException($"Entry type '{manifest.EntryType}' was not found in '{manifest.Entry}'.");

    if (!typeof(IOverseerPlugin).IsAssignableFrom(entryType))
      throw new TypeLoadException($"'{manifest.EntryType}' does not implement {nameof(IOverseerPlugin)}.");

    return (IOverseerPlugin)Activator.CreateInstance(entryType)!;
  }
}
