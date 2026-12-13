export interface UpdateInfo {
  currentVersion?: string;
  latestVersion?: string;
  updateAvailable: boolean;
  /** True when the server could not reach GitHub, so `updateAvailable` means nothing. */
  checkFailed: boolean;
  releaseUrl?: string;
  releaseNotes?: string;
  publishedAt?: string;
}
