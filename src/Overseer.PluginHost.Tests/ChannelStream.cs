using System.Threading.Channels;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// A one-way in-memory stream whose reader blocks until the writer produces bytes or closes. Enough
/// to wire two <see cref="Protocol.JsonRpcConnection"/> instances together without touching named
/// pipes, so protocol tests stay fast and deterministic.
/// </summary>
sealed class ChannelStream : Stream
{
  readonly Channel<byte> _channel = Channel.CreateUnbounded<byte>();

  public override bool CanRead => true;

  public override bool CanSeek => false;

  public override bool CanWrite => true;

  public override long Length => throw new NotSupportedException();

  public override long Position
  {
    get => throw new NotSupportedException();
    set => throw new NotSupportedException();
  }

  public override void Flush()
  {
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    if (!await _channel.Reader.WaitToReadAsync(cancellationToken))
      return 0;

    var read = 0;
    while (read < buffer.Length && _channel.Reader.TryRead(out var next))
      buffer.Span[read++] = next;

    return read;
  }

  public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
    await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);

  public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

  public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
  {
    foreach (var b in buffer.Span)
      WriteByte(b);

    return ValueTask.CompletedTask;
  }

  public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
  {
    for (var i = 0; i < count; i++)
      WriteByte(buffer[offset + i]);

    return Task.CompletedTask;
  }

  public override void Write(byte[] buffer, int offset, int count)
  {
    for (var i = 0; i < count; i++)
      WriteByte(buffer[offset + i]);
  }

  public override void WriteByte(byte value)
  {
    if (!_channel.Writer.TryWrite(value))
      throw new IOException("The stream was closed.");
  }

  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

  public override void SetLength(long value) => throw new NotSupportedException();

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      _channel.Writer.TryComplete();

    base.Dispose(disposing);
  }
}

/// <summary>
/// Two connected streams, so a test can put a <see cref="Protocol.JsonRpcConnection"/> on each end.
/// </summary>
static class DuplexPair
{
  public static (Stream LeftReader, Stream LeftWriter, Stream RightReader, Stream RightWriter) Create()
  {
    var leftToRight = new ChannelStream();
    var rightToLeft = new ChannelStream();

    // Left reads what right wrote and vice versa.
    return (rightToLeft, leftToRight, leftToRight, rightToLeft);
  }
}
