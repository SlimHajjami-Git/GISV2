import { ChangeDetectorRef, Component, OnDestroy, OnInit } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Subject, Subscription, forkJoin, takeUntil, timer } from 'rxjs';
import { AdminLayoutComponent } from '../components/admin-layout.component';
import { AdminService, SystemErrorDetail, SystemErrorFilter, SystemErrorItem, SystemErrorSummary } from '../services/admin.service';
import { CORRELATION_HEADER } from '../../services/error-reporter.service';

/** Libellés des origines, regroupés comme dans le filtre. Mêmes termes que ErrorDiagnosis.cs. */
export const GROUPES_ORIGINES: { nom: string; origines: Record<string, string> }[] = [
  { nom: 'Application', origines: { api: 'Serveur applicatif (API)', ingest: 'Réception des trames GPS', frontend: 'Interface web' } },
  { nom: 'Infrastructure', origines: { database: 'Base de données', rabbitmq: 'Messagerie (RabbitMQ)', redis: 'Cache (Redis)', network: 'Réseau et hébergement' } },
  { nom: 'Équipements et tiers', origines: { device: 'Boîtier GPS', external: 'Service externe', request: 'Requête refusée' } },
];
export const ORIGINES: Record<string, string> = Object.assign({}, ...GROUPES_ORIGINES.map(g => g.origines));
export const GRAVITES: Record<string, string> = { critical: 'Critique', error: 'Erreur', warning: 'Avertissement' };
const SERVICES: Record<string, string> = { api: 'Serveur applicatif (API)', ingest: 'Réception des trames GPS', frontend: 'Navigateur' };
/** Noms techniques les plus courants du contexte ; les autres s'affichent tels quels. */
const CONTEXTE: Record<string, string> = {
  route: 'Route', duree_ms: 'Durée (ms)', methode: 'Méthode HTTP', statut: 'Statut HTTP', navigateur: 'Navigateur', logger: 'Module',
  protocol: 'Protocole', port: 'Port', peer: 'Adresse du boîtier', imei: 'IMEI', mat: 'MAT', payload: 'Trame reçue',
};
const FILTRE_INITIAL: SystemErrorFilter = { severity: 'grave', origin: '', hours: 24, resolved: false };

/**
 * Écran admin « Journal d'erreurs » (migration 070) : une ligne par problème, son origine (application,
 * infrastructure, boîtier…) et quoi faire. Les avertissements sont masqués par défaut. Un problème
 * résolu quitte la liste et y revient seul s'il se reproduit.
 */
