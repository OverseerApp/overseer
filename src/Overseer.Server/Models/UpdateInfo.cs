namespace Overseer.Server.Models
{
  /// <summary>
  /// Represents information about an available update from GitHub releases
  /// </summary>
  public class UpdateInfo
  {
    /// <summary>
    /// The current version of the application
    /// </summary>
    public string? CurrentVersion { get; set; }

    /// <summary>
    /// The latest available version from GitHub releases
    /// </summary>
    public string? LatestVersion { get; set; }

    /// <summary>
    /// Indicates if an update is available
    /// </summary>
    public bool UpdateAvailable { get; set; }

    /// <summary>
    /// True when the check could not be completed, so the absence of an update means nothing.
    /// Distinguishes "you are current" from "we couldn't reach GitHub".
    /// </summary>
    public bool CheckFailed { get; set; }

    /// <summary>
    /// The URL to the release page on GitHub
    /// </summary>
    public string? ReleaseUrl { get; set; }

    /// <summary>
    /// Release notes/body from the GitHub release
    /// </summary>
    public string? ReleaseNotes { get; set; }

    /// <summary>
    /// The date the release was published
    /// </summary>
    public DateTime? PublishedAt { get; set; }
  }
}
