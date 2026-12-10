using Overseer.Server.Settings;

namespace Overseer.Server.Plugins;

/// <summary>
/// Answers the plugin host's question "have I already been told to trust this certificate?". The
/// exclusions live in the server's settings store, so the policy stays in one place even though the
/// TLS handshake now happens inside the plugin process.
/// </summary>
public sealed class CertificateExceptionNotifier(Overseer.Server.Settings.IConfigurationManager configurationManager) : ICertificateExceptionNotifier
{
  public bool IsExcluded(string thumbprint) =>
    configurationManager
      .GetExcludedCertificates()
      .Any(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));
}
