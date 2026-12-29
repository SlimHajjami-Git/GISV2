import { ChangeDetectorRef, Component, OnDestroy, OnInit } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Subscription } from 'rxjs';
import { AdminLayoutComponent } from '../components/admin-layout.component';
import { AdminService, SubscriptionMessageItem } from '../services/admin.service';

/** Libellés des messages d'abonnement. Mêmes clés que SubscriptionReminders côté API. */
export const TYPES_RELANCE: Record<string, string> = {
  'essai_j-1': 'Essai — veille de la fin',
  'essai_j': 'Essai — fin et suspension',
  'essai_j+7': 'Essai — relance J+7',
  'essai_j+21': 'Essai — relance J+21',
  'essai_j+27': 'Essai — dernier rappel avant suppression',
  'abonnement_j-7': 'Abonnement — rappel J-7',
  'abonnement_j-1': 'Abonnement — rappel J-1',
  'abonnement_j': 'Abonnement — échéance',
  'abonnement_j+7': 'Abonnement — suspension',
  'abonnement_j+15': 'Abonnement — relance J+15',
  'abonnement_j+30': 'Abonnement — relance J+30',
  'abonnement_j+60': 'Abonnement — relance J+60',
  'abonnement_j+83': 'Abonnement — dernier avis avant suppression',
  'paiement_confirme': 'Paiement confirmé',
  'paiement_refuse': 'Paiement refusé',
};
export const STATUTS_ENVOI: Record<string, string> = { sent: 'Envoyé', failed: 'Échec', pending: 'En attente', cancelled: 'Annulé' };
export const STATUTS_ABONNEMENT: Record<string, string> = { trial: 'Essai gratuit', active: 'Actif', grace: 'Période de grâce', suspended: 'Suspendu' };

/**
 * Écran admin « Relances abonnement » (migration 072) : historique en LECTURE SEULE des messages
 * envoyés aux clients GPA. Aucune action ici, les relances partent seules.
 */
