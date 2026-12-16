using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Overseer.PluginHost.Protocol;

namespace Overseer.PluginHost;

/// <summary>
/// Builds the outbound HTTP clients plugins use. Printers commonly serve self-signed certificates,
/// so validation is delegated to the server: an untrusted certificate is reported over the pipe and
/// the server's certificate exclusion policy decides whether to accept it.
///
/// This must live in the host process because certificate validation happens where the request is
/// made, and providers now make their requests here rather than in the server.
///
/// Every call returns a new client over one shared handler, so connections are still pooled but a
/// caller may dispose its client or change its default headers without affecting anyone else.
/// </summary>
sealed class HostHttpClientFactory(JsonRpcConnection connection) : IDisposable
{
  const string ClientCertPrefix = "client-cert:";

  readonly HashSet<string> _exclusions = [];
  readonly Dictionary<string, SocketsHttpHandler> _clientCertHandlers = new(StringComparer.OrdinalIgnoreCase);
  readonly Lock _gate = new();
  SocketsHttpHandler? _handler;

  public HttpClient Create(string? name = null)
  {
    lock (_gate)
    {
      if (name is not null && name.StartsWith(ClientCertPrefix, StringComparison.OrdinalIgnoreCase))
      {
        var thumbprint = name[ClientCertPrefix.Length..].Replace(" ", string.Empty);
        if (!string.IsNullOrWhiteSpace(thumbprint))
        {
          if (!_clientCertHandlers.TryGetValue(thumbprint, out var certHandler))
          {
            certHandler = CreateHandler(FindClientCertificates(thumbprint));
            _clientCertHandlers[thumbprint] = certHandler;
          }

          return new HttpClient(certHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        }
      }

      _handler ??= CreateHandler();
      return new HttpClient(_handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
    }
  }

  SocketsHttpHandler CreateHandler(X509CertificateCollection? clientCertificates = null)
  {
    var handler = new SocketsHttpHandler
    {
      PooledConnectionLifetime = TimeSpan.FromMinutes(5),
      UseCookies = false,
      SslOptions =
      {
        RemoteCertificateValidationCallback = ValidateCertificate,
      },
    };

    if (clientCertificates is { Count: > 0 })
      handler.SslOptions.ClientCertificates = clientCertificates;

    return handler;
  }

  static X509Certificate2Collection? FindClientCertificates(string normalizedThumbprint)
  {
    foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
    {
      try
      {
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, normalizedThumbprint, validOnly: false);
        if (matches.Count > 0)
          return matches;
      }
      catch
      {
        // LocalMachine may not exist or be readable on all platforms; fall through.
      }
    }

    return null;
  }

  internal bool ValidateCertificate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
  {
    if (errors == SslPolicyErrors.None)
      return true;

    if (certificate is null)
      return false;

    var thumbprint = certificate.GetCertHashString();
    lock (_gate)
    {
      if (_exclusions.Contains(thumbprint))
        return true;
    }

    // Asked outside the lock: the round-trip blocks, and other handshakes must not wait on it.
    if (AskServerAboutCertificate(certificate))
    {
      lock (_gate)
        _exclusions.Add(thumbprint);

      return true;
    }

    return false;
  }

  bool AskServerAboutCertificate(X509Certificate certificate)
  {
    try
    {
      var request = new CertificateExceptionNotification(
        certificate.Subject,
        certificate.Issuer,
        certificate.GetCertHashString(),
        certificate.GetEffectiveDateString(),
        certificate.GetExpirationDateString()
      );

      // The validation callback is synchronous, so block on the round-trip. The server answers
      // immediately when the thumbprint is already excluded.
      var response = connection.InvokeAsync(RpcMethods.CertificateException, request, CancellationToken.None).GetAwaiter().GetResult();
      return response.ValueKind is JsonValueKind.True or JsonValueKind.False && response.GetBoolean();
    }
    catch
    {
      return false;
    }
  }

  public void Dispose()
  {
    lock (_gate)
    {
      _handler?.Dispose();
      _handler = null;

      foreach (var handler in _clientCertHandlers.Values)
        handler.Dispose();

      _clientCertHandlers.Clear();
    }
  }
}
