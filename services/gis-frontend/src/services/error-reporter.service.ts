import { ErrorHandler, Injectable, inject } from '@angular/core';
import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { catchError, throwError } from 'rxjs';
import { environment } from '../environments/environment';

export type ClientErrorKind = 'javascript' | 'chunk_load' | 'api_unreachable' | 'offline' | 'gateway_error';

export interface ClientError {
  kind: ClientErrorKind;
  message: string;
  stack?: string;
  page: string;
  method?: string;
  path?: string;
  status?: number;
  occurredAt: string;
}

/** Posé par l'API sur chaque réponse : s'il manque, l'API n'a jamais traité la requête. */
export const CORRELATION_HEADER = 'X-Correlation-Id';

const STORAGE_KEY = 'pending_client_errors';
const MAX_QUEUE = 30;
const BATCH = 10;
const SEND_DELAY_MS = 3000;
const RETRY_DELAY_MS = 60_000;
/** Le même message n'est pas renvoyé avant ce délai : un écran peut planter à chaque rafraîchissement. */
const REPEAT_MS = 60_000;

/**
 * Remonte au journal d'erreurs (migration 070) ce que le serveur ne peut PAS voir : une erreur
 * JavaScript, ou un appel auquel l'API n'a pas répondu. Les erreurs que l'API a traitées (400, 500…)
 * y sont déjà : les renvoyer d'ici les compterait deux fois.
 *
 * `fetch` et non HttpClient : l'intercepteur d'authentification déconnecterait l'utilisateur sur un
 * 401, et un échec d'envoi se signalerait lui-même. Si l'API est injoignable, les erreurs attendent
 * dans localStorage.
 */
@Injectable({ providedIn: 'root' })
export class ErrorReporterService {
  private queue: ClientError[] = this.restore();
  private readonly lastSeen = new Map<string, number>();
  private timer: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    if (this.queue.length) this.schedule(SEND_DELAY_MS);
  }

  reportException(error: unknown): void {
    // Un échec HTTP non rattrapé est l'affaire de l'intercepteur, qui l'a déjà vu.
    const cause = (error as { rejection?: unknown })?.rejection ?? error;
    if (cause instanceof HttpErrorResponse) return;

    const message = cause instanceof Error ? `${cause.name}: ${cause.message}` : String(cause);
    const chunk = /ChunkLoadError|Loading chunk|dynamically imported module|Importing a module script failed/i.test(message);
    this.add({ kind: chunk ? 'chunk_load' : 'javascript', message, stack: cause instanceof Error ? cause.stack : undefined });
  }

  reportHttp(error: HttpErrorResponse, method: string, url: string): void {
    const path = url.split('?')[0];
    if (error.status === 0) {
      const offline = navigator.onLine === false;
      this.add({
        kind: offline ? 'offline' : 'api_unreachable',
        message: offline ? "Le navigateur n'avait plus de connexion Internet" : "L'API n'a pas répondu",
        method, path, status: 0,
      });
    } else if (error.status >= 500 && !error.headers?.get(CORRELATION_HEADER)) {
      this.add({ kind: 'gateway_error', message: `Réponse ${error.status} du serveur web : l'API n'a pas traité la requête`, method, path, status: error.status });
    }
  }

  private add(e: Omit<ClientError, 'page' | 'occurredAt'>): void {
    const now = Date.now();
    const key = `${e.kind}|${e.message}`;
    if (now - (this.lastSeen.get(key) ?? 0) < REPEAT_MS) return;
    if (this.lastSeen.size > 200) this.lastSeen.clear();
    this.lastSeen.set(key, now);

    this.queue.push({
      ...e,
      message: e.message.slice(0, 1000),
      stack: e.stack?.slice(0, 5000),
      // Sans les paramètres : un lien de réinitialisation y porte son jeton.
      page: location.pathname,
      occurredAt: new Date(now).toISOString(),
    });
    if (this.queue.length > MAX_QUEUE) this.queue.shift();
    this.save();
    this.schedule(SEND_DELAY_MS);
  }

  private schedule(delay: number): void {
    if (this.timer) return;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.flush();
    }, delay);
  }

  private async flush(): Promise<void> {
    const batch = this.queue.slice(0, BATCH);
    if (!batch.length) return;
    let delay = RETRY_DELAY_MS;
    try {
      const token = localStorage.getItem(location.pathname.startsWith('/admin') ? 'admin_token' : 'auth_token');
      const response = await fetch(`${environment.apiUrl}/client-errors`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
        body: JSON.stringify({ errors: batch }),
      });
      // 429 ou 5xx : plus tard. Tout autre refus serait identique la fois suivante : on abandonne.
      if (response.status !== 429 && response.status < 500) {
        this.queue = this.queue.filter(e => !batch.includes(e));
        this.save();
        delay = SEND_DELAY_MS;
      }
    } catch {
      // API injoignable : la file reste dans localStorage.
    }
    if (this.queue.length) this.schedule(delay);
  }

  private restore(): ClientError[] {
    try {
      const saved = JSON.parse(localStorage.getItem(STORAGE_KEY) || '[]');
      return Array.isArray(saved) ? saved.slice(-MAX_QUEUE) : [];
    } catch {
      return [];
    }
  }

  private save(): void {
    try {
      if (this.queue.length) localStorage.setItem(STORAGE_KEY, JSON.stringify(this.queue));
      else localStorage.removeItem(STORAGE_KEY);
    } catch {
      // Stockage plein ou interdit : la file reste en mémoire.
    }
  }
}

/** Erreurs JavaScript d'Angular : console comme avant, plus le journal. */
@Injectable()
export class ReportingErrorHandler extends ErrorHandler {
  private readonly reporter = inject(ErrorReporterService);

  override handleError(error: unknown): void {
    super.handleError(error);
    this.reporter.reportException(error);
  }
}

/** À placer EN PREMIER : il voit alors le résultat final, après la reprise d'authInterceptor sur 401. */
export const errorReportingInterceptor: HttpInterceptorFn = (req, next) => {
  if (!req.url.startsWith(environment.apiUrl)) return next(req);
  const reporter = inject(ErrorReporterService);
  return next(req).pipe(
    catchError((error: unknown) => {
      if (error instanceof HttpErrorResponse) reporter.reportHttp(error, req.method, req.url);
      return throwError(() => error);
    }),
  );
};
