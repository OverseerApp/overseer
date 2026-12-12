using System.Text.RegularExpressions;

namespace Overseer.Server.Plugins;

/// <summary>
/// Validation for the values that become directory names and URL segments.
/// </summary>
public static partial class PluginIdentity
{
  [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
  private static partial Regex IdPattern();

  [GeneratedRegex("^[0-9a-f]{64}$")]
  private static partial Regex Sha256Pattern();

  /// <summary>
  /// Ids are used as install directory names, so anything that could escape the plugins directory is rejected.
  /// </summary>
  public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

  public static bool IsValidVersion(string? version) => IsValidId(version);

  /// <summary>
  /// Normalizes a checksum to lowercase hex, accepting an optional <c>sha256:</c> prefix. Returns null when invalid.
  /// </summary>
  public static string? NormalizeSha256(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
      return null;

    var hex = value.Trim();
    if (hex.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
      hex = hex["sha256:".Length..];

    hex = hex.ToLowerInvariant();
    return Sha256Pattern().IsMatch(hex) ? hex : null;
  }

  /// <summary>
  /// Release tags are usually <c>v1.2.3</c> while manifests say <c>1.2.3</c>.
  /// </summary>
  public static string NormalizeVersion(string version) =>
    version.Length > 1 && (version[0] == 'v' || version[0] == 'V') && char.IsDigit(version[1]) ? version[1..] : version;

  public static bool SameVersion(string? a, string? b) =>
    a is not null && b is not null && string.Equals(NormalizeVersion(a.Trim()), NormalizeVersion(b.Trim()), StringComparison.OrdinalIgnoreCase);
}
