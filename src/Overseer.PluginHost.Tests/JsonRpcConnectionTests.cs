using System.Text.Json;
using Overseer.PluginHost.Protocol;
using Overseer.Server.Integration.Common;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// The connection is multiplexed and bidirectional, which is the whole reason it exists: the plugin
/// host answers server calls and calls back into the server for settings. These tests cover the
/// correlation, the error paths, and what happens when the transport disappears mid-call.
/// </summary>
public class JsonRpcConnectionTests
{
  [Fact]
  public async Task RequestRoundTripsAResult()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    server.RegisterHandler("add", message =>
    {
      var request = message.Params!.Value.Deserialize<AddRequest>(RpcJson.Options)!;
      return Task.FromResult<object?>(request.A + request.B);
    });

    client.Start();
    server.Start();

    var result = await client.InvokeAsync("add", new AddRequest(2, 3));

    Assert.Equal(5, result.GetInt32());
  }

  [Fact]
  public async Task ConcurrentRequestsAreCorrelatedById()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    // Each request sleeps for its own delay so responses come back out of order; every caller must
    // still receive its own answer.
    server.RegisterHandler("delayed", async message =>
    {
      var request = message.Params!.Value.Deserialize<DelayRequest>(RpcJson.Options)!;
      await Task.Delay(request.Ms);
      return request.Ms;
    });

    client.Start();
    server.Start();

    var tasks = Enumerable.Range(1, 8).Select(i => client.InvokeAsync("delayed", new DelayRequest(9 - i))).ToList();
    var results = await Task.WhenAll(tasks);

    for (var i = 0; i < 8; i++)
      Assert.Equal(8 - i, results[i].GetInt32());
  }

  [Fact]
  public async Task HandlerExceptionsSurfaceAsRpcRemoteException()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    server.RegisterHandler("boom", _ => throw new InvalidOperationException("nope"));

    client.Start();
    server.Start();

    var ex = await Assert.ThrowsAsync<RpcRemoteException>(() => client.InvokeAsync("boom", null));
    Assert.Equal("nope", ex.Message);
  }

  [Fact]
  public async Task OverseerExceptionsRoundTripWithMessageAndProperties()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    server.RegisterHandler("validate", _ => throw new OverseerException("invalid_request", new { field = "Url" }));

    client.Start();
    server.Start();

    var ex = await Assert.ThrowsAsync<OverseerException>(() => client.InvokeAsync("validate", null));
    Assert.Equal("invalid_request", ex.Message);
    var props = Assert.IsType<JsonElement>(ex.Properties);
    Assert.Equal("Url", props.GetProperty("field").GetString());
  }

  [Fact]
  public async Task OverseerExceptionsStillReturnWhenPropertiesCannotBeSerialized()
  {
    // Properties are serialized inside the handler's catch block. Throwing there used to escape before
    // any response was written, and because handlers run as unobserved tasks the caller waited forever on
    // a connection that was still open. An unset JsonElement and a cyclic graph both fail to serialize.
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    server.RegisterHandler("unserializable", _ => throw new OverseerException("invalid_config", default(JsonElement)));
    server.RegisterHandler("cyclic", _ => throw new OverseerException("invalid_config", new CyclicNode { Name = "a" }.WithSelf()));

    client.Start();
    server.Start();

    var first = await Assert.ThrowsAsync<OverseerException>(
      () => client.InvokeAsync("unserializable", null).WaitAsync(TimeSpan.FromSeconds(5)));
    Assert.Equal("invalid_config", first.Message);
    Assert.Null(first.Properties);

    var second = await Assert.ThrowsAsync<OverseerException>(
      () => client.InvokeAsync("cyclic", null).WaitAsync(TimeSpan.FromSeconds(5)));
    Assert.Equal("invalid_config", second.Message);

    // The connection must survive a failed metadata serialization.
    server.RegisterHandler("add", message =>
    {
      var request = message.Params!.Value.Deserialize<AddRequest>(RpcJson.Options)!;
      return Task.FromResult<object?>(request.A + request.B);
    });
    Assert.Equal(7, (await client.InvokeAsync("add", new AddRequest(3, 4))).GetInt32());
  }

  sealed class CyclicNode
  {
    public string? Name { get; set; }
    public CyclicNode? Self { get; set; }

    public CyclicNode WithSelf()
    {
      Self = this;
      return this;
    }
  }

  [Fact]
  public async Task UnknownMethodsAreRejectedWithoutKillingTheConnection()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    server.RegisterHandler("ok", _ => Task.FromResult<object?>("fine"));

    client.Start();
    server.Start();

    await Assert.ThrowsAsync<RpcRemoteException>(() => client.InvokeAsync("nope", null));

    // A bad call must not poison the shared stream.
    var result = await client.InvokeAsync("ok", null);
    Assert.Equal("fine", result.GetString());
  }

  [Fact]
  public async Task NotificationsReachThePeerWithoutCorrelation()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.SetNotificationHandler(message =>
    {
      received.TrySetResult(message.Params!.Value.GetProperty("text").GetString()!);
      return Task.CompletedTask;
    });

    client.Start();
    server.Start();

    await client.NotifyAsync("say", new { text = "hello" });

    Assert.Equal("hello", await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
  }

  [Fact]
  public async Task EitherSideMayCallTheOther()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    client.RegisterHandler("askClient", _ => Task.FromResult<object?>("from the client"));

    client.Start();
    server.Start();

    var result = await server.InvokeAsync("askClient", null);
    Assert.Equal("from the client", result.GetString());
  }

  [Fact]
  public async Task PendingCallsFailWhenTheTransportBreaks()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    // This handler never answers, so the call is still outstanding when the pipe disappears.
    server.RegisterHandler("hang", _ => new TaskCompletionSource<object?>().Task);

    client.Start();
    server.Start();

    var pending = client.InvokeAsync("hang", null);
    await Task.Delay(100);

    rw.Dispose();
    rr.Dispose();

    await Assert.ThrowsAsync<IOException>(() => pending);
  }

  [Fact]
  public async Task TransportFailureIsReportedWhenThePeerVanishes()
  {
    var (lr, lw, rr, rw) = DuplexPair.Create();
    await using var client = new JsonRpcConnection(lr, lw);
    await using var server = new JsonRpcConnection(rr, rw);

    var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.TransportFailed += reason => failed.TrySetResult(reason);

    client.Start();
    server.Start();

    rw.Dispose();
    rr.Dispose();

    var reason = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.False(string.IsNullOrWhiteSpace(reason));
  }

  record AddRequest(int A, int B);

  record DelayRequest(int Ms);
}
