using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Overseer.PluginHost;
using Overseer.PluginHost.Protocol;

namespace Overseer.PluginHost.Tests;

public class HostHttpClientFactoryTests
{
  [Fact]
  public async Task MissingCertificateIsRejected()
  {
    await using var connection = new JsonRpcConnection(Stream.Null, Stream.Null);
    using var factory = new HostHttpClientFactory(connection);

    Assert.False(factory.ValidateCertificate(null, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
  }

  [Fact]
  public async Task DisposingOneClientDoesNotBreakClientsCreatedLater()
  {
    using var server = new EchoHeaderServer();
    await using var connection = new JsonRpcConnection(Stream.Null, Stream.Null);
    using var factory = new HostHttpClientFactory(connection);

    // A configuration provider disposing its client must not take down the provider that runs after it.
    using (var first = factory.Create())
      await first.GetStringAsync(server.Url);

    using var second = factory.Create();
    Assert.Equal("", await second.GetStringAsync(server.Url));
  }

  [Fact]
  public async Task DefaultHeadersDoNotLeakBetweenClients()
  {
    using var server = new EchoHeaderServer();
    await using var connection = new JsonRpcConnection(Stream.Null, Stream.Null);
    using var factory = new HostHttpClientFactory(connection);

    using var first = factory.Create();
    first.DefaultRequestHeaders.Add("X-Session-Key", "abc");
    Assert.Equal("abc", await first.GetStringAsync(server.Url));

    using var second = factory.Create();
    Assert.Equal("", await second.GetStringAsync(server.Url));
  }

  /// <summary>
  /// Answers every request with the value of its X-Session-Key header.
  /// </summary>
  sealed class EchoHeaderServer : IDisposable
  {
    readonly HttpListener _listener = new();

    public EchoHeaderServer()
    {
      var probe = new TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();

      Url = $"http://localhost:{port}/";
      _listener.Prefixes.Add(Url);
      _listener.Start();
      _ = ServeAsync();
    }

    public string Url { get; }

    async Task ServeAsync()
    {
      while (_listener.IsListening)
      {
        HttpListenerContext context;
        try
        {
          context = await _listener.GetContextAsync();
        }
        catch
        {
          return;
        }

        var body = System.Text.Encoding.UTF8.GetBytes(context.Request.Headers["X-Session-Key"] ?? "");
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
      }
    }

    public void Dispose() => _listener.Close();
  }
}
