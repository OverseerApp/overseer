using Overseer.PluginHost.Protocol;
using Overseer.Server.Models;

namespace Overseer.Server.Plugins;

/// <summary>
/// Remembers the last certificate the server refused to trust for a plugin host.
///
/// The TLS handshake happens in the plugin process, so a refused certificate only comes back to the
/// server as a generic RPC failure. A caller marks the point before its request and, if the request
/// fails, asks whether a certificate was refused since then, so the user can still be prompted to
/// trust it.
/// </summary>
sealed class CertificateRejectionTracker
{
  readonly Lock _gate = new();
  long _sequence;
  long _lastSequence;
  CertificateDetails? _last;

  public long Mark()
  {
    lock (_gate)
      return _sequence;
  }

  public void Record(CertificateExceptionNotification certificate)
  {
    var details = new CertificateDetails
    {
      IssuedTo = certificate.Subject.Replace("CN=", string.Empty),
      IssuedBy = certificate.Issuer.Replace("CN=", string.Empty),
      IssueDate = certificate.ValidFrom,
      ExpireDate = certificate.ValidTo,
      Thumbprint = certificate.Thumbprint.ToLowerInvariant(),
    };

    lock (_gate)
    {
      _last = details;
      _lastSequence = ++_sequence;
    }
  }

  public CertificateDetails? RejectedSince(long mark)
  {
    lock (_gate)
      return _lastSequence > mark ? _last : null;
  }
}
