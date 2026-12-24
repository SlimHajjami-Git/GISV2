import { TestBed, fakeAsync, tick } from '@angular/core/testing';
import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ErrorReporterService, errorReportingInterceptor } from './error-reporter.service';

/** Journal d'erreurs (migration 070) : le navigateur ne remonte que ce que l'API n'a pas pu voir. */
describe('ErrorReporterService', () => {
  let fetchMock: jest.Mock;
  const envois = () => fetchMock.mock.calls.flatMap(c => JSON.parse(c[1].body).errors);

  beforeEach(() => {
    localStorage.clear();
    fetchMock = jest.fn().mockResolvedValue({ status: 202 });
    (globalThis as any).fetch = fetchMock;
    TestBed.configureTestingModule({
      providers: [provideHttpClient(withInterceptors([errorReportingInterceptor])), provideHttpClientTesting()],
    });
  });
  afterEach(() => localStorage.clear());

  it('une erreur JavaScript part une seule fois, même répétée', fakeAsync(() => {
    const service = TestBed.inject(ErrorReporterService);
    for (let i = 0; i < 5; i++) service.reportException(new TypeError('x is undefined'));
    tick(3000);
    expect(envois()).toHaveLength(1);
    expect(envois()[0]).toMatchObject({ kind: 'javascript', message: 'TypeError: x is undefined' });
  }));

  it("un 500 rendu par l'API n'est pas renvoyé : elle l'a déjà journalisé", fakeAsync(() => {
    TestBed.inject(HttpClient).get('/api/vehicles').subscribe({ error: () => {} });
    TestBed.inject(HttpTestingController).expectOne('/api/vehicles')
      .flush({}, { status: 500, statusText: 'x', headers: { 'X-Correlation-Id': 'abc12345' } });
    tick(3000);
    expect(fetchMock).not.toHaveBeenCalled();
  }));

  it("une 502 du serveur web et une API muette sont remontées, sans les paramètres de l'adresse", fakeAsync(() => {
    const http = TestBed.inject(HttpClient);
    const ctrl = TestBed.inject(HttpTestingController);
    http.get('/api/vehicles?token=secret').subscribe({ error: () => {} });
    ctrl.expectOne('/api/vehicles?token=secret').flush('', { status: 502, statusText: 'Bad Gateway' });
    http.get('/api/drivers').subscribe({ error: () => {} });
    ctrl.expectOne('/api/drivers').error(new ProgressEvent('error'));
    tick(3000);
    expect(envois().map((e: any) => [e.kind, e.path])).toEqual([['gateway_error', '/api/vehicles'], ['api_unreachable', '/api/drivers']]);
  }));

  it("API injoignable : l'erreur attend dans localStorage puis part à son retour", async () => {
    // Horloge Jest et non fakeAsync : zone.js ne suit pas le rejet d'un await natif.
    jest.useFakeTimers();
    try {
      fetchMock.mockRejectedValueOnce(new TypeError('Failed to fetch'));
      TestBed.inject(ErrorReporterService).reportException(new Error('panne'));
      await jest.advanceTimersByTimeAsync(3000);
      expect(JSON.parse(localStorage.getItem('pending_client_errors')!)).toHaveLength(1);
      await jest.advanceTimersByTimeAsync(60_000);
      expect(fetchMock).toHaveBeenCalledTimes(2);
      expect(localStorage.getItem('pending_client_errors')).toBeNull();
    } finally {
      jest.useRealTimers();
    }
  });

  it('un échec HTTP non rattrapé par un écran ne compte pas comme une erreur JavaScript', fakeAsync(() => {
    TestBed.inject(ErrorReporterService).reportException({ rejection: new HttpErrorResponse({ status: 500 }) });
    tick(3000);
    expect(fetchMock).not.toHaveBeenCalled();
  }));
});