@Component({
  selector: 'admin-relances',
  standalone: true,
  imports: [CommonModule, FormsModule, AdminLayoutComponent],
  template: `
    <admin-layout pageTitle="Relances abonnement">
      <div class="page">
        <div class="page-header">
          <div>
            <h2>Relances abonnement</h2>
            <p class="subtitle">Messages envoyés automatiquement aux clients de l'offre GPA. Consultation seule.</p>
          </div>
          <button type="button" class="btn" (click)="load()" [disabled]="loading">Actualiser</button>
        </div>

        <section class="card">
          <div class="filters">
            <label>Société ou adresse
              <input type="search" [(ngModel)]="recherche" (keyup.enter)="filtrer()" (search)="filtrer()" placeholder="Rechercher puis Entrée" />
            </label>
            <label>Envoi
              <select [(ngModel)]="statut" (ngModelChange)="filtrer()">
                <option value="">Tous</option>
                <option value="sent">Envoyés</option>
                <option value="failed">En échec</option>
                <option value="pending">En attente</option>
                <option value="cancelled">Annulés</option>
              </select>
            </label>
            <span class="sub count" *ngIf="!erreur">{{ total | number }} {{ total > 1 ? 'messages' : 'message' }}</span>
          </div>

          <p class="failure" *ngIf="erreur" role="alert">{{ erreur }}</p>
          <p class="sub" *ngIf="loading && !items.length">Chargement…</p>
          <p class="empty" *ngIf="!loading && !erreur && !items.length">Aucun message pour ces filtres.</p>

          <div class="table-wrap" *ngIf="items.length">
            <table>
              <thead><tr><th>Date et heure</th><th>Société</th><th>Destinataire</th><th>Message</th><th>Envoi</th><th>Abonnement</th></tr></thead>
              <tbody>
                <tr *ngFor="let m of items; trackBy: suivi">
                  <td class="date">{{ (m.sentAt || m.lastAttemptAt || m.createdAt) | date:'dd/MM/yyyy HH:mm' }}</td>
                  <td><b>{{ m.companyName }}</b></td>
                  <td class="adresse">{{ m.recipientEmail }}</td>
                  <td>{{ type(m.kind) }}</td>
                  <td><span class="etat" [ngClass]="m.status">{{ envoi(m.status) }}</span>
                    <div class="sub" *ngIf="m.status === 'failed'">{{ m.attempts }} essai{{ m.attempts > 1 ? 's' : '' }} — {{ m.lastError }}</div></td>
                  <td>{{ abonnement(m.subscriptionStatus) }}</td>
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
    </admin-layout>
  `,
  styles: [`
    .page { display: flex; flex-direction: column; gap: 16px; }
    .page-header { display: flex; justify-content: space-between; gap: 16px; flex-wrap: wrap; align-items: flex-end; }
    h2 { margin: 0; font-size: 20px; }
    .subtitle { margin: 4px 0 0; color: var(--adm-sub, #64748b); font-size: 13px; }
    input, select { padding: 8px 10px; border: 1px solid var(--adm-border, #e5e7eb); border-radius: 10px; font-size: 13px; font-weight: 400; background: #fff; color: var(--adm-ink, #0f172a); width: 100%; box-sizing: border-box; }
    .btn { padding: 8px 14px; border-radius: 10px; border: 1px solid var(--adm-border, #e5e7eb); background: #fff; cursor: pointer; font-size: 13px; color: inherit; }
    .btn:disabled { opacity: .5; cursor: default; }
    input:focus-visible, select:focus-visible, .btn:focus-visible { outline: 2px solid #4f46e5; outline-offset: 2px; }
    .card { background: var(--adm-card, #fff); border: 1px solid var(--adm-border, #e5e7eb); border-radius: 14px; padding: 16px 18px; }
    .filters { display: flex; gap: 12px; flex-wrap: wrap; align-items: flex-end; margin-bottom: 12px; }
    .filters label { display: flex; flex-direction: column; gap: 4px; flex: 0 1 240px; min-width: 150px; font-size: 12px; font-weight: 600; color: var(--adm-sub, #64748b); }
    .count { margin-left: auto; padding: 8px 0; white-space: nowrap; }
    .table-wrap { overflow-x: auto; }
    table { width: 100%; border-collapse: collapse; font-size: 13px; }
    th { text-align: left; font-size: 12px; color: var(--adm-sub, #64748b); padding: 8px; border-bottom: 1px solid var(--adm-border, #e5e7eb); white-space: nowrap; }
    td { padding: 10px 8px; border-bottom: 1px solid var(--adm-border, #e5e7eb); vertical-align: top; }
    .date { white-space: nowrap; font-variant-numeric: tabular-nums; }
    .adresse, .sub { overflow-wrap: anywhere; }
    .sub { color: var(--adm-sub, #64748b); font-size: 12px; }
    .etat { display: inline-block; padding: 3px 9px; border-radius: 999px; font-size: 12px; font-weight: 600; white-space: nowrap; background: #e2e8f0; color: #334155; }
    .etat.sent { background: #dcfce7; color: #166534; } .etat.failed { background: #fee2e2; color: #991b1b; } .etat.pending { background: #fef9c3; color: #854d0e; }
    .empty { padding: 28px 0; text-align: center; color: var(--adm-sub, #64748b); font-size: 13.5px; margin: 0; }
    .failure { color: #b91c1c; font-size: 13px; }
    .pager { display: flex; gap: 12px; align-items: center; justify-content: flex-end; margin-top: 12px; }
  `],
})
export class AdminRelancesComponent implements OnInit, OnDestroy {
  readonly pageSize = 50;
  recherche = '';
  statut = '';
  items: SubscriptionMessageItem[] = [];
  total = 0;
  page = 1;
  loading = false;
  erreur = '';
  private requete?: Subscription;

  constructor(private readonly admin: AdminService, private readonly cdr: ChangeDetectorRef) {}

  get pages(): number { return Math.max(1, Math.ceil(this.total / this.pageSize)); }

  type = (k: string) => TYPES_RELANCE[k] ?? k;
  envoi = (s: string) => STATUTS_ENVOI[s] ?? s;
  abonnement = (s: string | null) => (s ? STATUTS_ABONNEMENT[s] ?? s : '—');
  suivi = (_: number, m: SubscriptionMessageItem) => m.id;

  ngOnInit(): void { this.load(); }
  ngOnDestroy(): void { this.requete?.unsubscribe(); }

  filtrer(): void { this.page = 1; this.load(); }
  aller(page: number): void { this.page = page; this.load(); }

  load(): void {
    // Une réponse en retard ne doit pas remplacer celle du dernier filtre.
    this.requete?.unsubscribe();
    this.loading = true;
    this.requete = this.admin.getSubscriptionMessages(this.statut, this.recherche, this.page, this.pageSize).subscribe({
      next: (r) => {
        this.items = r.items;
        this.total = r.total;
        this.erreur = '';
        this.loading = false;
        this.cdr.markForCheck();
      },
      error: (err) => {
        this.items = [];
        this.total = 0;
        this.loading = false;
        this.erreur = err?.error?.message || "Impossible de charger l'historique des relances.";
        this.cdr.markForCheck();
      },
    });
  }
}
