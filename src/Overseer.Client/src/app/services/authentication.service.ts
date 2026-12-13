import { HttpClient } from '@angular/common/http';
import { effect, inject, Injectable, signal } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, filter, map, Observable, of, tap } from 'rxjs';
import { InitializationStatus } from '../models/initialization-status.type';
import { User } from '../models/user.model';
import { endpointFactory } from './endpoint-factory';
import { ErrorHandlerService } from './error-handler.service';
import { LocalStorageService } from './local-storage.service';

@Injectable({ providedIn: 'root' })
export class AuthenticationService {
  private getEndpoint = endpointFactory('/api/auth');
  private localStorageService = inject(LocalStorageService);
  private http = inject(HttpClient);
  private router = inject(Router);
  private errorHandler = inject(ErrorHandlerService);

  activeUser = signal(this.localStorageService.get<User>('activeUser'));

  constructor() {
    effect(() => {
      this.updateActiveUser(this.activeUser());
    });

    // Listen for activeUser changes in the same tab
    this.localStorageService.changes$.pipe(filter((change) => change.key === 'activeUser')).subscribe((change) => {
      this.activeUser.set(change.value);
    });

    // Listen for activeUser changes from other tabs/windows
    this.localStorageService.watchKey('activeUser').subscribe((value) => {
      this.activeUser.set(value);
    });
  }

  updateActiveUser(user: User | undefined) {
    if (user) {
      this.localStorageService.set('activeUser', user);
    } else {
      this.localStorageService.remove('activeUser');
    }
  }

  checkLogin(): Observable<boolean> {
    // Ids are assigned by the database and start at 1, so a missing or non-positive id means the
    // server handed back an unusable user. Treat it as a failure instead of silently cancelling
    // navigation with no feedback.
    const isValidUser = (user: User | undefined): user is User => !!user && !!user.id && user.id > 0;

    const setUser = (user: User | undefined) => {
      if (isValidUser(user)) {
        const currentUser = this.activeUser();
        if (!currentUser || JSON.stringify(currentUser) !== JSON.stringify(user)) {
          this.activeUser.set(user);
        }
      }
    };

    return this.http.get<User>(this.getEndpoint()).pipe(
      tap((user) => setUser(user)),
      map((result) => {
        if (!isValidUser(result)) {
          this.activeUser.set(undefined);
          this.localStorageService.remove('activeUser');
          this.errorHandler.handle('invalid_user');
          return false;
        }

        return true;
      }),
      catchError((errorResponse) => {
        var initializationStatus = errorResponse.error as InitializationStatus;

        const navigateAdminLogin = () => {
          this.errorHandler.handle('admin_required');
          this.router.navigate(['/login'], { state: { requiresAdmin: true } });
        };

        const navigateLogin = () => {
          this.errorHandler.handle('unauthorized');
          this.router.navigate(['/login']);
        };

        const navigateSetup = () => {
          this.errorHandler.handle('setup_required');
          this.router.navigate(['/setup'], { state: initializationStatus });
        };

        // 412, the user exist, but setup isn't complete
        if (errorResponse.status === 412) {
          if (initializationStatus?.user?.accessLevel === 'Administrator') {
            setUser(initializationStatus.user);
            navigateSetup();
          } else {
            navigateAdminLogin();
          }
          return of(false);
        }

        if (initializationStatus?.state === 'Initialized') {
          navigateLogin();
        }
        if (initializationStatus?.state !== 'Admin') {
          navigateAdminLogin();
        } else {
          navigateSetup();
        }

        this.activeUser.set(undefined);
        this.localStorageService.remove('activeUser');
        return of(false);
      })
    );
  }

  login(user: User): Observable<User> {
    return this.http.post<User>(this.getEndpoint('login'), user).pipe(
      tap((activeUser) => {
        this.activeUser.set(activeUser);
        this.updateActiveUser(activeUser);
      })
    );
  }

  logout(): Observable<Object> {
    return this.http.delete(this.getEndpoint('logout')).pipe(
      tap(() => {
        this.activeUser.set(undefined);
      })
    );
  }

  logoutUser(userId: number): Observable<User> {
    return this.http.post<User>(this.getEndpoint('logout', userId), {});
  }

  createInitialUser(user: User): Observable<User> {
    return this.http.post<User>(this.getEndpoint('setup'), user);
  }

  getPreauthenticatedToken(userId: number): Observable<string> {
    return this.http.get<string>(this.getEndpoint('sso', userId));
  }

  validatePreauthenticatedToken(token: string): Observable<User> {
    return this.http.post<User>(this.getEndpoint('sso'), {}, { params: { token } }).pipe(tap((activeUser) => this.activeUser.set(activeUser)));
  }
}
