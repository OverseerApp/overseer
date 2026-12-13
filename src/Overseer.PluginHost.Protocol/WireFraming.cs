using System.Buffers;
using System.Text;

namespace Overseer.PluginHost.Protocol;

/// <summary>
/// LSP style <c>Content-Length</c> framing: a header block terminated by a blank line followed by
/// exactly that many bytes of UTF-8 JSON. Framing keeps messages whole without needing a delimiter
/// that could appear inside a payload.
/// </summary>
public static class WireFraming
{
  const int MaxFrameBytes = 64 * 1024 * 1024;

  static readonly byte[] HeaderSeparator = "\r\n\r\n"u8.ToArray();

  public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
    await stream.WriteAsync(header, cancellationToken);
    await stream.WriteAsync(payload, cancellationToken);
    await stream.FlushAsync(cancellationToken);
  }

  public static Task WriteTextAsync(Stream stream, string json, CancellationToken cancellationToken) =>
    WriteAsync(stream, Encoding.UTF8.GetBytes(json), cancellationToken);

  /// <summary>
  /// Reads the next frame, or returns null at a clean end of stream.
  /// </summary>
  public static async Task<string?> ReadAsync(Stream stream, CancellationToken cancellationToken)
  {
    var length = await ReadContentLengthAsync(stream, cancellationToken);
    if (length is null)
      return null;

    var buffer = ArrayPool<byte>.Shared.Rent(length.Value);
    try
    {
      var memory = buffer.AsMemory(0, length.Value);
      await stream.ReadExactlyAsync(memory, cancellationToken);
      return Encoding.UTF8.GetString(memory.Span);
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  static async Task<int?> ReadContentLengthAsync(Stream stream, CancellationToken cancellationToken)
  {
    var header = new List<byte>(64);
    var one = new byte[1];

    while (true)
    {
      var read = await stream.ReadAsync(one, cancellationToken);
      if (read == 0)
        return null;

      header.Add(one[0]);

      if (header.Count >= 4 && EndsOnBlankLine(header))
        break;

      if (header.Count > 8 * 1024)
        throw new WireProtocolException("Header block exceeded the maximum size.");
    }

    return ParseContentLength(header);
  }

  static bool EndsOnBlankLine(List<byte> header)
  {
    var offset = header.Count - HeaderSeparator.Length;
    for (var i = 0; i < HeaderSeparator.Length; i++)
    {
      if (header[offset + i] != HeaderSeparator[i])
        return false;
    }

    return true;
  }

  static int ParseContentLength(List<byte> header)
  {
    var text = Encoding.ASCII.GetString(header.Take(header.Count - HeaderSeparator.Length).ToArray());

    foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
    {
      var separator = line.IndexOf(':');
      if (separator <= 0)
        continue;

      if (!line.AsSpan(0, separator).Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        continue;

      var value = line.AsSpan(separator + 1).Trim();
      if (!int.TryParse(value, out var length) || length <= 0 || length > MaxFrameBytes)
        throw new WireProtocolException($"Invalid Content-Length header '{line}'.");

      return length;
    }

    throw new WireProtocolException("Frame is missing a Content-Length header.");
  }
}

/// <summary>
/// Raised when a peer sends a frame that cannot be interpreted.
/// </summary>
public sealed class WireProtocolException(string message) : Exception(message);