@Component({
  selector: 'admin-errors',
  standalone: true,
  imports: [CommonModule, FormsModule, AdminLayoutComponent],
  template: `
    <admin-layout pageTitle="Journal d'erreurs">
      <div class="page">
        <div class="page-header">
          <div>
            <h2>Journal d'erreurs</h2>
            <p class="subtitle">Une ligne par problème. Un problème résolu revient ici s'il se reproduit.</p>
          </div>
          <div class="header-actions">
            <span class="sub" *ngIf="misAJour" role="status">Mis à jour à {{ misAJour | date:'HH:mm:ss' }}</span>
            <button type="button" class="btn" (click)="load()" [disabled]="loading">Actualiser</button>
          </div>
        </div>

        <div class="tiles" *ngIf="summary as s">
          <button type="button" class="tile critical" [class.on]="filtre.severity === 'critical'" (click)="parGravite('critical')">
            <b>{{ s.critical }}</b><span>Critiques</span></button>
          <button type="button" class="tile error" [class.on]="filtre.severity === 'error'" (click)="parGravite('error')">
            <b>{{ s.errors }}</b><span>Erreurs</span></button>
          <button type="button" class="tile warning" [class.on]="filtre.severity === 'warning'" (click)="parGravite('warning')">
            <b>{{ s.warnings }}</b><span>Avertissements</span></button>
          <button type="button" class="tile" [class.on]="filtre.origin === 'device'" (click)="parOrigine('device')">
            <b>{{ s.devices }}</b><span>Boîtiers en erreur</span></button>
        </div>

        <section class="card">
          <div class="filters">
            <label>Gravité
              <select [(ngModel)]="filtre.severity" (ngModelChange)="filtrer()">
                <option value="grave">Critiques et erreurs</option>
                <option value="critical">Critiques</option>
                <option value="error">Erreurs</option>
                <option value="warning">Avertissements</option>
                <option value="all">Toutes les gravités</option>
              </select>
            </label>
            <label>Origine
              <select [(ngModel)]="filtre.origin" (ngModelChange)="filtrer()">
                <option value="">Toutes les origines</option>
                <optgroup *ngFor="let g of groupes; trackBy: suiviGroupe" [label]="g.nom">
                  <option *ngFor="let o of g.origines | keyvalue: ordreDeclare; trackBy: suiviOrigine" [value]="o.key">{{ o.value }}</option>
                </optgroup>
              </select>
            </label>
            <label>État
              <select [(ngModel)]="filtre.resolved" (ngModelChange)="filtrer()">
                <option [ngValue]="false">À traiter</option>
                <option [ngValue]="true">Résolus</option>
              </select>
            </label>
            <label>Période
              <select [(ngModel)]="filtre.hours" (ngModelChange)="filtrer()">
                <option [ngValue]="1">Dernière heure</option>
                <option [ngValue]="24">24 heures</option>
                <option [ngValue]="168">7 jours</option>
                <option [ngValue]="720">30 jours</option>
                <option [ngValue]="0">Depuis toujours</option>
              </select>
            </label>
            <button type="button" class="btn" *ngIf="filtreModifie" (click)="reinitialiser()">Réinitialiser</button>
            <span class="sub count" *ngIf="!loadError">{{ total | number }} {{ total > 1 ? 'problèmes' : 'problème' }}</span>
          </div>

          <p class="failure" *ngIf="loadError" role="alert">{{ loadError }}</p>
          <p class="sub" *ngIf="loading && !items.length">Chargement…</p>
          <p class="empty" *ngIf="!loading && !loadError && !items.length">Aucun problème pour ces filtres.</p>

          <div class="table-wrap" *ngIf="items.length">
            <table>
              <thead><tr><th>Gravité</th><th>Origine</th><th>Problème</th><th>Boîtier / société</th><th class="num">Occurrences</th><th>Dernière occurrence</th></tr></thead>
              <tbody>
                <tr *ngFor="let e of items; trackBy: suiviErreur" [class.selected]="detail?.summary?.id === e.id" (click)="ouvrir(e)">
                  <td><span class="sev" [ngClass]="e.severity">{{ gravite(e.severity) }}</span></td>
                  <td class="origin"><b>{{ origine(e.origin) }}</b><div class="sub" *ngIf="e.responsible !== origine(e.origin)">{{ e.responsible }}</div></td>
                  <td class="problem">
                    <button type="button" class="link" (click)="ouvrir(e); $event.stopPropagation()">{{ e.message }}</button>
                    <div class="sub mono">{{ e.httpPath ? (e.httpMethod || '') + ' ' + e.httpPath + (e.httpStatus ? ' → ' + e.httpStatus : '') : e.component }}</div>
                  </td>
                  <td>
                    <ng-container *ngIf="e.deviceUid || e.mat"><b>{{ e.plate || 'Sans véhicule' }}</b><div class="sub mono id">{{ e.deviceUid || e.mat }}</div>
                      <div class="sub" *ngIf="e.affectedDevices > 1">{{ e.affectedDevices }} boîtiers concernés</div></ng-container>
                    <div class="sub">{{ e.companyName || (e.deviceUid || e.mat ? '' : '—') }}</div>
                  </td>
                  <td class="num">{{ e.occurrences | number }}</td>
                  <td>{{ e.lastSeenAt | date:'dd/MM/yyyy HH:mm' }}<div class="sub" *ngIf="e.reopenedCount">Réapparu {{ e.reopenedCount }} fois</div></td>
                </tr>
              </tbody>
            </table>
          </div>
          <div class="pager" *ngIf="total > pageSize">
            <button type="button" class="btn" [disabled]="page === 1 || loading" (click)="aller(page - 1)">Précédent</button>
            <span class="sub">Page {{ page }} sur {{ pages }}</span>
            <button type="button" class="btn" [disabled]="page >= pages || loading" (click)="aller(page + 1)">Suivant</button>
          </div>
        </section>
      </div>

      <div class="overlay" *ngIf="detail as d" (click)="fermer()">
        <aside class="drawer" role="dialog" aria-modal="true" aria-label="Détail de l'erreur" (click)="$event.stopPropagation()">
          <header>
            <div><span class="sev" [ngClass]="d.summary.severity">{{ gravite(d.summary.severity) }}</span>
              <span class="sub"> {{ origine(d.summary.origin) }} · {{ d.summary.code }}</span></div>
            <button type="button" class="btn" (click)="fermer()">Fermer</button>
          </header>
          <h3>{{ d.summary.message }}</h3>

          <div class="diagnosis">
            <h4>Cause probable : {{ d.diagnosis.responsible }}</h4>
            <p>{{ d.diagnosis.cause }}</p>
            <p><b>Action recommandée :</b> {{ d.diagnosis.action }}</p>
          </div>

          <dl>
            <ng-container *ngIf="d.summary.origin !== 'network' && (d.location || d.summary.component)"><dt>Emplacement</dt><dd class="mono">{{ d.summary.component }}<br *ngIf="d.location">{{ d.location }}</dd></ng-container>
            <ng-container *ngIf="d.summary.httpPath"><dt>Requête</dt><dd class="mono">{{ d.summary.httpMethod }} {{ d.summary.httpPath }} <span *ngIf="d.summary.httpStatus">→ {{ d.summary.httpStatus }}</span></dd></ng-container>
            <ng-container *ngIf="d.page"><dt>Écran</dt><dd class="mono">{{ d.page }}</dd></ng-container>
            <ng-container *ngIf="d.summary.deviceUid || d.summary.mat"><dt>Boîtier</dt>
              <dd>IMEI {{ d.summary.deviceUid || 'inconnu' }} · MAT {{ d.summary.mat || 'inconnu' }}<br>{{ d.summary.plate || 'Sans véhicule' }}
                <span *ngIf="d.summary.affectedDevices > 1"><br>Même problème sur {{ d.summary.affectedDevices }} boîtiers</span></dd></ng-container>
            <ng-container *ngIf="d.summary.companyName"><dt>Société</dt><dd>{{ d.summary.companyName }}</dd></ng-container>
            <ng-container *ngIf="d.userName"><dt>Dernier utilisateur</dt><dd>{{ d.userName }}</dd></ng-container>
            <dt>Détecté par</dt><dd>{{ service(d.summary.service) }}</dd>
            <dt>Fréquence</dt><dd>{{ d.summary.occurrences | number }} fois, du {{ d.summary.firstSeenAt | date:'dd/MM/yyyy HH:mm' }} au {{ d.summary.lastSeenAt | date:'dd/MM/yyyy HH:mm' }}</dd>
            <ng-container *ngIf="d.traceIds.length"><dt>Références de requête</dt><dd class="mono">{{ d.traceIds.join(', ') }}</dd></ng-container>
          </dl>

          <ng-container *ngIf="contexte.length"><h4>Contexte</h4>
            <dl class="context"><ng-container *ngFor="let c of contexte; trackBy: suiviContexte"><dt>{{ c[0] }}</dt><dd class="mono">{{ c[1] }}</dd></ng-container></dl></ng-container>
          <ng-container *ngIf="d.detail"><h4>Détail technique</h4><pre>{{ d.detail }}</pre></ng-container>

          <p class="failure" *ngIf="actionError" role="alert">{{ actionError }}</p>
          <footer>
            <button type="button" class="btn primary" (click)="basculer(d)">{{ d.resolvedAt ? 'Rouvrir' : 'Marquer comme résolu' }}</button>
            <button type="button" class="btn" (click)="copier(d)">{{ copie ? 'Copié' : 'Copier' }}</button>
          </footer>
        </aside>
      </div>
    </admin-layout>
  `,
  styles: [`
    .page { display: flex; flex-direction: column; gap: 16px; }
    .page-header { display: flex; justify-content: space-between; gap: 16px; flex-wrap: wrap; align-items: flex-end; }
    h2 { margin: 0; font-size: 20px; }
    .subtitle { margin: 4px 0 0; color: var(--adm-sub, #64748b); font-size: 13px; }
    .header-actions { display: flex; gap: 10px; align-items: center; font-size: 13px; }
    select { padding: 8px 10px; border: 1px solid var(--adm-border, #e5e7eb); border-radius: 10px; font-size: 13px; background: #fff; color: inherit; }
    .btn { padding: 8px 14px; border-radius: 10px; border: 1px solid var(--adm-border, #e5e7eb); background: #fff; cursor: pointer; font-size: 13px; color: inherit; }
    .btn:disabled { opacity: .5; cursor: default; }
    .btn.primary { background: #4f46e5; border-color: #4f46e5; color: #fff; }
    .tiles { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 12px; }
    .tile { text-align: left; background: #fff; border: 1px solid var(--adm-border, #e5e7eb); border-radius: 14px; padding: 14px 16px; cursor: pointer; color: inherit; }
    .tile b { display: block; font-size: 26px; font-variant-numeric: tabular-nums; }
    .tile span { font-size: 13px; color: var(--adm-sub, #64748b); }
    .tile.critical b { color: #b91c1c; } .tile.error b { color: #c2410c; } .tile.warning b { color: #a16207; }
    .tile.on { border-color: #4f46e5; box-shadow: 0 0 0 1px #4f46e5; }
    .card { background: var(--adm-card, #fff); border: 1px solid var(--adm-border, #e5e7eb); border-radius: 14px; padding: 16px 18px; }
    .filters { display: flex; gap: 12px; flex-wrap: wrap; align-items: flex-end; margin-bottom: 12px; }
    .filters label { display: flex; flex-direction: column; gap: 4px; flex: 0 1 210px; min-width: 150px; font-size: 12px; font-weight: 600; color: var(--adm-sub, #64748b); }
    .filters select { width: 100%; font-weight: 400; color: var(--adm-ink, #0f172a); }
    .count { margin-left: auto; padding: 8px 0; white-space: nowrap; }
    select:focus-visible, .btn:focus-visible, .tile:focus-visible, .link:focus-visible { outline: 2px solid #4f46e5; outline-offset: 2px; }
    .origin { min-width: 150px; }
    .table-wrap { overflow-x: auto; }
    table { width: 100%; border-collapse: collapse; font-size: 13px; }
    th { text-align: left; font-size: 12px; color: var(--adm-sub, #64748b); padding: 8px; border-bottom: 1px solid var(--adm-border, #e5e7eb); white-space: nowrap; }
    td { padding: 10px 8px; border-bottom: 1px solid var(--adm-border, #e5e7eb); vertical-align: top; }
    tbody tr { cursor: pointer; } tbody tr:hover, tr.selected { background: #f8fafc; }
    .num { text-align: right; font-variant-numeric: tabular-nums; }
    .problem { min-width: 260px; max-width: 520px; }
    .link { border: 0; background: none; padding: 0; text-align: left; font: inherit; color: inherit; cursor: pointer; overflow-wrap: anywhere; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
    .sub { color: var(--adm-sub, #64748b); font-size: 12px; overflow-wrap: anywhere; }
    .mono { font-family: ui-monospace, Menlo, monospace; font-size: 12px; overflow-wrap: anywhere; }
    .id { white-space: nowrap; }
    .sev { display: inline-block; padding: 3px 9px; border-radius: 999px; font-size: 12px; font-weight: 600; white-space: nowrap; }
    .sev.critical { background: #b91c1c; color: #fff; } .sev.error { background: #ffedd5; color: #9a3412; } .sev.warning { background: #fef9c3; color: #854d0e; }
    .empty { padding: 28px 0; text-align: center; color: var(--adm-sub, #64748b); font-size: 13.5px; margin: 0; }
    .failure { color: #b91c1c; font-size: 13px; }
    .pager { display: flex; gap: 12px; align-items: center; justify-content: flex-end; margin-top: 12px; }
    .overlay { position: fixed; inset: 0; background: rgba(15,23,42,.4); z-index: 200; display: flex; justify-content: flex-end; }
    .drawer { width: min(680px, 100%); height: 100%; overflow-y: auto; background: #fff; padding: 20px 24px; box-sizing: border-box; }
    .drawer header { display: flex; justify-content: space-between; align-items: center; gap: 12px; }
    .drawer h3 { font-size: 16px; margin: 14px 0; overflow-wrap: anywhere; } .drawer h4 { font-size: 13px; margin: 18px 0 8px; }
    .diagnosis { background: #eef2ff; border-radius: 12px; padding: 12px 16px; font-size: 13.5px; } .diagnosis h4 { margin: 0 0 6px; font-size: 13.5px; } .diagnosis p { margin: 4px 0; }
    dl { display: grid; grid-template-columns: 140px minmax(0, 1fr); gap: 8px 12px; font-size: 13px; margin: 16px 0 0; }
    dt { color: var(--adm-sub, #64748b); overflow-wrap: anywhere; } dd { margin: 0; overflow-wrap: anywhere; } .context { margin: 0; }
    pre { background: #0f172a; color: #e2e8f0; padding: 12px; border-radius: 10px; font-size: 11.5px; overflow: auto; max-height: 360px; white-space: pre-wrap; overflow-wrap: anywhere; }
    footer { display: flex; gap: 10px; margin-top: 18px; flex-wrap: wrap; }
    @media (max-width: 560px) { dl { grid-template-columns: 1fr; gap: 2px; } dd { margin-bottom: 8px; } }
  `],
  host: { '(document:keydown.escape)': 'fermer()' },
})
export class AdminErrorsComponent implements OnInit, OnDestroy {
  readonly groupes = GROUPES_ORIGINES;
  readonly pageSize = 50;

