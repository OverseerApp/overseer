using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Overseer.PluginHost.Protocol;

namespace Overseer.PluginHost;

/// <summary>
/// Builds the outbound HTTP clients plugins use. Printers commonly serve self-signed certificates,
/// so validation is delegated to the server: an untrusted certificate is reported over the pipe and
/// the server's exclusion policy (the same one the in-process host used) decides whether to accept it.
///
/// This must live in the host process because certificate validation happens where the request is
/// made, and providers now make their requests here rather than in the server.
/// </summary>
sealed class HostHttpClientFactory(JsonRpcConnection connection) : IDisposable
{
  readonly HashSet<string> _exclusions = [];
  readonly Lock _gate = new();
  HttpClient? _client;

  public HttpClient Create(string? name = null)
  {
    lock (_gate)
    {
      return _client ??= new HttpClient(
        new SocketsHttpHandler
        {
          PooledConnectionLifetime = TimeSpan.FromMinutes(5),
          UseCookies = false,
          SslOptions =
          {
            RemoteCertificateValidationCallback = ValidateCertificate,
          },
        }
      )
      {
        Timeout = TimeSpan.FromSeconds(30),
      };
    }
  }

  bool ValidateCertificate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
  {
    if (errors == SslPolicyErrors.None)
      return true;

    if (certificate is null)
      return true;

    var thumbprint = certificate.GetCertHashString();
    if (_exclusions.Contains(thumbprint))
      return true;

    if (AskServerAboutCertificate(certificate))
    {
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
      _client?.Dispose();
      _client = null;
    }
  }
}
