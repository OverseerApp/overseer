import { ErrorHandler, inject, Injectable } from '@angular/core';
import { Router } from '@angular/router';
import { I18NextService } from 'angular-i18next';
import { Observable, of, throwError } from 'rxjs';
import { LoggingService } from './logging.service';
import { ToastsService } from './toast.service';

// Shown when the translation for an error cannot be resolved, including when the translation bundle
// itself failed to load. Must be a literal: routing a missing translation back through handle() would
// recurse, because the unresolved key can never translate.
const UnknownErrorFallback = 'An Unknown Error Occurred';

// Handled exception handler, displays a toast/snackbar
@Injectable({ providedIn: 'root' })
export class ErrorHandlerService {
  private router = inject(Router);
  private toastsService = inject(ToastsService);
  private i18NextService = inject(I18NextService);
  private loggingService = inject(LoggingService);

  handle(error: string | Error, allowRawMessage = false): Observable<never> {
    const errorMessage = error instanceof Error ? error.message : error;
    const key = `errors.${errorMessage}`;

    const translation = this.i18NextService.t(key);
    if (translation && translation !== errorMessage && translation !== key) {
      if (error !== 'unknown_exception') {
        this.loggingService.error(translation);
      }

      if (error === 'unauthorized_access') {
        if (this.router.url.startsWith('/sso')) {
          return of();
        }

        if (this.router.url !== '/login') {
          this.router.navigate(['login']);
          return of();
        }
      }

      this.toastsService.show({
        message: translation,
        type: 'error',
      });
    } else if (allowRawMessage && errorMessage) {
      this.loggingService.error(errorMessage);
      this.toastsService.show({
        message: errorMessage,
        type: 'error',
      });
    } else {
      // Terminal: report and stop rather than re-entering handle(). Re-entering recursed forever when
      // the translation bundle was unavailable, since the unresolved key fails this same guard on every
      // pass, and each pass logged another entry before overflowing the stack.
      this.loggingService.error(error);
      this.toastsService.show({
        message: UnknownErrorFallback,
        type: 'error',
      });
    }

    return throwError(() => error);
  }
}

// Global unhandled exception handler
@Injectable({ providedIn: 'root' })
export class OverseerErrorHandler implements ErrorHandler {
  private loggingService = inject(LoggingService);
  private errorHandlerService = inject(ErrorHandlerService);

  handleError(error: any): void {
    this.errorHandlerService.handle(error);
    this.loggingService.error(error);
  }
}