  filtre: SystemErrorFilter = { ...FILTRE_INITIAL };
  summary: SystemErrorSummary | null = null;
  items: SystemErrorItem[] = [];
  detail: SystemErrorDetail | null = null;
  contexte: [string, string][] = [];
  total = 0;
  page = 1;
  loading = false;
  loadError = '';
  actionError = '';
  copie = false;
  misAJour: Date | null = null;

  private readonly destroy$ = new Subject<void>();
  private requete?: Subscription;

  constructor(private readonly admin: AdminService, private readonly cdr: ChangeDetectorRef) {}

  get pages(): number { return Math.max(1, Math.ceil(this.total / this.pageSize)); }

  get filtreModifie(): boolean {
    return (Object.keys(FILTRE_INITIAL) as (keyof SystemErrorFilter)[]).some(k => this.filtre[k] !== FILTRE_INITIAL[k]);
  }

  gravite = (g: string) => GRAVITES[g] ?? g;
  origine = (o: string) => ORIGINES[o] ?? o;
  service = (s: string) => SERVICES[s] ?? s;
  suiviErreur = (_: number, e: SystemErrorItem) => e.id;
  suiviGroupe = (_: number, g: { nom: string }) => g.nom;
  suiviOrigine = (_: number, o: { key: string }) => o.key;
  /** keyvalue trie par clé : on garde l'ordre déclaré. */
  ordreDeclare = () => 0;
  suiviContexte = (_: number, c: [string, string]) => c[0];

