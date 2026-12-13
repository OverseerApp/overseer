using System.Text;
using Overseer.PluginHost.Protocol;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// The framing is the layer everything else depends on: a single miscounted byte desynchronizes the
/// whole stream, so it gets tested directly rather than only through RPC.
/// </summary>
public class WireFramingTests
{
  [Fact]
  public async Task RoundTripsASingleFrame()
  {
    using var stream = new MemoryStream();

    await WireFraming.WriteTextAsync(stream, "{\"jsonrpc\":\"2.0\",\"id\":1}", CancellationToken.None);

    stream.Position = 0;
    var frame = await WireFraming.ReadAsync(stream, CancellationToken.None);

    Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":1}", frame);
  }

  [Fact]
  public async Task RoundTripsMultipleFramesInOrder()
  {
    using var stream = new MemoryStream();

    await WireFraming.WriteTextAsync(stream, "one", CancellationToken.None);
    await WireFraming.WriteTextAsync(stream, "two", CancellationToken.None);
    await WireFraming.WriteTextAsync(stream, "three", CancellationToken.None);

    stream.Position = 0;

    Assert.Equal("one", await WireFraming.ReadAsync(stream, CancellationToken.None));
    Assert.Equal("two", await WireFraming.ReadAsync(stream, CancellationToken.None));
    Assert.Equal("three", await WireFraming.ReadAsync(stream, CancellationToken.None));
    Assert.Null(await WireFraming.ReadAsync(stream, CancellationToken.None));
  }

  [Fact]
  public async Task RoundTripsMultiByteUtf8WithoutCorruptingTheLength()
  {
    // The Content-Length header counts bytes, not characters.
    var payload = "{\"text\":\"héllo wörld — ﬁ 🖨\"}";
    using var stream = new MemoryStream();

    await WireFraming.WriteTextAsync(stream, payload, CancellationToken.None);

    stream.Position = 0;
    var frame = await WireFraming.ReadAsync(stream, CancellationToken.None);

    Assert.Equal(payload, frame);
    Assert.Equal(Encoding.UTF8.GetByteCount(payload), Encoding.UTF8.GetByteCount(frame!));
  }

  [Fact]
  public async Task ReadsAFrameSplitAcrossSeveralReads()
  {
    using var full = new MemoryStream();
    await WireFraming.WriteTextAsync(full, "{\"a\":1}", CancellationToken.None);

    using var chunked = new ChunkedStream(full.ToArray());
    var frame = await WireFraming.ReadAsync(chunked, CancellationToken.None);

    Assert.Equal("{\"a\":1}", frame);
  }

  [Fact]
  public async Task ReturnsNullOnAnEmptyStream()
  {
    using var stream = new MemoryStream();
    Assert.Null(await WireFraming.ReadAsync(stream, CancellationToken.None));
  }

  /// <summary>
  /// Hands back at most one byte per read so the framing has to cope with partial reads.
  /// </summary>
  sealed class ChunkedStream(byte[] data) : MemoryStream(data)
  {
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      if (buffer.Length > 1)
        buffer = buffer[..1];

      return base.ReadAsync(buffer, cancellationToken);
    }
  }
}
