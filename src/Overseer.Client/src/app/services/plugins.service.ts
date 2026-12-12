import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { Observable } from 'rxjs';
import { PluginInfo, PluginMachine } from '../models/plugin-info.model';
import { endpointFactory } from './endpoint-factory';

@Injectable({ providedIn: 'root' })
export class PluginsService {
  private getEndpoint = endpointFactory('/api/plugins');
  private http = inject(HttpClient);

  getPlugins(refresh = false): Observable<PluginInfo[]> {
    const params: Record<string, string> = refresh ? { refresh: refresh.toString() } : {};
    return this.http.get<PluginInfo[]>(this.getEndpoint(), { params: params });
  }

  installPlugin(pluginInfo: PluginInfo): Observable<boolean> {
    return this.http.post<boolean>(this.getEndpoint(pluginInfo.id), null);
  }

  uninstallPlugin(pluginInfo: PluginInfo): Observable<boolean> {
    return this.http.delete<boolean>(this.getEndpoint(pluginInfo.id));
  }

  restartPlugin(pluginInfo: PluginInfo): Observable<void> {
    return this.http.post<void>(this.getEndpoint(pluginInfo.id, 'restart'), null);
  }

  /** Machines that will be removed along with the plugin. */
  getMachinesUsingPlugin(pluginInfo: PluginInfo): Observable<PluginMachine[]> {
    return this.http.get<PluginMachine[]>(this.getEndpoint(pluginInfo.id, 'machines'));
  }
}