  ngOnInit(): void {
    // Onglet caché : inutile d'interroger le serveur.
    timer(0, 30_000).pipe(takeUntil(this.destroy$)).subscribe(i => { if (i === 0 || !document.hidden) this.load(); });
  }

  ngOnDestroy(): void {
    this.requete?.unsubscribe();
    this.destroy$.next();
    this.destroy$.complete();
  }

  load(): void {
    // Une réponse en retard ne doit pas remplacer celle du dernier filtre.
    this.requete?.unsubscribe();
    this.loading = true;
    this.requete = forkJoin({
      liste: this.admin.getSystemErrors(this.filtre, this.page, this.pageSize),
      resume: this.admin.getSystemErrorSummary(this.filtre.hours),
    }).subscribe({
      next: ({ liste, resume }) => {
        this.items = liste.items;
        this.total = liste.total;
        this.summary = resume;
        this.loadError = '';
        this.misAJour = new Date();
        this.loading = false;
        this.cdr.markForCheck();
      },
      error: (err) => {
        this.items = [];
        this.total = 0;
        this.loading = false;
        // Sans référence, la réponse ne vient pas de l'API.
        this.loadError = err?.status === 0 || (err?.status >= 500 && !err.headers?.get(CORRELATION_HEADER))
          ? "L'API ne répond pas : elle est arrêtée ou en redémarrage."
          : err?.status === 500
          ? "Le journal ne répond pas. La migration 070_journal_erreurs.sql a-t-elle été jouée sur cette base ?"
          : err?.error?.message || "Impossible de charger le journal d'erreurs.";
        this.cdr.markForCheck();
      },
    });
  }

