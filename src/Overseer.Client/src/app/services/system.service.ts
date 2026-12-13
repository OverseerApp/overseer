import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { Observable } from 'rxjs';
import { UpdateInfo } from '../models/update-info.model';
import { endpointFactory } from './endpoint-factory';

@Injectable({ providedIn: 'root' })
export class SystemService {
  private getSystemEndpoint = endpointFactory('/api/system');
  private http = inject(HttpClient);

  ping(): Observable<'pong'> {
    return this.http.get<'pong'>(this.getSystemEndpoint('ping'));
  }

  /**
   * Checks GitHub releases for a newer version of Overseer. Overseer runs as a container image, so
   * this only reports what is available; applying an update means pulling a new image.
   * @param refresh Bypass the server's cached result and ask GitHub again.
   */
  checkForUpdates(refresh = false): Observable<UpdateInfo> {
    return this.http.get<UpdateInfo>(this.getSystemEndpoint('updates'), {
      params: refresh ? { refresh: 'true' } : {},
    });
  }
}
