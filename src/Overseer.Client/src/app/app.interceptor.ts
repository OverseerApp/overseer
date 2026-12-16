import { HttpEvent, HttpHandlerFn, HttpRequest } from '@angular/common/http';
import { inject } from '@angular/core';

import { Observable, throwError } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { environment } from '../environments/environment';
import { ErrorHandlerService } from './services/error-handler.service';
import { LocalStorageService } from './services/local-storage.service';

export function overseerInterceptor(request: HttpRequest<unknown>, next: HttpHandlerFn): Observable<HttpEvent<unknown>> {
  const errorHandler = inject(ErrorHandlerService);
  const localStorageService = inject(LocalStorageService);

  // only intercept overseer api request.
  if (!request.url.startsWith(`${environment.apiHost}/api`)) {
    return next(request);
  }

  request = request.clone({
    withCredentials: true,
  });

  return next(request).pipe(
    catchError((errorResponse) => {
      // ignore errors from the ping endpoint,
      // it's used to check if the backend is back online after a restart
      if (request.url.endsWith('/system/ping')) {
        return throwError(() => errorResponse);
      }

      // if it's the auth endpoint let the service handle what happens
      if (request.url.endsWith('/api/auth')) {
        return throwError(() => errorResponse);
      }

      let errorMessage = 'unknown_exception';
      if (!(errorResponse.error instanceof Error)) {
        switch (errorResponse.status) {
          case 400:
            if (errorResponse.error?.exceptionType === 'overseer') {
              errorMessage = errorResponse.error.message;

              errorHandler.handle(errorMessage, true);
              return throwError(() => ({ key: errorMessage, ...errorResponse.error }));
            }
            break;
          case 401:
          case 403:
            localStorageService.clear();
            errorMessage = 'unauthorized_access';
            break;
          default:
            errorMessage = 'unknown_exception';
        }
      }

      errorHandler.handle(errorMessage);
      return throwError(() => new Error(errorMessage));
    })
  );
}