  filtrer(): void { this.page = 1; this.load(); }
  reinitialiser(): void { this.filtre = { ...FILTRE_INITIAL }; this.filtrer(); }
  aller(page: number): void { this.page = page; this.load(); }
  parGravite(g: string): void { this.filtre.severity = this.filtre.severity === g ? 'grave' : g; this.filtrer(); }
  parOrigine(o: string): void { this.filtre.origin = this.filtre.origin === o ? '' : o; this.filtrer(); }

  ouvrir(e: SystemErrorItem): void {
    this.actionError = '';
    this.copie = false;
    this.admin.getSystemError(e.id).pipe(takeUntil(this.destroy$)).subscribe({
      next: (d) => { this.detail = d; this.contexte = this.lireContexte(d.context); this.cdr.markForCheck(); },
      error: (err) => { this.loadError = err?.error?.message || "Impossible d'ouvrir cette erreur."; this.cdr.markForCheck(); },
    });
  }

  fermer(): void { this.detail = null; }

  basculer(d: SystemErrorDetail): void {
    this.actionError = '';
    this.admin.setSystemErrorResolved(d.summary.id, !d.resolvedAt).pipe(takeUntil(this.destroy$)).subscribe({
      next: () => { this.fermer(); this.load(); },
      error: (err) => { this.actionError = err?.error?.message || "L'état n'a pas pu être changé."; this.cdr.markForCheck(); },
    });
  }

