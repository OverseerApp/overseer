import { Component, computed, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { I18NextPipe } from 'angular-i18next';
import { map, tap } from 'rxjs';
import { CardSectionComponent } from '../../components/card-section/card-section.component';
import { HelpComponent } from '../../components/help/help.component';
import { SettingsService } from '../../services/settings.service';
import { SystemService } from '../../services/system.service';

@Component({
  selector: 'app-about',
  templateUrl: './about.component.html',
  imports: [CardSectionComponent, I18NextPipe, HelpComponent],
})
export class AboutComponent {
  private static UpdateVersionDismissed = 'updateVersionDismissed';
  private settingsService = inject(SettingsService);
  private updateService = inject(SystemService);

  private refreshUpdateCheck = signal(false);
  updatedDismissed = signal(false);

  applicationInfo = rxResource({
    stream: () => this.settingsService.getApplicationInfo(),
  });

  updateInfo = rxResource({
    stream: () =>
      this.updateService.checkForUpdates(this.refreshUpdateCheck()).pipe(
        tap(() => this.refreshUpdateCheck.set(false)),
        map((info) => {
          // Only stay dismissed for the exact version that was dismissed, so a later release still
          // gets announced.
          this.updatedDismissed.set(info.latestVersion === sessionStorage.getItem(AboutComponent.UpdateVersionDismissed));
          return info;
        })
      ),
  });

  /**
   * The commands that actually update a containerised Overseer. The server cannot pull its own image,
   * so the best we can do is hand the user something copyable.
   */
  updateCommands = computed(() => {
    const version = this.updateInfo.value()?.latestVersion;
    if (!version) {
      return [];
    }
    return [`docker pull ghcr.io/overseerapp/overseer:${version}`, 'docker compose pull && docker compose up -d'];
  });

  checkAgain() {
    this.refreshUpdateCheck.set(true);
    this.updateInfo.reload();
  }

  openReleaseUrl() {
    const updateInfo = this.updateInfo.value();
    if (updateInfo?.releaseUrl) {
      window.open(updateInfo.releaseUrl, '_blank');
    }
  }

  // UI States for Clipboard feedback
  copyStates: { [key: string]: boolean } = {};
  async copyToClipboard(text?: string): Promise<void> {
    if (!text) return;

    try {
      await navigator.clipboard.writeText(text);

      // Trigger visual feedback (e.g. change icon to checkmark)
      this.copyStates[text] = true;

      // Reset after 2 seconds
      setTimeout(() => {
        this.copyStates[text] = false;
      }, 2000);
    } catch (err) {
      console.error('Failed to copy: ', err);
    }
  }

  dismissUpdateMessage() {
    const latestVersion = this.updateInfo.value()?.latestVersion;
    if (!latestVersion) {
      return;
    }

    this.updatedDismissed.set(true);
    sessionStorage.setItem(AboutComponent.UpdateVersionDismissed, latestVersion);
  }
}
