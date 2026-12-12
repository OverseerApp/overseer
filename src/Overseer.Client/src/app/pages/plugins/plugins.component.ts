import { Component, computed, inject, input, output, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { I18NextPipe } from 'angular-i18next';
import { catchError, forkJoin, map, Observable, of, switchMap, tap } from 'rxjs';
import { CardSectionComponent } from '../../components/card-section/card-section.component';
import { PluginCardComponent } from '../../components/plugin-card/plugin-card.component';
import { PluginInfo } from '../../models/plugin-info.model';
import { DialogService } from '../../services/dialog.service';
import { PluginsService } from '../../services/plugins.service';
import { ToastsService } from '../../services/toast.service';

@Component({
  selector: 'app-plugins',
  templateUrl: './plugins.component.html',
  imports: [CardSectionComponent, I18NextPipe, PluginCardComponent],
  providers: [DialogService],
})
export class PluginsComponent {
  showInstalledPlugins = input<boolean>(true);
  pluginsInstalled = output<void>();
  pluginsUninstalled = output<void>();

  private pluginsService = inject(PluginsService);
  private toastsService = inject(ToastsService);
  private dialogService = inject(DialogService);
  private refresh = signal(false);

  protected busy = signal<'installing' | 'uninstalling' | 'restarting' | undefined>(undefined);

  protected plugins = rxResource({
    stream: () => this.pluginsService.getPlugins(this.refresh()).pipe(tap(() => this.refresh.set(false))),
  });

  protected availablePlugins = computed(() => {
    const allPlugins = this.plugins.value() ?? [];
    return allPlugins.filter((p) => p.isAvailableInRegistry && (!p.isInstalled || p.isUpdateAvailable));
  });

  protected installedPlugins = computed(() => {
    const allPlugins = this.plugins.value() ?? [];
    return allPlugins.filter((p) => p.isInstalled);
  });

  protected selectedAvailable = signal<Set<string>>(new Set());
  protected selectedInstalled = signal<Set<string>>(new Set());

  /** Every selected plugin is already installed, so the action is an update rather than an install. */
  protected selectionIsUpdate = computed(() => {
    const selected = this.availablePlugins().filter((p) => this.selectedAvailable().has(p.id));
    return selected.length > 0 && selected.every((p) => p.isUpdateAvailable);
  });

  protected toggleAvailableSelection(pluginId: string): void {
    const current = new Set(this.selectedAvailable());
    if (current.has(pluginId)) {
      current.delete(pluginId);
    } else {
      current.add(pluginId);
    }
    this.selectedAvailable.set(current);
  }

  protected toggleInstalledSelection(pluginId: string): void {
    const current = new Set(this.selectedInstalled());
    if (current.has(pluginId)) {
      current.delete(pluginId);
    } else {
      current.add(pluginId);
    }
    this.selectedInstalled.set(current);
  }

  protected selectAllAvailable(): void {
    const allIds = this.availablePlugins().map((p) => p.id);
    this.selectedAvailable.set(new Set(allIds));
  }

  protected deselectAllAvailable(): void {
    this.selectedAvailable.set(new Set());
  }

  protected selectAllInstalled(): void {
    const allIds = this.installedPlugins().map((p) => p.id);
    this.selectedInstalled.set(new Set(allIds));
  }

  protected deselectAllInstalled(): void {
    this.selectedInstalled.set(new Set());
  }

  protected installSelectedPlugins(): void {
    const selected = this.availablePlugins().filter((p) => this.selectedAvailable().has(p.id));
    if (selected.length === 0) return;

    this.busy.set('installing');
    this.runForEach(selected, (plugin) => this.pluginsService.installPlugin(plugin)).subscribe((succeeded) => {
      this.selectedAvailable.set(new Set());
      this.complete(succeeded === selected.length, 'pluginInstallSucceeded', 'pluginInstallFailed');
      if (succeeded > 0) {
        this.pluginsInstalled.emit();
      }
    });
  }

  protected uninstallSelectedPlugins(): void {
    const selected = this.installedPlugins().filter((p) => this.selectedInstalled().has(p.id));
    if (selected.length === 0) return;

    this.busy.set('uninstalling');
    // Machines cannot outlive the plugin that drives them, so the user confirms their removal first.
    forkJoin(selected.map((plugin) => this.pluginsService.getMachinesUsingPlugin(plugin).pipe(catchError(() => of([])))))
      .pipe(
        map((results) => results.flat()),
        switchMap(
          (machines) =>
            this.dialogService.prompt({
              titleKey: 'uninstallPluginsTitle',
              messageKey: machines.length > 0 ? 'uninstallPluginsRemovesMachines' : 'uninstallPluginsMayRemoveMachines',
              items: machines.map((m) => `${m.name} (${m.machineType})`),
              positiveActionTextKey: 'uninstall',
              negativeActionTextKey: 'cancel',
              danger: true,
            }).closed as Observable<boolean>
        )
      )
      .subscribe((confirmed) => {
        if (!confirmed) {
          this.busy.set(undefined);
          return;
        }

        this.runForEach(selected, (plugin) => this.pluginsService.uninstallPlugin(plugin)).subscribe((succeeded) => {
          this.selectedInstalled.set(new Set());
          this.complete(succeeded === selected.length, 'pluginUninstallSucceeded', 'pluginUninstallFailed');
          if (succeeded > 0) {
            this.pluginsUninstalled.emit();
          }
        });
      });
  }

  protected restartPlugin(plugin: PluginInfo): void {
    this.busy.set('restarting');
    this.pluginsService
      .restartPlugin(plugin)
      .pipe(
        map(() => true),
        catchError(() => of(false))
      )
      .subscribe((succeeded) => this.complete(succeeded, 'pluginRestartSucceeded', 'pluginRestartFailed'));
  }

  /**
   * Runs the action for every plugin and emits how many succeeded. A failure for one plugin never
   * stops the others.
   */
  private runForEach(plugins: PluginInfo[], action: (plugin: PluginInfo) => Observable<boolean>): Observable<number> {
    return forkJoin(plugins.map((plugin) => action(plugin).pipe(catchError(() => of(false))))).pipe(
      map((results) => results.filter(Boolean).length)
    );
  }

  /** Changes apply immediately on the server, so the list is simply reloaded to show the new state. */
  private complete(succeeded: boolean, successMessage: string, failureMessage: string): void {
    this.busy.set(undefined);
    this.toastsService.show(
      succeeded ? { type: 'success', message: successMessage, delay: 3000 } : { type: 'error', message: failureMessage }
    );
    this.refresh.set(true);
    this.plugins.reload();
  }
}
