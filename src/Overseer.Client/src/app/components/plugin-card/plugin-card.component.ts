import { Component, computed, input, output } from '@angular/core';
import { I18NextPipe } from 'angular-i18next';
import { PluginInfo } from '../../models/plugin-info.model';

@Component({
  selector: 'app-plugin-card',
  templateUrl: './plugin-card.component.html',
  imports: [I18NextPipe],
  host: { class: 'mb-3' },
})
export class PluginCardComponent {
  plugin = input.required<PluginInfo>();
  selected = input<boolean>(false);
  selectable = input<boolean>(false);
  restartable = input<boolean>(false);
  busy = input<boolean>(false);

  selectionChange = output<boolean>();
  restartRequested = output<void>();

  protected isFailed = computed(() => ['Faulted', 'Incompatible'].includes(this.plugin().state ?? ''));

  protected toggleSelection(): void {
    if (this.selectable()) {
      this.selectionChange.emit(!this.selected());
    }
  }
}
