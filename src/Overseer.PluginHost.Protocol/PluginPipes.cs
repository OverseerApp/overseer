using System.IO.Pipes;

namespace Overseer.PluginHost.Protocol;

/// <summary>
/// Named pipe plumbing shared by the server (which owns the pipe server) and the plugin host
/// (which connects to it). Pipe names are unique per plugin instance so several plugins, and several
/// Overseer instances on the same machine, never collide.
///
/// Authentication is done with a per-instance nonce exchanged in the handshake (see
/// <see cref="ReadyNotification"/>), not with an OS ACL, so the transport stays identical on Windows
/// and Linux containers.
/// </summary>
public static class PluginPipes
{
  /// <summary>
  /// Builds a pipe name for one plugin process instance.
  /// </summary>
  public static string CreateName(string pluginId) =>
    $"overseer.plugin.{Sanitize(pluginId)}.{Guid.NewGuid():N}";

  /// <summary>
  /// Creates the server side of the pipe. One instance per plugin process.
  /// </summary>
  public static NamedPipeServerStream CreateServer(string pipeName) =>
    new(
      pipeName,
      PipeDirection.InOut,
      1,
      PipeTransmissionMode.Byte,
      PipeOptions.Asynchronous,
      64 * 1024,
      64 * 1024
    );

  public static NamedPipeClientStream CreateClient(string pipeName) =>
    new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

  static string Sanitize(string value)
  {
    foreach (var invalid in Path.GetInvalidFileNameChars())
      value = value.Replace(invalid, '_');

    return value;
  }
}