  async copier(d: SystemErrorDetail): Promise<void> {
    this.actionError = '';
    const s = d.summary;
    const texte = [
      `[${this.gravite(s.severity)}] ${s.message}`,
      `Origine : ${this.origine(s.origin)} (${s.code}), détecté par : ${this.service(s.service)}`,
      `Cause probable : ${d.diagnosis.responsible}. ${d.diagnosis.cause}`,
      d.location && `Emplacement : ${s.component} — ${d.location}`,
      s.httpPath && `Requête : ${s.httpMethod ?? ''} ${s.httpPath} → ${s.httpStatus ?? '?'}`,
      (s.deviceUid || s.mat) && `Boîtier : IMEI ${s.deviceUid ?? '?'} MAT ${s.mat ?? '?'} (${s.plate ?? 'sans véhicule'})`,
      `Fréquence : ${s.occurrences} fois, dernière occurrence ${s.lastSeenAt}`,
      d.traceIds.length && `Références : ${d.traceIds.join(', ')}`,
      ...this.contexte.map(([k, v]) => `${k} : ${v}`),
      d.detail && `\n${d.detail}`,
    ].filter(Boolean).join('\n');
    try {
      await navigator.clipboard.writeText(texte);
      this.copie = true;
    } catch {
      this.actionError = 'La copie est bloquée par le navigateur.';
    }
    this.cdr.markForCheck();
  }

  private lireContexte(json: string | null): [string, string][] {
    try {
      return Object.entries(JSON.parse(json || '{}')).filter(([, v]) => v !== null && v !== '').map(([k, v]) => [CONTEXTE[k] ?? k, String(v)]);
    } catch {
      return [];
    }
  }
}
