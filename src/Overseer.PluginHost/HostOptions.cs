using System.Diagnostics;

namespace Overseer.PluginHost;

/// <summary>
/// Command line of the plugin host process. Everything here is supplied by the server that launched us.
/// </summary>
sealed record HostOptions(string PipeName, string PluginDirectory, string Nonce, int ParentProcessId)
{
  public string PluginId { get; } = Path.GetFileName(PluginDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

  public static HostOptions? Parse(string[] args)
  {
    string? pipe = null, plugin = null, nonce = null, parent = null;

    for (var i = 0; i < args.Length - 1; i++)
    {
      switch (args[i])
      {
        case "--pipe":
          pipe = args[++i];
          break;
        case "--plugin":
          plugin = args[++i];
          break;
        case "--nonce":
          nonce = args[++i];
          break;
        case "--parent-pid":
          parent = args[++i];
          break;
      }
    }

    if (string.IsNullOrWhiteSpace(pipe) || string.IsNullOrWhiteSpace(plugin) || string.IsNullOrWhiteSpace(nonce))
      return null;

    if (!int.TryParse(parent, out var parentPid) || parentPid <= 0)
      return null;

    if (!Directory.Exists(plugin))
      return null;

    return new HostOptions(pipe, Path.GetFullPath(plugin), nonce, parentPid);
  }
}

/// <summary>
/// Thin wrapper over a <see cref="Process"/> that can be awaited without caring whether the process
/// is still alive when we attach.
/// </summary>
static class ParentProcess
{
  public static Process? Attach(int pid)
  {
    try
    {
      var process = Process.GetProcessById(pid);
      return process.HasExited ? null : process;
    }
    catch (ArgumentException)
    {
      // Already gone; the caller should treat this as "parent exited".
      return null;
    }
  }
}
