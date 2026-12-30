import { Component, OnInit, OnDestroy, ChangeDetectorRef, inject } from '@angular/core';
import { Subject } from 'rxjs';
import { takeUntil } from 'rxjs/operators';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { AdminLayoutComponent } from '../components/admin-layout.component';
import { CompanyResetResult } from '../services/admin.service';
import { AdminService, Client, AdminVehicle, Role, SystemUser } from '../services/admin.service';
import { aideSaisieCredit, creditDepuisFiche, parseScanCreditInput, saisieInitialeCredit, SCAN_CREDIT_DEFAULT, SCAN_CREDIT_MAX } from './scan-quota.helpers';
import { CreditIaBarComponent } from '../../components/shared/credit-ia-bar.component';
import { CreditIa, formatJetons, libelleRecharge, LigneVentilation, ventilationCredit } from '../../components/shared/credit-ia.helpers';
import { driverAccountsPreviewText, driverAccountsResultText, keptUsersText } from './company-reset.helpers';
import { environment } from '../../environments/environment';
import { AuthService } from '../../services/auth.service';
import { VehiclePopupComponent } from '../../components/shared/vehicle-popup.component';
import { gpsDeviceIdToSend, releaseSuggestedDeviceId, trimIdentifier } from './vehicle-gps-save.helpers';
import { PermissionEditorComponent } from '../components/permission-editor.component';

type CompanyRole = Role & { userCount?: number };

@Component({
  selector: 'admin-company-details',
  standalone: true,
  imports: [CommonModule, FormsModule, AdminLayoutComponent, VehiclePopupComponent, PermissionEditorComponent, CreditIaBarComponent],
  template: `
    <admin-layout [pageTitle]="company?.name || 'Détails Société'">
      <div *ngIf="loading" class="loading-container">
        <div class="loading-spinner"></div>
        <p>Chargement...</p>
      </div>
      
      <div class="company-details-page" *ngIf="!loading && company">
        <!-- Breadcrumb -->
        <div class="breadcrumb">
          <a (click)="goBack()">
            <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
              <path d="M15 18l-6-6 6-6"/>
            </svg>
            Sociétés
          </a>
          <span class="separator">/</span>
          <span class="current">{{ company.name }}</span>
        </div>

        <!-- Company Header Card -->
        <div class="company-header-card">
          <div class="company-avatar">{{ company.name?.charAt(0) || 'C' }}</div>
          <div class="company-info">
            <div class="company-title">
              <h1>{{ company.name }}</h1>
              <span class="status-badge" [class]="company.status">{{ company.status | titlecase }}</span>
            </div>
            <div class="company-meta">
              <span class="meta-item">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <path d="M4 4h16c1.1 0 2 .9 2 2v12c0 1.1-.9 2-2 2H4c-1.1 0-2-.9-2-2V6c0-1.1.9-2 2-2z"/>
                  <polyline points="22,6 12,13 2,6"/>
                </svg>
                {{ company.email }}
              </span>
              <span class="meta-item" *ngIf="company.phone">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <path d="M22 16.92v3a2 2 0 0 1-2.18 2 19.79 19.79 0 0 1-8.63-3.07 19.5 19.5 0 0 1-6-6 19.79 19.79 0 0 1-3.07-8.67A2 2 0 0 1 4.11 2h3a2 2 0 0 1 2 1.72"/>
                </svg>
                {{ company.phone }}
              </span>
              <span class="meta-item">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <rect x="3" y="4" width="18" height="18" rx="2" ry="2"/><line x1="16" y1="2" x2="16" y2="6"/><line x1="8" y1="2" x2="8" y2="6"/><line x1="3" y1="10" x2="21" y2="10"/>
                </svg>
                Créé le {{ formatDate(company.createdAt) }}
              </span>
            </div>
          </div>
          <div class="company-actions">
            <button class="btn-secondary" (click)="editCompany()">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7"/>
                <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z"/>
              </svg>
              Modifier
            </button>
            <!-- Suspension abonnement : coupe l'accès de TOUTE la société (403 sur
                 chaque requête + refus de login) jusqu'à réactivation. -->
            <button *ngIf="company.status !== 'suspended'" class="btn-suspend" (click)="toggleSuspension(false)" [disabled]="togglingStatus">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="4" y="10" width="16" height="10" rx="2"/><path d="M8 10V7a4 4 0 0 1 8 0v3"/></svg>
              {{ togglingStatus ? '…' : 'Suspendre l\\'abonnement' }}
            </button>
            <button *ngIf="company.status === 'suspended'" class="btn-reactivate" (click)="toggleSuspension(true)" [disabled]="togglingStatus">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M8 11V7a4 4 0 0 1 8 0"/><rect x="4" y="11" width="16" height="9" rx="2"/></svg>
              {{ togglingStatus ? '…' : 'Réactiver l\\'abonnement' }}
            </button>
            <!-- Remise à zéro : vide TOUT le contenu de la société (véhicules, dépenses, entretien,
                 accidents, notifications, journal…) mais garde la société, son abonnement, ses
                 utilisateurs, ses rôles et ses boîtiers. Aperçu chiffré, puis nom à ressaisir. -->
            <button class="btn-reset-data" *ngIf="!restreint" (click)="openResetModal()" [disabled]="resetLoading">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/><path d="M9 6V4a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2"/></svg>
              Réinitialiser les données
            </button>
          </div>
        </div>

        <!-- Stats Cards -->
        <div class="stats-grid">
          <div class="stat-card">
            <div class="stat-icon vehicles">
              <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5a2 2 0 0 1-2 2h-5"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
              </svg>
            </div>
            <div class="stat-content">
              <span class="stat-value">{{ company.currentVehicles }}<span class="stat-max">/{{ company.maxVehicles }}</span></span>
              <span class="stat-label">Véhicules</span>
            </div>
          </div>
          <div class="stat-card">
            <div class="stat-icon users">
              <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>
              </svg>
            </div>
            <div class="stat-content">
              <span class="stat-value">{{ company.currentUsers }}</span>
              <span class="stat-label">Utilisateurs</span>
            </div>
          </div>
          <div class="stat-card">
            <div class="stat-icon roles">
              <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>
              </svg>
            </div>
            <div class="stat-content">
              <span class="stat-value">{{ roles.length }}</span>
              <span class="stat-label">Rôles</span>
            </div>
          </div>
          <div class="stat-card">
            <div class="stat-icon subscription">
              <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M21 4H3c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h18c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2z"/><path d="M1 10h22"/>
              </svg>
            </div>
            <div class="stat-content">
              <span class="stat-value plan">{{ company.subscriptionName || 'Aucun' }}</span>
              <span class="stat-label">Plan actif</span>
            </div>
          </div>
        </div>

        <!-- Crédit IA mensuel du scan de factures, en jetons (22/09/2026 — avant : un
             nombre de scans). Même barre et mêmes seuils que l'écran client. -->
        <div class="scan-quota-card">
          <div class="scan-quota-head">
            <div class="scan-quota-icon">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                <path d="M3 7V5a2 2 0 0 1 2-2h2M17 3h2a2 2 0 0 1 2 2v2M21 17v2a2 2 0 0 1-2 2h-2M7 21H5a2 2 0 0 1-2-2v-2"/>
                <line x1="3" y1="12" x2="21" y2="12"/>
              </svg>
            </div>
            <div class="scan-quota-txt">
              <h3>Crédit IA — scans, assistant, rapports IA</h3>
              <div class="scan-credit-etat" *ngIf="scanCredit as c; else creditIndisponible">
                <app-credit-ia-bar [credit]="c" [largeur]="160" libelle=""></app-credit-ia-bar>
                <span *ngIf="c.enabled">{{ formatJetons(c.usedTokens) }} / {{ formatJetons(c.budgetTokens) }} jetons ce mois
                  · {{ c.scansThisMonth }} scan{{ c.scansThisMonth > 1 ? 's' : '' }} · se recharge {{ libelleRecharge(c.resetsAt) }}</span>
                <span *ngIf="scanCreditTokens === null && scanCreditLegacy === null" class="scan-quota-default-tag">défaut</span>
                <span *ngIf="scanCreditTokens === null && scanCreditLegacy !== null" class="scan-quota-default-tag"
                      title="Ancien réglage en nombre de scans, converti à 3 000 jetons par scan. Enregistrer le remplace.">ancien quota : {{ scanCreditLegacy }} scans</span>
              </div>
              <ng-template #creditIndisponible><p>Consommation du mois indisponible.</p></ng-template>
              <!-- Ventilation du mois par fonction (22/09/2026 : le crédit couvre toute l'IA). -->
              <ul class="credit-ventilation" *ngIf="ventilation.length > 0" aria-label="Consommation du mois par fonction">
                <li *ngFor="let l of ventilation">
                  <span class="credit-ventilation-libelle">{{ l.libelle }}</span>
                  <strong>{{ formatJetons(l.jetons) }}</strong>
                  <span class="credit-ventilation-part">{{ l.part }} %</span>
                </li>
              </ul>
              <p class="credit-ventilation-vide" *ngIf="scanCredit?.byFeature && ventilation.length === 0">Aucune consommation d'IA ce mois-ci.</p>
            </div>
          </div>
          <div class="scan-quota-form">
            <label class="scan-credit-label" for="scan-credit-input">Crédit IA mensuel (jetons) — scans, assistant, rapports IA</label>
            <!-- type="text" et non "number" : sur un champ number le navigateur ne transmet pas
                 le texte tapé — « 150 000 » arrivait null (enregistré comme « défaut ») et
                 « 150.000 » comme 150 jetons. inputmode garde le pavé numérique sur mobile. -->
            <input id="scan-credit-input" type="text" inputmode="numeric" autocomplete="off" [(ngModel)]="scanQuotaInput"
                   [placeholder]="formatJetons(SCAN_CREDIT_DEFAULT) + ' (défaut)'" />
            <button class="btn-secondary" (click)="saveScanQuota()" [disabled]="scanQuotaSaving">
              {{ scanQuotaSaving ? 'Enregistrement…' : 'Enregistrer' }}
            </button>
          </div>
          <p class="scan-quota-hint scan-credit-equivalence">{{ aideSaisie }}</p>
          <p class="scan-quota-hint">Vide = défaut plateforme ({{ formatJetons(SCAN_CREDIT_DEFAULT) }} jetons ≈ 20 scans ou ≈ 24 réponses de l'assistant) • 0 = désactiver toute l'IA de la société • le crédit se recharge le 1er de chaque mois</p>
          <p class="scan-quota-msg" *ngIf="scanQuotaMsg">{{ scanQuotaMsg }}</p>
        </div>

        <!-- Échéance & paiement de l'abonnement -->
        <div class="scan-quota-card">
          <div class="scan-quota-head">
            <div class="scan-quota-icon sub">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                <rect x="3.5" y="5" width="17" height="16" rx="2.5"/><path d="M8 3v4M16 3v4M3.5 10.5h17"/>
              </svg>
            </div>
            <div class="scan-quota-txt">
              <h3>Abonnement — échéance</h3>
              <p *ngIf="subExpiresAt">
                Échéance : <strong>{{ subExpiresAt | date:'dd/MM/yyyy' }}</strong>
                <span class="sub-days ok" *ngIf="subStatus !== 'suspended' && (subDaysRemaining ?? 0) > 30">{{ subDaysRemaining }} j restants</span>
                <span class="sub-days warn" *ngIf="subStatus !== 'suspended' && (subDaysRemaining ?? 0) <= 30 && (subDaysRemaining ?? 0) > 0">{{ subDaysRemaining }} j restants</span>
                <span class="sub-days bad" *ngIf="subStatus !== 'suspended' && (subDaysRemaining ?? 99) <= 0">expiré depuis {{ -(subDaysRemaining || 0) }} j</span>
                <span class="sub-days bad" *ngIf="subStatus === 'suspended'">suspendu</span>
              </p>
              <p *ngIf="!subExpiresAt">Aucune date d'échéance définie — l'abonnement n'expire jamais.</p>
              <p>Dernier paiement : <strong>{{ subLastPaymentAt ? (subLastPaymentAt | date:'dd/MM/yyyy') : '—' }}</strong>
                &nbsp;•&nbsp; Cycle : {{ cycleLabel }}
                <ng-container *ngIf="subNextAmount">&nbsp;•&nbsp; Montant : <strong>{{ subNextAmount | number:'1.0-0' }} {{ adminCurrency }}</strong></ng-container>
              </p>
            </div>
          </div>
          <p class="scan-quota-hint" *ngIf="subAutomatique">Offre GPA : l'échéance, la suspension et la réactivation sont automatiques. Pour un virement reçu, confirmez la commande du client dans <strong>Abonnements</strong>, « Commandes clients » : il reçoit alors sa confirmation et son reçu.</p>
          <div class="scan-quota-form" *ngIf="!subAutomatique">
            <input type="date" [(ngModel)]="subExpiryInput" />
            <button class="btn-secondary" (click)="saveSubscriptionExpiry()" [disabled]="subSaving">{{ subSaving ? 'Enregistrement…' : 'Enregistrer' }}</button>
            <button class="btn-paid" (click)="markPaid()" [disabled]="subPaying">
              <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M20 6 9 17l-5-5"/></svg>
              {{ subPaying ? 'Traitement…' : 'Marquer comme payé' }}
            </button>
          </div>
          <p class="scan-quota-hint" *ngIf="!subAutomatique">« Marquer comme payé » prolonge d'un cycle ({{ cycleLabel }}) à partir de l'échéance courante — ou d'aujourd'hui si elle est dépassée — et enregistre le paiement à la date du jour.</p>
          <p class="scan-quota-msg" *ngIf="subMsg">{{ subMsg }}</p>
        </div>

        <!-- Suspension automatique à l'expiration de l'abonnement -->
        <div class="scan-quota-card">
          <div class="scan-quota-head">
            <div class="scan-quota-icon" [class.off]="!autoSuspendEnabled">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                <rect x="4" y="10" width="16" height="10" rx="2"/><path d="M8 10V7a4 4 0 0 1 8 0v3"/>
              </svg>
            </div>
            <div class="scan-quota-txt">
              <h3>Suspension automatique à l'expiration</h3>
              <p *ngIf="autoSuspendEnabled">Activée — blocage automatique {{ 7 }} jours après l'expiration de l'abonnement (période de grâce), dès la fin d'un essai gratuit.</p>
              <p *ngIf="!autoSuspendEnabled">Désactivée — cette société n'est <strong>jamais bloquée automatiquement</strong> : bannière rouge permanente une fois expirée, marquée impayée, mais l'accès reste ouvert. Seule votre suspension manuelle coupe.</p>
              <p *ngIf="offreGpa">Offre GPA : à désactiver <strong>uniquement pour un compte de démonstration</strong>. Il ne reçoit alors ni relance, ni suspension, ni suppression de ses données.</p>
            </div>
            <label class="auto-suspend-switch">
              <input type="checkbox" [checked]="autoSuspendEnabled" (change)="toggleAutoSuspend($event)" [disabled]="autoSuspendSaving" />
              <span>{{ autoSuspendSaving ? '…' : (autoSuspendEnabled ? 'Activée' : 'Désactivée') }}</span>
            </label>
          </div>
          <p class="scan-quota-msg" *ngIf="autoSuspendMsg">{{ autoSuspendMsg }}</p>
        </div>

        <!-- Restitution des données (migration 072) : demande reçue à contact@belive-calypso.com.
             Tant qu'elle est en cours, la suppression automatique des données attend. -->
        <div class="scan-quota-card">
          <div class="scan-quota-head">
            <div class="scan-quota-icon" [class.off]="!restitutionEnCours">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                <path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><path d="m7 10 5 5 5-5"/><path d="M12 15V3"/>
              </svg>
            </div>
            <div class="scan-quota-txt">
              <h3>Restitution des données</h3>
              <p *ngIf="restitutionEnCours">En cours depuis le {{ restitutionDemandee | date:'dd/MM/yyyy' }} — les données de cette société ne seront pas supprimées tant que la demande n'est pas clôturée.</p>
              <p *ngIf="!restitutionEnCours">Aucune demande en cours. À cocher dès qu'un client demande ses données par e-mail.</p>
              <p *ngIf="donneesSupprimees">Données métier supprimées le {{ donneesSupprimees | date:'dd/MM/yyyy' }}.</p>
            </div>
            <label class="auto-suspend-switch">
              <input type="checkbox" [checked]="restitutionEnCours" (change)="toggleRestitution($event)" [disabled]="restitutionSaving" />
              <span>{{ restitutionSaving ? '…' : (restitutionEnCours ? 'En cours' : 'Aucune') }}</span>
            </label>
          </div>
          <p class="scan-quota-msg" *ngIf="restitutionMsg">{{ restitutionMsg }}</p>
        </div>

        <!-- Accès API (migration 065) : activé par Belive client par client ; seul l'administrateur
             de la société génère alors des jetons, depuis son profil. -->
        <div class="scan-quota-card">
          <div class="scan-quota-head">
            <div class="scan-quota-icon" [class.off]="!apiAccessEnabled">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                <path d="M21 2l-2 2m-7.61 7.61a5.5 5.5 0 1 1-7.778 7.778 5.5 5.5 0 0 1 7.777-7.777zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4"/>
              </svg>
            </div>
            <div class="scan-quota-txt">
              <h3>Accès API</h3>
              <p *ngIf="apiAccessEnabled">Activé — l'administrateur de la société peut générer, depuis son profil, des jetons à usage unique pour lire les arrêts de ses véhicules depuis son propre logiciel.</p>
              <p *ngIf="!apiAccessEnabled">Désactivé — aucun utilisateur de cette société ne voit « Accès API » ni ne peut générer de jeton.</p>
            </div>
            <label class="auto-suspend-switch">
              <input type="checkbox" [checked]="apiAccessEnabled" (change)="toggleApiAccess($event)" [disabled]="apiAccessSaving" />
              <span>{{ apiAccessSaving ? '…' : (apiAccessEnabled ? 'Activé' : 'Désactivé') }}</span>
            </label>
          </div>
          <p class="scan-quota-msg" *ngIf="apiAccessMsg">{{ apiAccessMsg }}</p>
        </div>

        <!-- Tabs -->
        <div class="tabs-container">
          <div class="tabs">
            <button class="tab" [class.active]="activeTab === 'vehicles'" (click)="activeTab = 'vehicles'">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5a2 2 0 0 1-2 2h-5"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
              </svg>
              Véhicules ({{ vehicles.length }})
            </button>
            <button class="tab" [class.active]="activeTab === 'roles'" (click)="activeTab = 'roles'">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>
              </svg>
              Rôles ({{ roles.length }})
            </button>
            <button class="tab" [class.active]="activeTab === 'users'" (click)="activeTab = 'users'">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>
              </svg>
              Utilisateurs ({{ users.length }})
            </button>
          </div>
        </div>

        <!-- Vehicles Tab -->
        <div class="tab-content" *ngIf="activeTab === 'vehicles'">
          <div class="section-header">
            <div class="search-filter">
              <div class="search-box">
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/>
                </svg>
                <input type="text" [(ngModel)]="vehicleSearch" (input)="filterVehicles()" placeholder="Rechercher un véhicule..." />
              </div>
              <select class="filter-select" [(ngModel)]="vehicleStatusFilter" (change)="filterVehicles()">
                <option value="all">Tous les statuts</option>
                <option value="available">Disponible</option>
                <option value="in_use">En service</option>
                <option value="maintenance">Maintenance</option>
              </select>
            </div>
            <button class="btn-primary" (click)="openAddVehicle()">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/>
              </svg>
              Ajouter Véhicule
            </button>
          </div>

          <div class="vehicles-table" *ngIf="filteredVehicles.length > 0">
            <table>
              <thead>
                <tr>
                  <th>Véhicule</th>
                  <th>Immatriculation</th>
                  <th>Type</th>
                  <th>Statut</th>
                  <th>GPS</th>
                  <th>Compteur</th>
                  <th>Actions</th>
                </tr>
              </thead>
              <tbody>
                <tr *ngFor="let vehicle of filteredVehicles">
                  <td class="vehicle-cell">
                    <div class="vehicle-info">
                      <span class="vehicle-name">{{ vehicle.name }}</span>
                      <span class="vehicle-brand" *ngIf="vehicle.brand">{{ vehicle.brand }} {{ vehicle.model }}</span>
                    </div>
                  </td>
                  <td>{{ vehicle.plate || 'N/A' }}</td>
                  <td>
                    <span class="type-badge">{{ vehicle.type | titlecase }}</span>
                  </td>
                  <td>
                    <span class="status-pill" [class]="vehicle.status">
                      {{ getVehicleStatusLabel(vehicle.status) }}
                    </span>
                  </td>
                  <td>
                    <span class="gps-status" [class.active]="vehicle.hasGps">
                      {{ vehicle.hasGps ? 'Actif' : 'Non' }}
                    </span>
                  </td>
                  <td>{{ vehicle.mileage | number }} km</td>
                  <td>
                    <div class="table-actions">
                      <button class="action-btn" title="Modifier" (click)="editVehicle(vehicle)">
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                          <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7"/>
                          <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z"/>
                        </svg>
                      </button>
                    </div>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <div class="empty-state" *ngIf="filteredVehicles.length === 0">
            <svg width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
              <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5a2 2 0 0 1-2 2h-5"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
            </svg>
            <h3>Aucun véhicule trouvé</h3>
            <p *ngIf="vehicles.length === 0">Cette société n'a pas encore de véhicules</p>
            <p *ngIf="vehicles.length > 0">Aucun véhicule ne correspond à vos critères</p>
            <button class="btn-primary" (click)="openAddVehicle()" *ngIf="vehicles.length === 0">
              Ajouter le premier véhicule
            </button>
          </div>
        </div>

        <!-- Roles Tab -->
        <div class="tab-content" *ngIf="activeTab === 'roles'">
          <div class="section-header">
            <div class="search-filter">
              <div class="search-box">
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/>
                </svg>
                <input type="text" [(ngModel)]="roleSearch" (input)="filterRoles()" placeholder="Rechercher un rôle..." />
              </div>
            </div>
            <button class="btn-primary" (click)="openAddRole()">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/>
              </svg>
              Ajouter Rôle
            </button>
          </div>

          <div class="roles-grid" *ngIf="filteredRoles.length > 0">
            <div class="role-card" *ngFor="let role of filteredRoles" [class.system]="role.isSystem">
              <div class="role-header">
                <div class="role-icon" [class]="role.roleType">
                  <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>
                  </svg>
                </div>
                <div class="role-info">
                  <h4>{{ role.name }}</h4>
                  <span class="role-type">{{ getRoleTypeLabel(role.roleType) }}</span>
                </div>
                <div class="role-badges">
                  <span class="badge system" *ngIf="role.isSystem">Système</span>
                  <span class="badge default" *ngIf="role.isDefault">Par défaut</span>
                </div>
              </div>
              <p class="role-description" *ngIf="role.description">{{ role.description }}</p>
              <div class="role-stats">
                <span class="users-count">
                  <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/>
                  </svg>
                  {{ role.userCount }} utilisateur{{ role.userCount !== 1 ? 's' : '' }}
                </span>
              </div>
              <div class="role-actions" *ngIf="!role.isSystem">
                <button class="action-btn" title="Modifier" (click)="editRole(role)">
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7"/>
                    <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z"/>
                  </svg>
                </button>
                <button class="action-btn delete" *ngIf="!restreint" title="Supprimer" (click)="deleteRole(role)">
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <polyline points="3 6 5 6 21 6"/><path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/>
                  </svg>
                </button>
              </div>
            </div>
          </div>

          <div class="empty-state" *ngIf="filteredRoles.length === 0">
            <svg width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
              <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>
            </svg>
            <h3>Aucun rôle trouvé</h3>
            <p *ngIf="roles.length === 0">Cette société n'a pas encore de rôles personnalisés</p>
            <p *ngIf="roles.length > 0">Aucun rôle ne correspond à votre recherche</p>
            <button class="btn-primary" (click)="openAddRole()" *ngIf="roles.length === 0">
              Créer le premier rôle
            </button>
          </div>
        </div>

        <!-- Users Tab -->
        <div class="tab-content" *ngIf="activeTab === 'users'">
          <div class="section-header">
            <div class="search-filter">
              <div class="search-box">
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/>
                </svg>
                <input type="text" [(ngModel)]="userSearch" (input)="filterUsers()" placeholder="Rechercher un utilisateur..." />
              </div>
              <select class="filter-select" [(ngModel)]="userStatusFilter" (change)="filterUsers()">
                <option value="all">Tous les statuts</option>
                <option value="active">Actif</option>
                <option value="suspended">Suspendu</option>
              </select>
            </div>
            <button class="btn-primary" (click)="openAddUser()">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/>
              </svg>
              Ajouter Utilisateur
            </button>
          </div>

          <div class="users-table" *ngIf="filteredUsers.length > 0">
            <table>
              <thead>
                <tr>
                  <th>Utilisateur</th>
                  <th>Email</th>
                  <th>Pièce d'identité</th>
                  <th>Rôle</th>
                  <th>Véhicules</th>
                  <th>Statut</th>
                  <th>Actions</th>
                </tr>
              </thead>
              <tbody>
                <tr *ngFor="let user of filteredUsers">
                  <td class="user-cell">
                    <div class="user-info">
                      <div class="user-avatar">{{ user.name?.charAt(0) || 'U' }}</div>
                      <div class="user-details">
                        <span class="user-name">{{ user.name }}</span>
                        <span class="user-phone" *ngIf="user.phone">{{ user.phone }}</span>
                      </div>
                    </div>
                  </td>
                  <td>{{ user.email }}</td>
                  <td>{{ user.cin || 'N/A' }}</td>
                  <td>
                    <span class="role-badge" *ngIf="user.roleName">{{ user.roleName }}</span>
                    <span class="role-badge default" *ngIf="!user.roleName">Aucun</span>
                  </td>
                  <td>
                    <span class="vehicle-count">{{ user.assignedVehicleIds?.length || 0 }} véhicule(s)</span>
                  </td>
                  <td>
                    <span class="status-pill" [class]="user.status">
                      {{ user.status === 'active' ? 'Actif' : 'Suspendu' }}
                    </span>
                  </td>
                  <td>
                    <div class="table-actions">
                      <button class="action-btn" *ngIf="!restreint" title="Voir en tant que cet utilisateur (POV)" (click)="impersonate(user)" style="color:#f97316;">
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                          <path d="M1 12s4-7 11-7 11 7 11 7-4 7-11 7-11-7-11-7z"/>
                          <circle cx="12" cy="12" r="3"/>
                        </svg>
                      </button>
                      <button class="action-btn" title="Modifier" (click)="editUser(user)">
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                          <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7"/>
                          <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z"/>
                        </svg>
                      </button>
                      <button class="action-btn" [class.active]="user.status === 'active'" 
                              (click)="toggleUserStatus(user)" 
                              [title]="user.status === 'active' ? 'Suspendre' : 'Activer'">
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                          <path *ngIf="user.status === 'active'" d="M18.36 6.64a9 9 0 1 1-12.73 0"/>
                          <line *ngIf="user.status === 'active'" x1="12" y1="2" x2="12" y2="12"/>
                          <path *ngIf="user.status !== 'active'" d="M22 11.08V12a10 10 0 1 1-5.93-9.14"/>
                          <polyline *ngIf="user.status !== 'active'" points="22 4 12 14.01 9 11.01"/>
                        </svg>
                      </button>
                    </div>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <div class="empty-state" *ngIf="filteredUsers.length === 0">
            <svg width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
              <path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/>
            </svg>
            <h3>Aucun utilisateur trouvé</h3>
            <p *ngIf="users.length === 0">Cette société n'a pas encore d'utilisateurs</p>
            <p *ngIf="users.length > 0">Aucun utilisateur ne correspond à vos critères</p>
            <button class="btn-primary" (click)="openAddUser()" *ngIf="users.length === 0">
              Ajouter le premier utilisateur
            </button>
          </div>
        </div>

        <!-- Vehicle Popup -->
        <app-vehicle-popup
          [isOpen]="showVehiclePopup"
          [vehicle]="selectedVehicle"
          [isSystemAdminContext]="true"
          (closed)="closeVehiclePopup()"
          (saved)="onVehicleSaved($event)">
        </app-vehicle-popup>

        <!-- Role Modal -->
        <div class="popup-overlay" *ngIf="showRoleModal" (click)="closeRoleModal()">
          <div class="popup-container role-popup" (click)="$event.stopPropagation()">
            <div class="popup-header">
              <div class="header-title">
                <div class="header-icon">
                  <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <path d="M12 2a10 10 0 1 0 10 10A10 10 0 0 0 12 2zm0 18a8 8 0 1 1 8-8 8 8 0 0 1-8 8z"/><path d="M12 6a2 2 0 1 0 2 2 2 2 0 0 0-2-2zm0 10a6 6 0 0 0 4.24-1.76l-1.42-1.42A4 4 0 1 1 12 8v2a2 2 0 1 1-2 2H8a4 4 0 0 0 4 4z"/>
                  </svg>
                </div>
                <h2>Nouveau rôle</h2>
              </div>
              <button class="close-btn" (click)="closeRoleModal()" title="Fermer">
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/>
                </svg>
              </button>
            </div>
            
            <div class="popup-body">
              <div class="form-section">
                <div class="section-title">
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7"/><path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z"/>
                  </svg>
                  <span>Informations du rôle</span>
                </div>
                <div class="form-grid">
                  <div class="form-group">
                    <label>Nom du rôle <span class="required">*</span></label>
                    <input type="text" [(ngModel)]="roleForm.name" placeholder="Superviseur" />
                  </div>
                  <div class="form-group">
                    <label>Type de rôle</label>
                    <select [(ngModel)]="roleForm.roleType">
                      <option value="employee">Employé</option>
                      <option value="custom">Personnalisé</option>
                    </select>
                  </div>
                  <div class="form-group full-width">
                    <label>Description</label>
                    <textarea [(ngModel)]="roleForm.description" placeholder="Description du rôle..." rows="2"></textarea>
                  </div>
                  <div class="form-group full-width">
                    <label class="checkbox-label-inline">
                      <input type="checkbox" [(ngModel)]="roleForm.isDefault" />
                      <span class="checkmark"></span>
                      <span>Rôle par défaut pour les nouveaux utilisateurs</span>
                    </label>
                  </div>
                </div>
              </div>

              <div class="form-section">
                <div class="section-title">
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                    <rect x="3" y="11" width="18" height="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>
                  </svg>
                  <span>Permissions</span>
                </div>
                <permission-editor
                  [subscriptionId]="company?.subscriptionId || null"
                  [subscriptionName]="company?.subscriptionName || ''"
                  [initialPermissions]="roleForm.permissions"
                  (permissionsChange)="onPermissionsChange($event)">
                </permission-editor>
              </div>
            </div>

            <div class="popup-footer">
              <button type="button" class="btn-secondary" (click)="closeRoleModal()">Annuler</button>
              <button type="button" class="btn-primary" (click)="saveRole()" [disabled]="!roleForm.name">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <path d="M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z"/><polyline points="17,21 17,13 7,13 7,21"/><polyline points="7,3 7,8 15,8"/>
                </svg>
                Créer le rôle
              </button>
            </div>
          </div>
        </div>
      </div>

      <!-- User Modal -->
      <div class="popup-overlay" *ngIf="showUserModal" (click)="closeUserModal()">
        <div class="popup-container user-popup" (click)="$event.stopPropagation()">
          <div class="popup-header">
            <div class="header-title">
              <div class="header-icon">
                <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/>
                </svg>
              </div>
              <h2>Nouvel utilisateur</h2>
            </div>
            <button class="close-btn" (click)="closeUserModal()" title="Fermer">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/>
              </svg>
            </button>
          </div>
          
          <div class="popup-body">
            <!-- Personal Information Section -->
            <div class="form-section">
              <div class="section-title">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/>
                </svg>
                <span>Informations personnelles</span>
              </div>
              <div class="form-grid">
                <div class="form-group">
                  <label>Prénom <span class="required">*</span></label>
                  <input type="text" [(ngModel)]="userForm.firstName" placeholder="Jean" />
                </div>
                <div class="form-group">
                  <label>Nom <span class="required">*</span></label>
                  <input type="text" [(ngModel)]="userForm.lastName" placeholder="Dupont" />
                </div>
                <div class="form-group">
                  <label>Date de naissance</label>
                  <input type="date" [(ngModel)]="userForm.dateOfBirth" />
                </div>
                <div class="form-group">
                  <label>N° de pièce d'identité <span class="required">*</span></label>
                  <input type="text" [(ngModel)]="userForm.cin" placeholder="12AB34567" />
                </div>
              </div>
            </div>

            <!-- Account Information Section -->
            <div class="form-section">
              <div class="section-title">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <rect x="3" y="11" width="18" height="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>
                </svg>
                <span>Informations du compte</span>
              </div>
              <div class="form-grid">
                <div class="form-group">
                  <label>Email <span class="required">*</span></label>
                  <input type="email" [(ngModel)]="userForm.email" placeholder="email@exemple.com" />
                </div>
                <div class="form-group" *ngIf="!editingUser">
                  <label>Mot de passe <span class="required">*</span></label>
                  <input type="password" [(ngModel)]="userForm.password" placeholder="••••••••" />
                </div>
                <div class="form-group">
                  <label>Téléphone</label>
                  <input type="tel" [(ngModel)]="userForm.phone" placeholder="+33 6 12 34 56 78" />
                </div>
                <div class="form-group">
                  <label>Rôle</label>
                  <select [(ngModel)]="userForm.roleId">
                    <option [ngValue]="null">-- Sélectionner un rôle --</option>
                    <option *ngFor="let role of roles" [ngValue]="role.id">{{ role.name }}</option>
                  </select>
                </div>
              </div>
            </div>

            <!-- Vehicle Assignment Section -->
            <div class="form-section">
              <div class="section-title">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                  <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5h-7V8z"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
                </svg>
                <span>Véhicules supervisés</span>
                <span class="badge" *ngIf="userForm.assignedVehicleIds.length > 0">{{ userForm.assignedVehicleIds.length }}</span>
              </div>
              <div class="vehicle-grid" *ngIf="vehicles.length > 0">
                <div class="vehicle-card" 
                     *ngFor="let vehicle of vehicles" 
                     [class.selected]="isVehicleAssigned(vehicle.id)"
                     (click)="toggleVehicleAssignment(vehicle.id)">
                  <div class="vehicle-card-check">
                    <svg *ngIf="isVehicleAssigned(vehicle.id)" width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3">
                      <polyline points="20 6 9 17 4 12"/>
                    </svg>
                  </div>
                  <div class="vehicle-card-icon">
                    <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
                      <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5h-7V8z"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
                    </svg>
                  </div>
                  <div class="vehicle-card-info">
                    <span class="vehicle-card-name">{{ vehicle.name || 'Véhicule' }}</span>
                    <span class="vehicle-card-plate" *ngIf="vehicle.plate">{{ vehicle.plate }}</span>
                  </div>
                  <div class="vehicle-card-status" [class.active]="vehicle.status === 'available' || vehicle.status === 'in_use'">
                    <span class="status-dot"></span>
                  </div>
                </div>
              </div>
              <div class="no-vehicles" *ngIf="vehicles.length === 0">
                <div class="no-vehicles-icon">
                  <svg width="32" height="32" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
                    <rect x="1" y="3" width="15" height="13" rx="2"/><path d="M16 8h4l3 3v5h-7V8z"/><circle cx="5.5" cy="18.5" r="2.5"/><circle cx="18.5" cy="18.5" r="2.5"/>
                  </svg>
                </div>
                <span class="no-vehicles-text">Aucun véhicule disponible</span>
                <span class="no-vehicles-hint">Ajoutez des véhicules à cette société pour les assigner</span>
              </div>
            </div>
          </div>

          <div class="popup-footer">
            <button type="button" class="btn-secondary" (click)="closeUserModal()">
              Annuler
            </button>
            <button type="button" class="btn-primary" (click)="saveUser()" [disabled]="!isUserFormValid()">
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <path d="M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z"/><polyline points="17,21 17,13 7,13 7,21"/><polyline points="7,3 7,8 15,8"/>
              </svg>
              Ajouter l'utilisateur
            </button>
          </div>
        </div>
      </div>

      <!-- Reset Modal -->
      <div class="popup-overlay" *ngIf="showResetModal" (click)="closeResetModal()">
        <div class="popup-container reset-popup" (click)="$event.stopPropagation()">
          <div class="popup-header">
            <div class="header-title">
              <div class="header-icon danger">
                <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>
              </div>
              <h2>Réinitialiser {{ company?.name }}</h2>
            </div>
            <button class="close-btn" (click)="closeResetModal()" title="Fermer">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>
            </button>
          </div>

          <div class="popup-body reset-body">
            <ng-container *ngIf="!resetDone">
              <p class="reset-scope">
                <strong>Supprimé :</strong> véhicules et tout ce qui s'y rattache (dépenses, échéances d'acquisition,
                carburant, entretien, réparations, documents, accidents, trajets), conducteurs, fournisseurs,
                géofences, notifications, journal d'audit, fichiers joints.<br>
                <!-- « ses utilisateurs » mentait : les comptes chauffeurs perdent leur fiche et
                     sont désactivés (relecture du 21/09/2026, R7c). Le fragment suit l'aperçu. -->
                <strong>Conservé :</strong> la société et son abonnement, <span class="reset-kept-users">{{ resetKeptUsersText }}</span>,
                ses boîtiers GPS et leurs positions brutes.
              </p>

              <div class="reset-preview" *ngIf="resetLoading && !resetPreview"><span class="spinner-inline"></span> Calcul de l'aperçu (simples comptages, rien n'est modifié)…</div>
              <div class="reset-error" *ngIf="resetError">{{ resetError }}</div>

              <ng-container *ngIf="resetPreview">
                <div class="reset-total">
                  <span class="reset-total-value">{{ resetPreview.totalRows }}</span>
                  <span class="reset-total-label">lignes dans {{ resetPreview.deleted.length }} tables<span *ngIf="resetPreview.filesDeleted"> · {{ resetPreview.filesDeleted }} fichier(s) joint(s)</span></span>
                  </div>
                  <p class="reset-kept" *ngIf="resetPreview.kept?.length">Tables conservées : {{ resetPreview.kept.join(', ') }}</p>
                <p class="reset-empty" *ngIf="resetPreview.totalRows === 0">Cette société ne contient aucune donnée à supprimer.</p>
                <p class="reset-driver-accounts" *ngIf="resetDriverAccountsPreviewText" role="alert">{{ resetDriverAccountsPreviewText }}</p>
                <table class="reset-table" *ngIf="resetPreview.totalRows > 0">
                  <tbody>
                    <tr *ngFor="let d of resetPreview.deleted"><td>{{ d.table }}</td><td class="num">{{ d.rows }}</td></tr>
                  </tbody>
                </table>

                <label class="reset-confirm" *ngIf="resetPreview.totalRows > 0">
                  Pour confirmer, tapez le nom exact de la société : <code>{{ company?.name }}</code>
                  <input type="text" [(ngModel)]="resetConfirmName" [placeholder]="company?.name || ''" autocomplete="off">
                </label>
              </ng-container>
            </ng-container>

            <div class="reset-result" *ngIf="resetDone && resetPreview">
              <p class="reset-success">Terminé : {{ resetPreview.totalRows }} lignes supprimées dans {{ resetPreview.deleted.length }} tables<span *ngIf="resetPreview.filesDeleted">, {{ resetPreview.filesDeleted }} fichier(s) supprimé(s)</span> ({{ resetPreview.durationMs }} ms).</p>
              <p class="reset-driver-accounts" *ngIf="resetDriverAccountsResultText">{{ resetDriverAccountsResultText }}</p>
              <table class="reset-table">
                <tbody>
                  <tr *ngFor="let d of resetPreview.deleted"><td>{{ d.table }}</td><td class="num">{{ d.rows }}</td></tr>
                </tbody>
              </table>
            </div>
          </div>

          <div class="popup-footer">
            <button type="button" class="btn-secondary" (click)="closeResetModal()">{{ resetDone ? 'Fermer' : 'Annuler' }}</button>
            <button type="button" class="btn-danger" *ngIf="!resetDone" (click)="confirmReset()"
                    [disabled]="resetLoading || !resetPreview || resetPreview.totalRows === 0 || resetConfirmName.trim() !== (company?.name || '').trim()">
              {{ resetDeleting ? 'Suppression…' : 'Supprimer définitivement' }}
            </button>
          </div>
        </div>
      </div>

      <!-- Loading State -->
      <div class="loading-state" *ngIf="loading">
        <div class="spinner"></div>
        <p>Chargement des données...</p>
      </div>

      <!-- Error State -->
      <div class="error-state" *ngIf="!loading && !company">
        <svg width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
          <circle cx="12" cy="12" r="10"/><line x1="12" y1="8" x2="12" y2="12"/><line x1="12" y1="16" x2="12.01" y2="16"/>
        </svg>
        <h3>Société non trouvée</h3>
        <p>La société demandée n'existe pas ou a été supprimée</p>
        <button class="btn-primary" (click)="goBack()">Retour aux sociétés</button>
      </div>
    </admin-layout>
  `,
  styles: [`
    .company-details-page {
      display: flex;
      flex-direction: column;
      gap: 24px;
    }

    /* Breadcrumb */
    .breadcrumb {
      display: flex;
      align-items: center;
      gap: 8px;
      font-size: 14px;
      color: var(--adm-sub);
    }

    .breadcrumb a {
      display: flex;
      align-items: center;
      gap: 4px;
      color: var(--adm-indigo);
      cursor: pointer;
      text-decoration: none;
      transition: color 0.2s;
    }

    .breadcrumb a:hover {
      color: var(--adm-indigo-ink);
    }

    .breadcrumb .separator {
      color: var(--adm-border);
    }

    .breadcrumb .current {
      color: var(--adm-ink);
      font-weight: 500;
    }

    /* Company Header Card */
    .company-header-card {
      display: flex;
      align-items: center;
      gap: 20px;
      background: var(--adm-card);
      border: 1px solid var(--adm-border);
      border-radius: 16px;
      padding: 24px;
      box-shadow: var(--adm-shadow);
      animation: rise 0.25s ease-out both;
    }

    .company-avatar {
      width: 72px;
      height: 72px;
      background: linear-gradient(135deg, var(--adm-indigo) 0%, var(--adm-indigo-ink) 100%);
      border-radius: 16px;
      display: flex;
      align-items: center;
      justify-content: center;
      font-weight: 700;
      font-size: 32px;
      color: #fff;
      flex-shrink: 0;
    }

    .company-info {
      flex: 1;
    }

    .company-title {
      display: flex;
      align-items: center;
      gap: 12px;
      margin-bottom: 8px;
    }

    .company-title h1 {
      margin: 0;
      font-size: 24px;
      font-weight: 600;
      color: var(--adm-ink);
    }

    .company-meta {
      display: flex;
      flex-wrap: wrap;
      gap: 16px;
    }

    .meta-item {
      display: flex;
      align-items: center;
      gap: 6px;
      font-size: 14px;
      color: var(--adm-sub);
    }

    .meta-item svg {
      color: var(--adm-slate);
    }

    .company-actions {
      display: flex;
      gap: 12px;
    }

    /* Status Badge */
    .status-badge {
      padding: 3px 12px;
      border-radius: 999px;
      font-size: 11px;
      font-weight: 700;
    }

    .status-badge.active {
      background: rgba(5, 150, 105, 0.10);
      color: var(--adm-green-ink);
    }

    .status-badge.suspended {
      background: rgba(220, 38, 38, 0.10);
      color: var(--adm-red-ink);
    }

    .status-badge.pending {
      background: rgba(217, 119, 6, 0.10);
      color: var(--adm-amber-ink);
    }

    /* Stats Grid */
    .stats-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
      gap: 16px;
    }

    .stat-card {
      display: flex;
      align-items: center;
      gap: 16px;
      background: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 12px;
      padding: 20px;
    }

    .stat-icon {
      width: 48px;
      height: 48px;
      border-radius: 12px;
      display: flex;
      align-items: center;
      justify-content: center;
    }

    .stat-icon.vehicles {
      background: rgba(59, 130, 246, 0.1);
      color: #3b82f6;
    }

    .stat-icon.users {
      background: rgba(139, 92, 246, 0.1);
      color: #8b5cf6;
    }

    .stat-icon.roles {
      background: rgba(249, 115, 22, 0.1);
      color: #f97316;
    }

    .stat-icon.subscription {
      background: rgba(79, 70, 229, 0.1);
      color: #4338ca;
    }

    .stat-content {
      display: flex;
      flex-direction: column;
    }

    .stat-value {
      font-size: 24px;
      font-weight: 700;
      color: #1f2937;
    }

    .stat-value .stat-max {
      font-size: 16px;
      font-weight: 400;
      color: #64748b;
    }

    .stat-value.plan {
      font-size: 18px;
    }

    .stat-label {
      font-size: 13px;
      color: #64748b;
    }

    /* Tabs */
    .tabs-container {
      background: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 12px;
      padding: 4px;
    }

    .tabs {
      display: flex;
      gap: 4px;
    }

    .tab {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 12px 20px;
      background: transparent;
      border: none;
      border-radius: 8px;
      color: #64748b;
      font-size: 14px;
      font-weight: 500;
      cursor: pointer;
      transition: all 0.2s;
    }

    .tab:hover {
      background: #f1f5f9;
      color: #1f2937;
    }

    .tab.active {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      color: #fff;
    }

    /* Tab Content */
    .tab-content {
      background: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 16px;
      padding: 24px;
    }

    .section-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-bottom: 20px;
      flex-wrap: wrap;
      gap: 16px;
    }

    .search-filter {
      display: flex;
      align-items: center;
      gap: 12px;
    }

    .search-box {
      display: flex;
      align-items: center;
      gap: 10px;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 10px;
      padding: 10px 14px;
      width: 280px;
    }

    .search-box svg {
      color: #64748b;
    }

    .search-box input {
      flex: 1;
      border: none;
      background: transparent;
      color: #1f2937;
      font-size: 14px;
      outline: none;
    }

    .filter-select {
      padding: 10px 14px;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 10px;
      color: #1f2937;
      font-size: 14px;
      outline: none;
      cursor: pointer;
    }

    /* Buttons */
    .btn-primary {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 10px 20px;
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      border: none;
      border-radius: 10px;
      color: #fff;
      font-size: 14px;
      font-weight: 600;
      cursor: pointer;
      transition: all 0.2s;
    }

    .btn-primary:hover {
      transform: translateY(-2px);
      box-shadow: 0 4px 16px rgba(79, 70, 229, 0.3);
    }

    .btn-primary:disabled {
      opacity: 0.6;
      cursor: not-allowed;
      transform: none;
    }

    .btn-secondary {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 10px 20px;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 10px;
      color: #1f2937;
      font-size: 14px;
      font-weight: 500;
      cursor: pointer;
      transition: all 0.2s;
    }

    .btn-secondary:hover {
      background: #e2e8f0;
    }

    .btn-suspend, .btn-reactivate {
      display: flex; align-items: center; gap: 8px;
      padding: 10px 20px; border-radius: 10px;
      font-size: 14px; font-weight: 600; cursor: pointer; transition: all 0.2s;
    }
    .btn-suspend { background: #fef2f2; border: 1px solid #fca5a5; color: #b91c1c; }
    .btn-suspend:hover:not(:disabled) { background: #fee2e2; }
    .btn-reactivate { background: #ecfdf5; border: 1px solid #6ee7b7; color: #047857; }
    .btn-reactivate:hover:not(:disabled) { background: #d1fae5; }
    .btn-suspend:disabled, .btn-reactivate:disabled { opacity: .6; cursor: default; }
    .btn-reset-data {
      display: inline-flex; align-items: center; gap: 8px; padding: 10px 16px; border-radius: 10px;
      font-size: 14px; font-weight: 600; cursor: pointer; transition: all .15s;
      background: #fff1f2; border: 1px solid #fda4af; color: #be123c;
    }
    .btn-reset-data:hover:not(:disabled) { background: #ffe4e6; }
    .btn-reset-data:disabled { opacity: .6; cursor: default; }
    .reset-popup { max-width: 560px; }
    .header-icon.danger { background: #fff1f2; color: #be123c; }
    .reset-body { display: flex; flex-direction: column; gap: 14px; }
    .reset-scope { margin: 0; font-size: 13px; line-height: 1.5; color: #475569; }
    .reset-preview { font-size: 13px; color: #64748b; display: flex; align-items: center; gap: 8px; }
    .spinner-inline { width: 14px; height: 14px; border: 2px solid #e2e8f0; border-top-color: #be123c; border-radius: 50%; animation: reset-spin .8s linear infinite; flex: none; }
    @keyframes reset-spin { to { transform: rotate(360deg); } }
    .reset-kept { margin: 0; font-size: 12px; color: #64748b; }
    .reset-error { font-size: 13px; color: #b91c1c; background: #fef2f2; border: 1px solid #fecaca; border-radius: 8px; padding: 10px 12px; }
    .reset-total { display: flex; align-items: baseline; gap: 10px; }
    .reset-total-value { font-size: 28px; font-weight: 700; color: #be123c; font-variant-numeric: tabular-nums; }
    .reset-total-label { font-size: 13px; color: #64748b; }
    .reset-empty { margin: 0; font-size: 13px; color: #047857; }
    .reset-table { width: 100%; border-collapse: collapse; font-size: 13px; max-height: 240px; display: block; overflow-y: auto; }
    .reset-table td { padding: 5px 8px; border-bottom: 1px solid #f1f5f9; }
    .reset-table td.num { text-align: right; font-variant-numeric: tabular-nums; width: 80px; }
    .reset-confirm { display: flex; flex-direction: column; gap: 6px; font-size: 13px; color: #334155; }
    .reset-confirm code { background: #f1f5f9; padding: 1px 6px; border-radius: 4px; }
    .reset-confirm input { padding: 9px 12px; border: 1px solid #cbd5e1; border-radius: 8px; font-size: 14px; }
    .reset-success { margin: 0; font-size: 14px; color: #047857; font-weight: 600; }
    .reset-driver-accounts { margin: 0; font-size: 13px; line-height: 1.5; color: #9a3412; background: #fff7ed; border: 1px solid #fed7aa; border-radius: 8px; padding: 10px 12px; }
    .btn-danger {
      display: inline-flex; align-items: center; gap: 8px; padding: 10px 16px; border-radius: 10px; border: none;
      background: #be123c; color: #fff; font-size: 14px; font-weight: 600; cursor: pointer;
    }
    .btn-danger:hover:not(:disabled) { background: #9f1239; }
    .btn-danger:disabled { opacity: .5; cursor: default; }

    /* Vehicles Table */
    .vehicles-table {
      overflow-x: auto;
    }

    .vehicles-table table {
      width: 100%;
      border-collapse: collapse;
    }

    .vehicles-table th,
    .vehicles-table td {
      padding: 14px 16px;
      text-align: left;
      border-bottom: 1px solid #e2e8f0;
    }

    .vehicles-table th {
      font-size: 12px;
      font-weight: 600;
      color: #64748b;
      text-transform: uppercase;
      letter-spacing: 0.5px;
      background: #f8fafc;
    }

    .vehicles-table tr:hover {
      background: #f8fafc;
    }

    .vehicle-cell {
      display: flex;
      align-items: center;
      gap: 12px;
    }

    .vehicle-info {
      display: flex;
      flex-direction: column;
    }

    .vehicle-name {
      font-weight: 500;
      color: #1f2937;
    }

    .vehicle-brand {
      font-size: 12px;
      color: #64748b;
    }

    .type-badge {
      padding: 4px 10px;
      background: #f1f5f9;
      border-radius: 6px;
      font-size: 12px;
      color: #64748b;
    }

    .status-pill {
      display: inline-block;
      padding: 4px 10px;
      border-radius: 12px;
      font-size: 12px;
      font-weight: 500;
    }

    .status-pill.available {
      background: rgba(34, 197, 94, 0.15);
      color: #22c55e;
    }

    .status-pill.in_use {
      background: rgba(59, 130, 246, 0.15);
      color: #3b82f6;
    }

    .status-pill.maintenance {
      background: rgba(249, 115, 22, 0.15);
      color: #f97316;
    }

    .gps-status {
      font-size: 13px;
      color: #64748b;
    }

    .gps-status.active {
      color: #22c55e;
      font-weight: 500;
    }

    .table-actions {
      display: flex;
      gap: 8px;
    }

    .action-btn {
      width: 32px;
      height: 32px;
      display: flex;
      align-items: center;
      justify-content: center;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 8px;
      color: #64748b;
      cursor: pointer;
      transition: all 0.2s;
    }

    .action-btn:hover {
      background: #e2e8f0;
      color: #1f2937;
    }

    .action-btn.delete:hover {
      background: rgba(239, 68, 68, 0.1);
      border-color: rgba(239, 68, 68, 0.3);
      color: #ef4444;
    }

    /* Roles Grid */
    .roles-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
      gap: 16px;
    }

    .role-card {
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 12px;
      padding: 20px;
      transition: all 0.2s;
    }

    .role-card:hover {
      border-color: #cbd5e1;
      box-shadow: 0 2px 8px rgba(0, 0, 0, 0.05);
    }

    .role-card.system {
      background: rgba(139, 92, 246, 0.05);
      border-color: rgba(139, 92, 246, 0.2);
    }

    .role-header {
      display: flex;
      align-items: flex-start;
      gap: 12px;
      margin-bottom: 12px;
    }

    .role-icon {
      width: 40px;
      height: 40px;
      border-radius: 10px;
      display: flex;
      align-items: center;
      justify-content: center;
      flex-shrink: 0;
    }

    .role-icon.company_admin {
      background: rgba(239, 68, 68, 0.1);
      color: #ef4444;
    }

    .role-icon.employee {
      background: rgba(59, 130, 246, 0.1);
      color: #3b82f6;
    }

    .role-icon.custom {
      background: rgba(249, 115, 22, 0.1);
      color: #f97316;
    }

    .role-info {
      flex: 1;
    }

    .role-info h4 {
      margin: 0 0 4px 0;
      font-size: 16px;
      font-weight: 600;
      color: #1f2937;
    }

    .role-type {
      font-size: 12px;
      color: #64748b;
    }

    .role-badges {
      display: flex;
      gap: 6px;
    }

    .badge {
      padding: 2px 8px;
      border-radius: 6px;
      font-size: 11px;
      font-weight: 500;
    }

    .badge.system {
      background: rgba(139, 92, 246, 0.15);
      color: #8b5cf6;
    }

    .badge.default {
      background: rgba(79, 70, 229, 0.15);
      color: #4338ca;
    }

    .role-description {
      margin: 0 0 12px 0;
      font-size: 13px;
      color: #64748b;
      line-height: 1.5;
    }

    .role-stats {
      display: flex;
      align-items: center;
      gap: 16px;
      margin-bottom: 12px;
    }

    .users-count {
      display: flex;
      align-items: center;
      gap: 6px;
      font-size: 13px;
      color: #64748b;
    }

    .role-actions {
      display: flex;
      gap: 8px;
      padding-top: 12px;
      border-top: 1px solid #e2e8f0;
    }

    /* Empty State */
    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      padding: 60px 20px;
      text-align: center;
      color: #64748b;
    }

    .empty-state svg {
      margin-bottom: 16px;
      opacity: 0.5;
    }

    .empty-state h3 {
      margin: 0 0 8px 0;
      font-size: 18px;
      font-weight: 600;
      color: #1f2937;
    }

    .empty-state p {
      margin: 0 0 20px 0;
      font-size: 14px;
    }

    /* Loading State */
    .loading-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: 100px 20px;
    }

    .spinner {
      width: 40px;
      height: 40px;
      border: 3px solid #e2e8f0;
      border-top-color: #4f46e5;
      border-radius: 50%;
      animation: spin 1s linear infinite;
      margin-bottom: 16px;
    }

    @keyframes spin {
      to { transform: rotate(360deg); }
    }

    /* Error State */
    .error-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: 100px 20px;
      text-align: center;
    }

    .error-state svg {
      color: #ef4444;
      margin-bottom: 16px;
    }

    .error-state h3 {
      margin: 0 0 8px 0;
      font-size: 20px;
      font-weight: 600;
      color: #1f2937;
    }

    .error-state p {
      margin: 0 0 20px 0;
      font-size: 14px;
      color: #64748b;
    }

    /* Modal */
    .modal-overlay {
      position: fixed;
      top: 0;
      left: 0;
      right: 0;
      bottom: 0;
      background: rgba(0, 0, 0, 0.5);
      display: flex;
      align-items: center;
      justify-content: center;
      z-index: 1000;
      padding: 20px;
    }

    .modal {
      background: #ffffff;
      border-radius: 16px;
      width: 100%;
      max-width: 560px;
      max-height: 90vh;
      overflow: hidden;
      display: flex;
      flex-direction: column;
    }

    .modal-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      padding: 20px 24px;
      border-bottom: 1px solid #e2e8f0;
    }

    .modal-header h2 {
      margin: 0;
      font-size: 18px;
      font-weight: 600;
      color: #1f2937;
    }

    .close-btn {
      width: 36px;
      height: 36px;
      display: flex;
      align-items: center;
      justify-content: center;
      background: #f8fafc;
      border: none;
      border-radius: 8px;
      color: #64748b;
      cursor: pointer;
      transition: all 0.2s;
    }

    .close-btn:hover {
      background: #e2e8f0;
      color: #1f2937;
    }

    .modal-body {
      padding: 24px;
      overflow-y: auto;
    }

    .form-group {
      margin-bottom: 20px;
    }

    .form-group label {
      display: block;
      margin-bottom: 8px;
      font-size: 14px;
      font-weight: 500;
      color: #1f2937;
    }

    .form-group input,
    .form-group select,
    .form-group textarea {
      width: 100%;
      padding: 12px 14px;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 10px;
      font-size: 14px;
      color: #1f2937;
      outline: none;
      transition: all 0.2s;
    }

    .form-group input:focus,
    .form-group select:focus,
    .form-group textarea:focus {
      border-color: #4f46e5;
      background: #fff;
    }

    .checkbox-label {
      display: flex;
      align-items: center;
      gap: 10px;
      cursor: pointer;
    }

    .checkbox-label input {
      width: auto;
    }

    .permissions-section {
      margin-top: 16px;
    }

    .role-modal {
      max-width: 700px;
      max-height: 90vh;
    }

    .role-modal .modal-body {
      max-height: 70vh;
      overflow-y: auto;
    }

    .permission-item input {
      width: auto;
    }

    /* User Popup - Enhanced UI/UX */
    .popup-overlay {
      position: fixed;
      top: 0;
      left: 0;
      right: 0;
      bottom: 0;
      background: rgba(15, 23, 42, 0.6);
      backdrop-filter: blur(4px);
      display: flex;
      align-items: center;
      justify-content: center;
      z-index: 1000;
      padding: 20px;
      animation: fadeIn 0.2s ease-out;
    }

    @keyframes fadeIn {
      from { opacity: 0; }
      to { opacity: 1; }
    }

    .popup-container {
      background: #ffffff;
      border-radius: 12px;
      box-shadow: 0 25px 50px -12px rgba(0, 0, 0, 0.25);
      max-width: 680px;
      width: 100%;
      max-height: 85vh;
      overflow: hidden;
      display: flex;
      flex-direction: column;
      animation: slideUp 0.3s cubic-bezier(0.16, 1, 0.3, 1);
    }

    .user-popup {
      max-width: 680px;
    }

    @keyframes slideUp {
      from { transform: translateY(30px) scale(0.97); opacity: 0; }
      to { transform: translateY(0) scale(1); opacity: 1; }
    }

    .popup-header {
      padding: 16px 24px;
      border-bottom: 1px solid #e2e8f0;
      display: flex;
      align-items: center;
      justify-content: space-between;
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
    }

    .header-title {
      display: flex;
      align-items: center;
      gap: 12px;
    }

    .header-icon {
      width: 36px;
      height: 36px;
      background: rgba(255, 255, 255, 0.2);
      border-radius: 10px;
      display: flex;
      align-items: center;
      justify-content: center;
      color: white;
    }

    .popup-header h2 {
      margin: 0;
      font-size: 16px;
      font-weight: 600;
      color: white;
      letter-spacing: -0.01em;
    }

    .popup-header .close-btn {
      background: rgba(255, 255, 255, 0.15);
      border: none;
      color: white;
      width: 32px;
      height: 32px;
      border-radius: 8px;
      cursor: pointer;
      display: flex;
      align-items: center;
      justify-content: center;
      transition: all 0.2s;
    }

    .popup-header .close-btn:hover {
      background: rgba(255, 255, 255, 0.25);
      transform: scale(1.05);
    }

    .popup-body {
      padding: 0;
      overflow-y: auto;
      flex: 1;
      background: #f8fafc;
    }

    .form-section {
      padding: 20px 24px;
      background: white;
      border-bottom: 1px solid #e2e8f0;
    }

    .form-section:last-child {
      border-bottom: none;
    }

    .section-title {
      display: flex;
      align-items: center;
      gap: 10px;
      margin-bottom: 16px;
      font-size: 13px;
      font-weight: 600;
      color: #475569;
      text-transform: uppercase;
      letter-spacing: 0.03em;
    }

    .section-title svg {
      color: #6366f1;
    }

    .section-title .badge {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      color: white;
      font-size: 11px;
      font-weight: 600;
      padding: 2px 8px;
      border-radius: 10px;
      margin-left: auto;
    }

    .form-grid {
      display: grid;
      grid-template-columns: repeat(2, 1fr);
      gap: 16px;
    }

    .form-grid .form-group {
      display: flex;
      flex-direction: column;
      gap: 6px;
    }

    .form-grid .form-group.full-width {
      grid-column: 1 / -1;
    }

    .form-grid .form-group label {
      font-size: 12px;
      font-weight: 500;
      color: #475569;
    }

    .form-grid .form-group label .required {
      color: #ef4444;
      font-weight: 600;
    }

    .form-grid .form-group input,
    .form-grid .form-group select,
    .form-grid .form-group textarea {
      padding: 10px 14px;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 8px;
      color: #1e293b;
      font-size: 13px;
      transition: all 0.2s;
      font-family: inherit;
    }

    .form-grid .form-group textarea {
      resize: vertical;
      min-height: 60px;
    }

    .form-grid .form-group input:hover,
    .form-grid .form-group select:hover,
    .form-grid .form-group textarea:hover {
      border-color: #cbd5e1;
    }

    .form-grid .form-group input:focus,
    .form-grid .form-group select:focus,
    .form-grid .form-group textarea:focus {
      outline: none;
      border-color: #6366f1;
      background: white;
      box-shadow: 0 0 0 3px rgba(99, 102, 241, 0.1);
    }

    .form-grid .form-group input::placeholder,
    .form-grid .form-group textarea::placeholder {
      color: #94a3b8;
    }

    .checkbox-label-inline {
      display: flex;
      align-items: center;
      gap: 10px;
      cursor: pointer;
      font-size: 13px;
      color: #475569;
    }

    .checkbox-label-inline input[type="checkbox"] {
      display: none;
    }

    .checkbox-label-inline .checkmark {
      width: 18px;
      height: 18px;
      border: 2px solid #cbd5e1;
      border-radius: 4px;
      display: flex;
      align-items: center;
      justify-content: center;
      transition: all 0.2s;
      flex-shrink: 0;
    }

    .checkbox-label-inline input[type="checkbox"]:checked + .checkmark {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      border-color: transparent;
    }

    .checkbox-label-inline input[type="checkbox"]:checked + .checkmark::after {
      content: '';
      width: 5px;
      height: 9px;
      border: solid white;
      border-width: 0 2px 2px 0;
      transform: rotate(45deg);
      margin-bottom: 2px;
    }

    .role-popup {
      max-width: 750px;
    }

    .popup-footer {
      padding: 16px 24px;
      border-top: 1px solid #e2e8f0;
      display: flex;
      gap: 12px;
      justify-content: flex-end;
      background: white;
    }

    .popup-footer .btn-secondary {
      padding: 10px 20px;
      background: white;
      color: #64748b;
      border: 1px solid #e2e8f0;
      border-radius: 8px;
      font-weight: 500;
      font-size: 13px;
      cursor: pointer;
      transition: all 0.2s;
    }

    .popup-footer .btn-secondary:hover {
      background: #f8fafc;
      border-color: #cbd5e1;
      color: #1e293b;
    }

    .popup-footer .btn-primary {
      padding: 10px 20px;
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      color: white;
      border: none;
      border-radius: 8px;
      font-weight: 500;
      font-size: 13px;
      cursor: pointer;
      display: flex;
      align-items: center;
      gap: 8px;
      transition: all 0.2s;
      box-shadow: 0 2px 4px rgba(102, 126, 234, 0.25);
    }

    .popup-footer .btn-primary:hover:not(:disabled) {
      transform: translateY(-1px);
      box-shadow: 0 4px 12px rgba(102, 126, 234, 0.35);
    }

    .popup-footer .btn-primary:disabled {
      opacity: 0.5;
      cursor: not-allowed;
    }

    /* Vehicle Grid - Card-based Selection */
    .vehicle-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(140px, 1fr));
      gap: 12px;
      max-height: 220px;
      overflow-y: auto;
      padding: 4px;
    }

    .vehicle-card {
      position: relative;
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 8px;
      padding: 16px 12px;
      background: white;
      border: 2px solid #e2e8f0;
      border-radius: 12px;
      cursor: pointer;
      transition: all 0.2s cubic-bezier(0.4, 0, 0.2, 1);
    }

    .vehicle-card:hover {
      border-color: #c7d2fe;
      background: #fafbff;
      transform: translateY(-2px);
      box-shadow: 0 4px 12px rgba(99, 102, 241, 0.1);
    }

    .vehicle-card.selected {
      border-color: #6366f1;
      background: rgba(79, 70, 229, 0.06);
      box-shadow: 0 4px 12px rgba(99, 102, 241, 0.15);
    }

    .vehicle-card-check {
      position: absolute;
      top: 8px;
      right: 8px;
      width: 20px;
      height: 20px;
      border: 2px solid #e2e8f0;
      border-radius: 50%;
      display: flex;
      align-items: center;
      justify-content: center;
      transition: all 0.2s;
      background: white;
    }

    .vehicle-card.selected .vehicle-card-check {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      border-color: transparent;
      color: white;
    }

    .vehicle-card-icon {
      width: 48px;
      height: 48px;
      background: linear-gradient(135deg, #f1f5f9 0%, #e2e8f0 100%);
      border-radius: 12px;
      display: flex;
      align-items: center;
      justify-content: center;
      color: #64748b;
      transition: all 0.2s;
    }

    .vehicle-card.selected .vehicle-card-icon {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
      color: white;
    }

    .vehicle-card-info {
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 4px;
      text-align: center;
    }

    .vehicle-card-name {
      font-size: 12px;
      font-weight: 600;
      color: #1e293b;
      max-width: 100%;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .vehicle-card-plate {
      font-size: 10px;
      font-weight: 500;
      color: white;
      background: linear-gradient(135deg, #64748b 0%, #475569 100%);
      padding: 2px 8px;
      border-radius: 8px;
      letter-spacing: 0.5px;
    }

    .vehicle-card.selected .vehicle-card-plate {
      background: linear-gradient(135deg, #6366f1 0%, #4f46e5 100%);
    }

    .vehicle-card-status {
      position: absolute;
      top: 8px;
      left: 8px;
    }

    .vehicle-card-status .status-dot {
      display: block;
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: #94a3b8;
    }

    .vehicle-card-status.active .status-dot {
      background: #22c55e;
      box-shadow: 0 0 0 3px rgba(34, 197, 94, 0.2);
    }

    .no-vehicles {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      gap: 12px;
      padding: 32px 24px;
      background: linear-gradient(135deg, #f8fafc 0%, #f1f5f9 100%);
      border: 2px dashed #e2e8f0;
      border-radius: 12px;
    }

    .no-vehicles-icon {
      width: 64px;
      height: 64px;
      background: white;
      border-radius: 16px;
      display: flex;
      align-items: center;
      justify-content: center;
      color: #cbd5e1;
      box-shadow: 0 4px 12px rgba(0, 0, 0, 0.05);
    }

    .no-vehicles-text {
      font-size: 14px;
      font-weight: 600;
      color: #64748b;
    }

    .no-vehicles-hint {
      font-size: 12px;
      color: #94a3b8;
      text-align: center;
      font-size: 12px;
      font-style: italic;
    }

    /* Users Table */
    .users-table {
      background: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 12px;
      overflow: hidden;
    }

    .users-table table {
      width: 100%;
      border-collapse: collapse;
    }

    .users-table th,
    .users-table td {
      padding: 14px 16px;
      text-align: left;
      border-bottom: 1px solid #e2e8f0;
    }

    .users-table th {
      background: #f8fafc;
      font-size: 12px;
      font-weight: 600;
      color: #64748b;
      text-transform: uppercase;
    }

    .users-table tr:last-child td {
      border-bottom: none;
    }

    .users-table tr:hover {
      background: #f8fafc;
    }

    .user-cell {
      min-width: 200px;
    }

    .user-info {
      display: flex;
      align-items: center;
      gap: 12px;
    }

    .user-avatar {
      width: 40px;
      height: 40px;
      background: linear-gradient(135deg, #8b5cf6 0%, #6366f1 100%);
      border-radius: 10px;
      display: flex;
      align-items: center;
      justify-content: center;
      font-weight: 600;
      font-size: 16px;
      color: #fff;
      flex-shrink: 0;
    }

    .user-details {
      display: flex;
      flex-direction: column;
    }

    .user-name {
      font-weight: 500;
      color: #1f2937;
    }

    .user-phone {
      font-size: 12px;
      color: #64748b;
    }

    .role-badge {
      display: inline-block;
      padding: 4px 10px;
      background: rgba(99, 102, 241, 0.1);
      color: #6366f1;
      border-radius: 6px;
      font-size: 12px;
      font-weight: 500;
    }

    .role-badge.default {
      background: rgba(100, 116, 139, 0.1);
      color: #64748b;
    }

    .vehicle-count {
      font-size: 13px;
      color: #64748b;
    }

    .status-pill {
      display: inline-block;
      padding: 4px 10px;
      border-radius: 12px;
      font-size: 12px;
      font-weight: 500;
    }

    .status-pill.active {
      background: rgba(34, 197, 94, 0.15);
      color: #22c55e;
    }

    .status-pill.suspended {
      background: rgba(239, 68, 68, 0.15);
      color: #ef4444;
    }

    .table-actions {
      display: flex;
      gap: 8px;
    }

    .action-btn {
      width: 32px;
      height: 32px;
      display: flex;
      align-items: center;
      justify-content: center;
      background: #f8fafc;
      border: 1px solid #e2e8f0;
      border-radius: 8px;
      color: #64748b;
      cursor: pointer;
      transition: all 0.2s;
    }

    .action-btn:hover {
      background: #e2e8f0;
      color: #1f2937;
    }

    .action-btn.active:hover {
      background: rgba(239, 68, 68, 0.1);
      border-color: rgba(239, 68, 68, 0.3);
      color: #ef4444;
    }

    .modal-footer {
      display: flex;
      justify-content: flex-end;
      gap: 12px;
      padding: 16px 24px;
      border-top: 1px solid #e2e8f0;
    }

    /* Responsive */
    @media (max-width: 768px) {
      .company-header-card {
        flex-direction: column;
        text-align: center;
      }

      .company-meta {
        justify-content: center;
      }

      .company-actions {
        width: 100%;
        justify-content: center;
      }

      .section-header {
        flex-direction: column;
        align-items: stretch;
      }

      .search-filter {
        flex-direction: column;
      }

      .search-box {
        width: 100%;
      }

      .permissions-grid {
        grid-template-columns: 1fr;
      }
    }

    /* ── Quota mensuel de scans de factures IA ── */
    .scan-quota-card {
      display: flex; align-items: center; gap: 16px; flex-wrap: wrap;
      background: var(--admin-card-bg, #ffffff);
      border: 1px solid var(--admin-border, #e2e8f0);
      border-radius: 12px;
      padding: 14px 16px;
      margin-bottom: 24px;
    }
    .scan-quota-head { display: flex; align-items: center; gap: 12px; flex: 1 1 260px; min-width: 0; }
    .scan-quota-icon {
      flex: 0 0 auto;
      width: 36px; height: 36px; border-radius: 10px;
      display: grid; place-items: center;
      color: #ffffff;
      background: linear-gradient(135deg, #8b5cf6, #6d28d9);
    }
    .scan-quota-txt h3 { margin: 0; font-size: 14px; font-weight: 700; }
    .scan-quota-txt p { margin: 2px 0 0; font-size: 12.5px; opacity: .75; }
    .scan-quota-default-tag, .scan-quota-off-tag {
      margin-left: 6px; padding: 1px 7px; border-radius: 999px;
      font-size: 10.5px; font-weight: 700;
      background: #ede9fe; color: #6d28d9;
    }
    .scan-quota-off-tag { background: #fee2e2; color: #b91c1c; }
    .scan-quota-form { display: flex; align-items: center; gap: 8px; }
    .scan-quota-icon.off { background: linear-gradient(135deg, #f59e0b, #d97706); }
    .scan-quota-icon.sub { background: linear-gradient(135deg, #06b6d4, #0e7490); }
    .sub-days {
      margin-left: 8px; padding: 1px 8px; border-radius: 999px;
      font-size: 10.5px; font-weight: 700; font-variant-numeric: tabular-nums;
    }
    .sub-days.ok { background: #d1fae5; color: #047857; }
    .sub-days.warn { background: #fef3c7; color: #b45309; }
    .sub-days.bad { background: #fee2e2; color: #b91c1c; }
    .btn-paid {
      display: inline-flex; align-items: center; gap: 7px;
      padding: 9px 16px; border-radius: 10px; border: 1px solid #6ee7b7;
      background: #ecfdf5; color: #047857; font-size: 13.5px; font-weight: 650; cursor: pointer;
      transition: all 0.2s;
    }
    .btn-paid:hover:not(:disabled) { background: #d1fae5; }
    .btn-paid:disabled { opacity: .6; cursor: default; }
    .auto-suspend-switch {
      display: flex; align-items: center; gap: 8px; flex: 0 0 auto;
      font-size: 13px; font-weight: 600; color: #1f2937; cursor: pointer;
      padding: 8px 14px; border: 1px solid #e2e8f0; border-radius: 10px; background: #f8fafc;
    }
    .auto-suspend-switch input { width: 18px; height: 18px; accent-color: #6d28d9; cursor: pointer; }
    .scan-quota-form input {
      width: 120px; padding: 8px 10px;
      border: 1px solid var(--admin-border, #e2e8f0); border-radius: 8px;
      font-size: 13px; background: transparent; color: inherit;
    }
    .scan-quota-hint { flex-basis: 100%; margin: 0; font-size: 11.5px; opacity: .55; }
    /* Crédit IA : barre + consommation du mois, libellé du champ, équivalence en scans */
    .scan-credit-etat {
      display: flex; align-items: center; flex-wrap: wrap; gap: 4px 10px;
      margin-top: 4px; font-size: 12.5px;
    }
    .scan-credit-etat > span:not(.scan-quota-default-tag) { opacity: .75; }
    .scan-credit-label { font-size: 12.5px; font-weight: 600; opacity: .8; white-space: nowrap; }
    .scan-credit-equivalence { opacity: .8; font-weight: 600; }
    /* Ventilation du crédit IA du mois par fonction */
    .credit-ventilation {
      list-style: none; margin: 8px 0 0; padding: 0;
      display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 4px 16px;
      font-size: 12px;
    }
    .credit-ventilation li { display: flex; align-items: baseline; gap: 6px; }
    .credit-ventilation-libelle { flex: 1 1 auto; opacity: .75; }
    .credit-ventilation-part { min-width: 38px; text-align: right; opacity: .6; font-variant-numeric: tabular-nums; }
    .credit-ventilation-vide { margin: 6px 0 0; font-size: 12px; opacity: .6; }
    .scan-quota-msg { flex-basis: 100%; margin: 0; font-size: 12px; font-weight: 600; color: #6d28d9; }
  `]
})
export class AdminCompanyDetailsComponent implements OnInit, OnDestroy {
  /** Administrateur restreint : pas de suppression ni de réinitialisation (migration 063). */
  readonly restreint = inject(AdminService).isRestricted();
  private destroy$ = new Subject<void>();
  companyId: number = 0;
  company: Client | null = null;
  vehicles: AdminVehicle[] = [];
  filteredVehicles: AdminVehicle[] = [];
  roles: CompanyRole[] = [];
  filteredRoles: CompanyRole[] = [];
  users: SystemUser[] = [];
  filteredUsers: SystemUser[] = [];
  loading = true;

  activeTab: 'vehicles' | 'roles' | 'users' = 'vehicles';
  vehicleSearch = '';
  vehicleStatusFilter = 'all';
  roleSearch = '';
  userSearch = '';
  userStatusFilter = 'all';

  showVehiclePopup = false;
  selectedVehicle: any = null;

  showRoleModal = false;
  editingRole: CompanyRole | null = null;
  roleForm: {
    name: string;
    description: string;
    roleType: 'employee' | 'system_admin' | 'company_admin' | 'custom';
    isDefault: boolean;
    permissions: Record<string, any>;
  } = {
    name: '',
    description: '',
    roleType: 'employee',
    isDefault: false,
    permissions: {}
  };

  showUserModal = false;
  editingUser: SystemUser | null = null;
  userForm: {
    firstName: string;
    lastName: string;
    dateOfBirth: string;
    cin: string;
    email: string;
    password: string;
    phone: string;
    roleId: number | null;
    assignedVehicleIds: number[];
  } = {
    firstName: '',
    lastName: '',
    dateOfBirth: '',
    cin: '',
    email: '',
    password: '',
    phone: '',
    roleId: null,
    assignedVehicleIds: []
  };


  constructor(
    private router: Router,
    private route: ActivatedRoute,
    private adminService: AdminService,
    private authService: AuthService,
    private cdr: ChangeDetectorRef
  ) {}

  /** Super-admin : prend le POV de cet utilisateur (voir l'app exactement comme lui). */
  impersonate(user: SystemUser) {
    if (!confirm(`Voir l'application en tant que ${user.name} (société ${this.company?.name || ''}) ?`)) return;
    // L'appel est authentifié avec le token admin (espace /admin). On démarre ensuite
    // la session client au périmètre de la cible, puis on bascule vers l'app client.
    this.adminService.impersonate(user.id).pipe(takeUntil(this.destroy$)).subscribe({
      next: (response) => {
        this.authService.beginImpersonation(response);
        window.location.href = '/dashboard';
      },
      error: (err) => {
        console.error('Impersonation error:', err);
        alert("Impossible de prendre le POV de cet utilisateur.");
      }
    });
  }

  ngOnInit() {
    this.route.params.pipe(takeUntil(this.destroy$)).subscribe(params => {
      this.companyId = +params['id'];
      this.loadCompanyDetails();
    });
  }

  loadCompanyDetails() {
    this.loading = true;

    this.adminService.getClient(this.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: (company) => {
        this.company = company || null;
        if (this.company) {
          this.loadVehicles();
          this.loadRoles();
          this.loadUsers();
          this.loadScanQuota();
        }
        this.loading = false;
        this.cdr.detectChanges();
      },
      error: (err) => {
        console.error('Error loading company:', err);
        this.company = null;
        this.loading = false;
        this.cdr.detectChanges();
      }
    });
  }

  // ── Crédit IA mensuel de la société (jetons, 22/09/2026) — toute l'IA ─────────
  /** Crédit du mois (budget effectif, consommation, recharge) pour la barre ; null = inconnu. */
  scanCredit: CreditIa | null = null;
  /** Réglage enregistré en jetons (null = défaut plateforme ou ancien quota). */
  scanCreditTokens: number | null = null;
  /** ANCIEN quota en nombre de scans, lu tant qu'aucun crédit en jetons n'est réglé. */
  scanCreditLegacy: number | null = null;
  /** Champ de saisie (jetons, texte brut : « 150 000 » permis) : '' = défaut plateforme. */
  scanQuotaInput: string | number | null = '';
  scanQuotaSaving = false;
  scanQuotaMsg = '';
  readonly SCAN_CREDIT_DEFAULT = SCAN_CREDIT_DEFAULT;
  readonly SCAN_CREDIT_MAX = SCAN_CREDIT_MAX;
  readonly formatJetons = formatJetons;
  readonly libelleRecharge = libelleRecharge;

  /** Sous le champ : « ≈ N scans par mois » pour la saisie en cours, ou le motif du refus. */
  get aideSaisie(): string {
    return aideSaisieCredit(this.scanQuotaInput);
  }

  /** Consommation du mois par fonction (scans, assistant, rapports IA…), plus grosse d'abord. */
  get ventilation(): LigneVentilation[] {
    return ventilationCredit(this.scanCredit);
  }

  loadScanQuota() {
    this.adminService.getSociete(this.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: (s) => {
        this.scanCredit = creditDepuisFiche(s);
        this.scanCreditTokens = s?.invoiceScanMonthlyTokens ?? null;
        this.scanCreditLegacy = s?.invoiceScanMonthlyLimit ?? null;
        this.scanQuotaInput = saisieInitialeCredit(s);
        this.autoSuspendEnabled = (s as any)?.autoSuspendEnabled ?? true;
        this.apiAccessEnabled = (s as any)?.apiAccessEnabled === true;
        this.restitutionDemandee = (s as any)?.dataRestitutionRequestedAt ?? null;
        this.restitutionEnCours = !!this.restitutionDemandee && !(s as any)?.dataRestitutionClosedAt;
        this.donneesSupprimees = (s as any)?.dataPurgedAt ?? null;
        // Échéance & facturation (carte Abonnement)
        this.subExpiresAt = (s as any)?.subscriptionExpiresAt ?? null;
        this.subExpiryInput = this.subExpiresAt ? String(this.subExpiresAt).substring(0, 10) : '';
        this.subStatus = (s as any)?.subscriptionStatus ?? '';
        this.subLastPaymentAt = (s as any)?.lastPaymentAt ?? null;
        this.subNextAmount = (s as any)?.nextPaymentAmount ?? null;
        this.subBillingCycle = (s as any)?.billingCycle || 'yearly';
        this.offreGpa = (s as any)?.selfServiceSubscription === true;
        this.subAutomatique = (s as any)?.automatedSubscription === true;
        this.cdr.detectChanges();
      },
      error: (err) => console.error('Error loading scan quota:', err)
    });
  }

  /** Carte « Abonnement — échéance » : date modifiable + marquer comme payé. */
  subExpiresAt: string | null = null;
  subExpiryInput = '';
  subStatus = '';
  subLastPaymentAt: string | null = null;
  subNextAmount: number | null = null;
  subBillingCycle = 'yearly';
  /** Offre GPA ; cycle automatique en cours : ni échéance ni règlement posés à la main (règle n°17). */
  offreGpa = false;
  subAutomatique = false;
  subSaving = false;
  subPaying = false;
  subMsg = '';

  get adminCurrency(): string {
    return (environment as { defaultCurrency?: string }).defaultCurrency || 'TND';
  }

  get subDaysRemaining(): number | null {
    if (!this.subExpiresAt) return null;
    return Math.ceil((new Date(this.subExpiresAt).getTime() - Date.now()) / 86400000);
  }

  get cycleLabel(): string {
    switch (this.subBillingCycle) {
      case 'monthly': return 'Mensuel';
      case 'quarterly': return 'Trimestriel';
      case 'semiannual': return 'Semestriel';
      default: return 'Annuel';
    }
  }

  saveSubscriptionExpiry() {
    if (!this.subExpiryInput) { this.subMsg = 'Choisissez une date.'; return; }
    this.subSaving = true;
    this.subMsg = '';
    this.adminService.setSubscriptionExpiry(this.companyId, this.subExpiryInput).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => {
        this.subSaving = false;
        this.subExpiresAt = r?.subscriptionExpiresAt ?? this.subExpiryInput;
        this.subStatus = r?.subscriptionStatus ?? this.subStatus;
        this.subMsg = 'Échéance enregistrée.';
        this.cdr.detectChanges();
        setTimeout(() => { this.subMsg = ''; this.cdr.detectChanges(); }, 2500);
        this.loadCompanyDetails();          // rafraîchit le badge de statut du header
      },
      error: (err) => { this.subSaving = false; this.subMsg = err?.error?.message || "L'enregistrement a échoué. Réessayez."; this.cdr.detectChanges(); }
    });
  }

  markPaid() {
    const future = this.subExpiresAt && new Date(this.subExpiresAt).getTime() > Date.now();
    const base = future
      ? `l'échéance courante (${new Date(this.subExpiresAt as string).toLocaleDateString('fr-FR')})`
      : `aujourd'hui`;
    if (!confirm(`Marquer l'abonnement de « ${this.company?.name || 'cette société'} » comme payé ?\n\nL'échéance sera prolongée d'un cycle (${this.cycleLabel}) à partir de ${base}, et le paiement enregistré à la date du jour.`)) return;
    this.subPaying = true;
    this.subMsg = '';
    this.adminService.markSubscriptionPaid(this.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: () => {
        this.subPaying = false;
        this.subMsg = 'Paiement enregistré — abonnement prolongé.';
        this.cdr.detectChanges();
        setTimeout(() => { this.subMsg = ''; this.cdr.detectChanges(); }, 3000);
        this.loadScanQuota();               // recharge échéance/paiement affichés
        this.loadCompanyDetails();          // rafraîchit le badge de statut du header
      },
      error: (err) => { this.subPaying = false; this.subMsg = err?.error?.message || 'Le renouvellement a échoué. Réessayez.'; this.cdr.detectChanges(); }
    });
  }

  /** Interrupteur « accès API » (par société, migration 065). */
  apiAccessEnabled = false;
  apiAccessSaving = false;
  apiAccessMsg = '';
  toggleApiAccess(ev: Event) {
    const input = ev.target as HTMLInputElement;
    const enabled = input.checked;
    if (enabled && !confirm(`Activer l'accès API pour « ${this.company?.name || 'cette société'} » ?\n\nSon administrateur pourra générer, depuis son profil, des jetons à usage unique pour lire les arrêts de ses véhicules depuis un logiciel extérieur.`)) {
      input.checked = false;
      this.apiAccessEnabled = false;
      this.cdr.detectChanges();
      return;
    }
    this.apiAccessSaving = true;
    this.apiAccessMsg = '';
    this.adminService.setApiAccess(this.companyId, enabled).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => {
        this.apiAccessSaving = false;
        this.apiAccessEnabled = r?.apiAccessEnabled ?? enabled;
        input.checked = this.apiAccessEnabled;
        this.apiAccessMsg = this.apiAccessEnabled
          ? 'Accès API activé.'
          : 'Accès API désactivé — les jetons en attente ne fonctionnent plus.';
        this.cdr.detectChanges();
        setTimeout(() => { this.apiAccessMsg = ''; this.cdr.detectChanges(); }, 3500);
      },
      error: (err) => {
        this.apiAccessSaving = false;
        input.checked = this.apiAccessEnabled;
        this.apiAccessMsg = err?.error?.message || 'Le changement a échoué. Réessayez.';
        this.cdr.detectChanges();
      }
    });
  }

  /** Demande de restitution des données (migration 072) : en cours, elle retient la suppression automatique. */
  restitutionEnCours = false;
  restitutionDemandee: string | null = null;
  donneesSupprimees: string | null = null;
  restitutionSaving = false;
  restitutionMsg = '';
  toggleRestitution(ev: Event) {
    const input = ev.target as HTMLInputElement;
    const enCours = input.checked;
    if (!enCours && !confirm(`Clôturer la demande de restitution de « ${this.company?.name || 'cette société'} » ?\n\nLes données ont bien été remises au client ? La suppression automatique reprend ensuite normalement.`)) {
      input.checked = true;
      return;
    }
    this.restitutionSaving = true;
    this.restitutionMsg = '';
    this.adminService.setDataRestitution(this.companyId, enCours).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => {
        this.restitutionSaving = false;
        this.restitutionEnCours = r.inProgress;
        this.restitutionDemandee = r.requestedAt;
        input.checked = this.restitutionEnCours;
        this.restitutionMsg = this.restitutionEnCours ? 'Demande enregistrée.' : 'Demande clôturée.';
        this.cdr.detectChanges();
      },
      error: () => {
        this.restitutionSaving = false;
        input.checked = this.restitutionEnCours;   // restaure l'état réel dans le DOM
        this.restitutionMsg = 'Le changement a échoué. Réessayez.';
        this.cdr.detectChanges();
      }
    });
  }

  /** Interrupteur « suspension automatique à l'expiration » (par société). */
  autoSuspendEnabled = true;
  autoSuspendSaving = false;
  autoSuspendMsg = '';
  toggleAutoSuspend(ev: Event) {
    const input = ev.target as HTMLInputElement;
    const enabled = input.checked;
    if (!enabled && !confirm(`Désactiver la suspension automatique pour « ${this.company?.name || 'cette société'} » ?\n\nUne fois expirée, elle gardera l'accès à l'application (bannière rouge permanente) tant que vous ne la suspendez pas manuellement.`)) {
      // Annulé : le binding [checked] ne se ré-applique pas quand la valeur
      // n'a pas changé (true→true) — on restaure le DOM directement, sinon la
      // case reste décochée à l'écran alors que rien n'a été enregistré.
      input.checked = true;
      this.autoSuspendEnabled = true;
      this.cdr.detectChanges();
      return;
    }
    this.autoSuspendSaving = true;
    this.autoSuspendMsg = '';
    this.adminService.setAutoSuspend(this.companyId, enabled).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => {
        this.autoSuspendSaving = false;
        this.autoSuspendEnabled = r?.autoSuspendEnabled ?? enabled;
        input.checked = this.autoSuspendEnabled;
        this.loadScanQuota();               // offre GPA : l'échéance redevient modifiable ou non
        this.autoSuspendMsg = this.autoSuspendEnabled
          ? 'Suspension automatique activée.'
          : 'Suspension automatique désactivée — cette société ne sera jamais bloquée automatiquement.';
        this.cdr.detectChanges();
        setTimeout(() => { this.autoSuspendMsg = ''; this.cdr.detectChanges(); }, 3500);
      },
      error: (err) => {
        this.autoSuspendSaving = false;
        input.checked = this.autoSuspendEnabled;   // restaure l'état réel dans le DOM
        this.autoSuspendMsg = err?.status === 404
          ? "Échec : l'API ne connaît pas encore cet interrupteur — redéployez le backend (update.sh api)."
          : 'Le changement a échoué. Réessayez.';
        this.cdr.detectChanges();
      }
    });
  }

  saveScanQuota() {
    // Chaîne brute du champ texte (ou nombre, ou null) : le helper absorbe tout, garde le 0
    // (« désactiver ») que l'ancien `|| ''` transformait en défaut, et refuse « 150.000 ».
    const parsed = parseScanCreditInput(this.scanQuotaInput);
    if (!parsed.ok) {
      this.scanQuotaMsg = parsed.message;
      return;
    }
    const tokens = parsed.tokens;
    this.scanQuotaSaving = true;
    this.scanQuotaMsg = '';
    this.adminService.setScanQuota(this.companyId, tokens).pipe(takeUntil(this.destroy$)).subscribe({
      next: (res) => {
        this.scanQuotaSaving = false;
        this.scanCreditTokens = tokens;
        // Le serveur ne relit plus l'ancien quota en scans (il n'y écrit qu'une ombre pour
        // le retour arrière) et rend le crédit qui s'applique désormais : la barre est
        // redessinée sans relire toute la fiche.
        this.scanCreditLegacy = null;
        this.scanCredit = creditDepuisFiche({
          invoiceScanBudgetTokens: res?.budgetTokens,
          invoiceScanUsedTokens: res?.usedTokens,
          invoiceScanPercentUsed: res?.percentUsed,
          invoiceScanUsedThisMonth: res?.scansThisMonth,
          invoiceScanResetsAt: res?.resetsAt,
          aiCreditByFeature: res?.byFeature
        }) ?? this.scanCredit;
        this.scanQuotaMsg = 'Crédit IA enregistré.';
        this.cdr.detectChanges();
        setTimeout(() => { this.scanQuotaMsg = ''; this.cdr.detectChanges(); }, 2500);
      },
      error: (err) => {
        this.scanQuotaSaving = false;
        this.scanQuotaMsg = err?.error?.message || "Échec de l'enregistrement.";
        this.cdr.detectChanges();
      }
    });
  }

  loadVehicles() {
    this.adminService.getVehicles().pipe(takeUntil(this.destroy$)).subscribe({
      next: (vehicles) => {
        this.vehicles = vehicles.filter(v => v.companyId === this.companyId);
        this.filterVehicles();
      },
      error: (err) => console.error('Error loading vehicles:', err)
    });
  }

  loadRoles() {
    this.adminService.getCompanyRoles(this.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: (roles) => {
        this.roles = roles;
        this.filterRoles();
      },
      error: (err) => {
        console.error('Error loading roles:', err);
        this.roles = [];
        this.filterRoles();
      }
    });
  }

  loadUsers() {
    this.adminService.getCompanyUsers(this.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: (users) => {
        this.users = users;
        this.filterUsers();
      },
      error: (err) => {
        console.error('Error loading users:', err);
        this.users = [];
        this.filterUsers();
      }
    });
  }

  filterVehicles() {
    this.filteredVehicles = this.vehicles.filter(v => {
      const matchesSearch = !this.vehicleSearch || 
        v.name.toLowerCase().includes(this.vehicleSearch.toLowerCase()) ||
        (v.plate && v.plate.toLowerCase().includes(this.vehicleSearch.toLowerCase()));
      const matchesStatus = this.vehicleStatusFilter === 'all' || v.status === this.vehicleStatusFilter;
      return matchesSearch && matchesStatus;
    });
  }

  filterRoles() {
    this.filteredRoles = this.roles.filter(r => {
      return !this.roleSearch || r.name.toLowerCase().includes(this.roleSearch.toLowerCase());
    });
  }

  filterUsers() {
    this.filteredUsers = this.users.filter(u => {
      const matchesSearch = !this.userSearch || 
        u.name.toLowerCase().includes(this.userSearch.toLowerCase()) ||
        u.email.toLowerCase().includes(this.userSearch.toLowerCase()) ||
        (u.cin && u.cin.toLowerCase().includes(this.userSearch.toLowerCase()));
      const matchesStatus = this.userStatusFilter === 'all' || u.status === this.userStatusFilter;
      return matchesSearch && matchesStatus;
    });
  }

  goBack() {
    this.router.navigate(['/admin/clients']);
  }

  editCompany() {
    this.router.navigate(['/admin/clients'], { queryParams: { edit: this.companyId } });
  }

  /** Suspension/réactivation de l'abonnement depuis la fiche (confirmation avant coupure). */
  // ── Remise à zéro des données de la société ──────────────────────────────
  showResetModal = false;
  resetLoading = false;
  resetDeleting = false;
  resetDone = false;
  resetError = '';
  resetConfirmName = '';
  resetPreview: CompanyResetResult | null = null;

  /** « Conservé : … ses utilisateurs » — sauf les comptes chauffeurs désactivés. */
  get resetKeptUsersText(): string {
    // Avant l'aperçu comme après : resetPreview porte l'aperçu (dryRun) jusqu'à l'exécution.
    return keptUsersText(this.resetPreview);
  }

  /** Aperçu : comptes chauffeurs qui seront désactivés (vide si aucun). */
  get resetDriverAccountsPreviewText(): string {
    return this.resetDone ? '' : driverAccountsPreviewText(this.resetPreview);
  }

  /** Résultat : comptes chauffeurs désactivés (vide si aucun). */
  get resetDriverAccountsResultText(): string {
    return this.resetDone ? driverAccountsResultText(this.resetPreview) : '';
  }

  openResetModal() {
    this.showResetModal = true;
    this.resetDone = false;
    this.resetError = '';
    this.resetConfirmName = '';
    this.resetPreview = null;
    this.resetLoading = true;
    // Aperçu : de simples comptages côté serveur, aucune transaction ni verrou.
    this.adminService.resetCompanyData(this.companyId, '', true).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => { this.resetPreview = r; this.resetLoading = false; this.cdr.detectChanges(); },
      error: (e) => { this.resetLoading = false; this.resetError = e?.error?.message || "L'aperçu a échoué."; this.cdr.detectChanges(); },
    });
  }

  closeResetModal() {
    if (this.resetDeleting) return;   // pendant la suppression réelle seulement
    this.showResetModal = false;
    if (this.resetDone) this.loadCompanyDetails();
  }

  confirmReset() {
    if (!this.resetPreview || this.resetLoading) return;
    if (this.resetConfirmName.trim() !== (this.company?.name || '').trim()) return;
    this.resetLoading = true;
    this.resetDeleting = true;
    this.resetError = '';
    this.adminService.resetCompanyData(this.companyId, this.resetConfirmName.trim(), false).pipe(takeUntil(this.destroy$)).subscribe({
      next: (r) => { this.resetPreview = r; this.resetDone = true; this.resetLoading = false; this.resetDeleting = false; this.cdr.detectChanges(); },
      error: (e) => {
        this.resetLoading = false; this.resetDeleting = false;
        // Le serveur annule tout sur erreur ; mais une coupure réseau après validation reste possible :
        // on invite à rouvrir l'aperçu plutôt que d'affirmer que rien n'a bougé.
        this.resetError = (e?.error?.message || 'La remise à zéro a échoué.') + ' Rouvrez l\'aperçu pour vérifier l\'état actuel.';
        this.cdr.detectChanges();
      },
    });
  }

  togglingStatus = false;
  toggleSuspension(reactivate: boolean) {
    const name = this.company?.name || 'cette société';
    if (!reactivate && !confirm(`Suspendre l'abonnement de « ${name} » ?\n\nTous ses utilisateurs perdront immédiatement l'accès à l'application, jusqu'à réactivation.`)) return;
    this.togglingStatus = true;
    const call = reactivate ? this.adminService.activateClient(this.companyId) : this.adminService.suspendClient(this.companyId);
    call.subscribe({
      next: () => { this.togglingStatus = false; this.loadCompanyDetails(); },
      error: () => { this.togglingStatus = false; alert("Le changement de statut a échoué. Réessayez."); }
    });
  }

  formatDate(date: Date): string {
    return new Date(date).toLocaleDateString('fr-FR', { 
      year: 'numeric', 
      month: 'long', 
      day: 'numeric' 
    });
  }

  getVehicleStatusLabel(status: string): string {
    const labels: Record<string, string> = {
      'available': 'Disponible',
      'in_use': 'En service',
      'maintenance': 'Maintenance'
    };
    return labels[status] || status;
  }

  getRoleTypeLabel(type: string): string {
    const labels: Record<string, string> = {
      'system_admin': 'Administrateur système',
      'company_admin': 'Administrateur société',
      'employee': 'Employé',
      'custom': 'Personnalisé'
    };
    return labels[type] || type;
  }


  // Vehicle actions
  openAddVehicle() {
    this.selectedVehicle = null;
    this.showVehiclePopup = true;
  }

  editVehicle(vehicle: AdminVehicle) {
    this.selectedVehicle = {
      id: vehicle.id,
      name: vehicle.name,
      plate: vehicle.plate,
      brand: vehicle.brand,
      model: vehicle.model,
      year: vehicle.year,
      type: vehicle.type,
      status: vehicle.status,
      mileage: vehicle.mileage,
      fuelTankCapacity: vehicle.fuelTankCapacity,
      color: vehicle.color,
      fuelType: vehicle.fuelType,
      companyId: vehicle.companyId,
      hasGPS: vehicle.hasGps,
      gpsDeviceId: vehicle.gpsDeviceId,
      gpsImei: vehicle.gpsImei,
      gpsMat: vehicle.gpsMat,
      gpsBrand: vehicle.gpsBrand,
      gpsModel: vehicle.gpsModel,
      gpsFirmwareVersion: vehicle.gpsFirmwareVersion,
      gpsFuelSensorMode: vehicle.gpsFuelSensorMode,
      gpsSimNumber: vehicle.gpsSimNumber,
      gpsSimOperator: vehicle.gpsSimOperator,
      gpsInstallationDate: vehicle.gpsInstallationDate
    };
    this.showVehiclePopup = true;
  }

  closeVehiclePopup() {
    this.showVehiclePopup = false;
    this.selectedVehicle = null;
  }

  onVehicleSaved(formData: any) {
    // Identifiants sans espaces de bord, et appareil existant choisi désigné par son id :
    // mêmes règles que l'écran Véhicules (vehicle-gps-save.helpers.ts, 14/09/2026).
    const gpsDeviceId = gpsDeviceIdToSend(formData);

    const vehicleData = {
      name: formData.name,
      type: formData.type,
      brand: formData.brand || undefined,
      model: formData.model || undefined,
      plate: formData.plate || undefined,
      year: formData.year || undefined,
      color: formData.color || undefined,
      status: formData.status,
      mileage: formData.mileage || 0,
      fuelType: formData.fuelType || undefined,
      fuelTankCapacity: formData.fuelTankCapacity || undefined,
      companyId: this.companyId,
      hasGps: formData.hasGPS || false,
      gpsDeviceId,
      gpsImei: formData.hasGPS ? trimIdentifier(formData.gpsImei) : undefined,
      gpsMat: formData.hasGPS ? trimIdentifier(formData.gpsMat) : undefined,
      gpsBrand: formData.hasGPS ? formData.gpsBrand || undefined : undefined,
      gpsModel: formData.hasGPS ? formData.gpsModel || undefined : undefined,
      gpsFirmwareVersion: formData.hasGPS ? formData.gpsFirmwareVersion || undefined : undefined,
      gpsFuelSensorMode: formData.hasGPS ? formData.gpsFuelSensorMode || undefined : undefined,
      gpsSimNumber: formData.hasGPS ? trimIdentifier(formData.gpsSimNumber) : undefined,
      gpsSimOperator: formData.hasGPS ? formData.gpsSimOperator || undefined : undefined,
      gpsInstallationDate: formData.hasGPS ? formData.gpsInstallationDate || undefined : undefined
    };

    if (this.selectedVehicle?.id) {
      this.adminService.updateVehicle(this.selectedVehicle.id, vehicleData).pipe(takeUntil(this.destroy$)).subscribe({
        next: (enregistre) => {
          // Doublon d’identifiant déjà en base : enregistré, mais signalé (non bloquant).
          if (enregistre?.warning) alert(enregistre.warning);
          this.closeVehiclePopup();
          this.loadVehicles();
        },
        error: (err) => {
          console.error('Error updating vehicle:', err);
          // Le serveur explique le refus (doublon IMEI/MAT/SIM, société…) : le montrer.
          const msg: string = err?.error?.message || 'Erreur lors de la modification du véhicule';
          // Cet écran ne sait pas enchaîner le remplacement de boîtier que le message
          // propose : indiquer où le faire plutôt qu'une consigne impossible à suivre.
          alert(err?.error?.replaceSuggested
            ? `${msg}\n\nLe remplacement de boîtier se confirme depuis le menu « Vehicules » de l'administration : ` +
              `rééditez-y ce véhicule avec les mêmes valeurs.`
            : msg);
          this.cdr.detectChanges();
        }
      });
    } else {
      this.creerVehicule(vehicleData);
    }
  }

  /**
   * Création, avec la porte de sortie du 09/10/2026 (HTZ 344) : quand le refus vient d'une fiche
   * boîtier strictement vide (jamais connectée, sans véhicule ni donnée) qui porte le MAT ou la
   * SIM saisis, le serveur la désigne (releaseSuggestedDeviceId) ; on propose de la libérer puis
   * on recommence la même création. Tout autre refus s'affiche tel quel.
   */
  private creerVehicule(vehicleData: Partial<AdminVehicle>) {
    this.adminService.createVehicle(vehicleData).pipe(takeUntil(this.destroy$)).subscribe({
      next: () => {
        this.closeVehiclePopup();
        this.loadVehicles();
      },
      error: (err) => {
        console.error('Error creating vehicle:', err);
        const msg: string = err?.error?.message || 'Erreur lors de la création du véhicule';
        const ficheMorte = releaseSuggestedDeviceId(err?.error);
        if (ficheMorte) {
          const ok = confirm(
            `${msg}\n\n` +
            `Libérer la fiche boîtier #${ficheMorte} (jamais connectée, sans véhicule ni donnée) ` +
            `et recommencer la création ?`
          );
          if (ok) { this.libererFicheEtRecreer(ficheMorte, vehicleData); return; }
          this.cdr.detectChanges();
          return;
        }
        alert(msg);
        this.cdr.detectChanges();
      }
    });
  }

  private libererFicheEtRecreer(deviceId: number, vehicleData: Partial<AdminVehicle>) {
    this.adminService.releaseEmptyGpsDevice(deviceId, vehicleData.companyId).pipe(takeUntil(this.destroy$)).subscribe({
      next: () => this.creerVehicule(vehicleData),
      error: (err) => {
        console.error('Error releasing empty GPS device:', err);
        // Le serveur refuse (la fiche a communiqué, porte des données ou a disparu) : le dire.
        alert(err?.error?.message || `Impossible de libérer la fiche boîtier #${deviceId}.`);
        this.cdr.detectChanges();
      }
    });
  }

  // Role actions
  openAddRole() {
    this.editingRole = null;
    this.roleForm = {
      name: '',
      description: '',
      roleType: 'employee',
      isDefault: false,
      permissions: {}
    };
    this.showRoleModal = true;
  }

  editRole(role: CompanyRole) {
    this.editingRole = role;
    this.roleForm = {
      name: role.name,
      description: role.description || '',
      roleType: role.roleType,
      isDefault: role.isDefault,
      permissions: role.permissions ? { ...role.permissions } : {}
    };
    this.showRoleModal = true;
  }

  closeRoleModal() {
    this.showRoleModal = false;
    this.editingRole = null;
  }

  onPermissionsChange(permissions: Record<string, any>) {
    this.roleForm.permissions = permissions;
  }

  saveRole() {
    const roleData = {
      name: this.roleForm.name,
      description: this.roleForm.description || undefined,
      roleType: this.roleForm.roleType,
      isDefault: this.roleForm.isDefault,
      permissions: this.roleForm.permissions as Record<string, any>
    };

    if (this.editingRole) {
      this.adminService.updateRole(this.editingRole.id, roleData).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => {
          this.closeRoleModal();
          this.loadRoles();
        },
        error: (err) => {
          console.error('Error updating role:', err);
          alert('Erreur lors de la modification du rôle');
        }
      });
    } else {
      this.adminService.createRole(roleData).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => {
          this.closeRoleModal();
          this.loadRoles();
        },
        error: (err) => {
          console.error('Error creating role:', err);
          alert('Erreur lors de la création du rôle');
        }
      });
    }
  }

  deleteRole(role: CompanyRole) {
    if (!confirm(`Êtes-vous sûr de vouloir supprimer le rôle "${role.name}" ?`)) {
      return;
    }

    this.adminService.deleteRole(role.id).pipe(takeUntil(this.destroy$)).subscribe({
      next: () => this.loadRoles(),
      error: (err) => {
        console.error('Error deleting role:', err);
        alert('Erreur lors de la suppression du rôle');
      }
    });
  }

  // User actions
  openAddUser() {
    this.editingUser = null;
    this.userForm = {
      firstName: '',
      lastName: '',
      dateOfBirth: '',
      cin: '',
      email: '',
      password: '',
      phone: '',
      roleId: null,
      assignedVehicleIds: []
    };
    this.showUserModal = true;
  }

  editUser(user: SystemUser) {
    this.editingUser = user;
    const nameParts = user.name.split(' ');
    this.userForm = {
      firstName: nameParts[0] || '',
      lastName: nameParts.slice(1).join(' ') || '',
      dateOfBirth: user.dateOfBirth ? new Date(user.dateOfBirth).toISOString().split('T')[0] : '',
      cin: user.cin || '',
      email: user.email,
      password: '',
      phone: user.phone || '',
      roleId: user.roleId || null,
      assignedVehicleIds: user.assignedVehicleIds || []
    };
    this.showUserModal = true;
  }

  closeUserModal() {
    this.showUserModal = false;
    this.editingUser = null;
  }

  isUserFormValid(): boolean {
    const f = this.userForm;
    const basicValid = f.firstName.trim() && f.lastName.trim() && f.email.trim() && f.cin.trim();
    if (this.editingUser) {
      return !!basicValid;
    }
    return !!(basicValid && f.password.trim());
  }

  isVehicleAssigned(vehicleId: number): boolean {
    return this.userForm.assignedVehicleIds.includes(vehicleId);
  }

  toggleVehicleAssignment(vehicleId: number) {
    const index = this.userForm.assignedVehicleIds.indexOf(vehicleId);
    if (index === -1) {
      this.userForm.assignedVehicleIds.push(vehicleId);
    } else {
      this.userForm.assignedVehicleIds.splice(index, 1);
    }
  }

  saveUser() {
    const fullName = `${this.userForm.firstName.trim()} ${this.userForm.lastName.trim()}`;
    
    if (this.editingUser) {
      const updateData: any = {
        name: fullName,
        email: this.userForm.email,
        phone: this.userForm.phone || undefined,
        dateOfBirth: this.userForm.dateOfBirth ? new Date(this.userForm.dateOfBirth) : undefined,
        cin: this.userForm.cin,
        roleId: this.userForm.roleId,
        assignedVehicleIds: this.userForm.assignedVehicleIds
      };
      if (this.userForm.password) {
        updateData.password = this.userForm.password;
      }

      this.adminService.updateUser(this.editingUser.id, updateData).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => {
          this.closeUserModal();
          this.loadUsers();
        },
        error: (err) => {
          console.error('Error updating user:', err);
          alert(err.error?.message || 'Erreur lors de la modification de l\'utilisateur');
        }
      });
    } else {
      const userData = {
        name: fullName,
        email: this.userForm.email,
        password: this.userForm.password,
        phone: this.userForm.phone || undefined,
        dateOfBirth: this.userForm.dateOfBirth ? new Date(this.userForm.dateOfBirth) : undefined,
        cin: this.userForm.cin,
        companyId: this.companyId,
        roleId: this.userForm.roleId || undefined,
        assignedVehicleIds: this.userForm.assignedVehicleIds
      };

      this.adminService.createUser(userData).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => {
          this.closeUserModal();
          this.loadUsers();
        },
        error: (err) => {
          console.error('Error creating user:', err);
          alert(err.error?.message || 'Erreur lors de la création de l\'utilisateur');
        }
      });
    }
  }

  toggleUserStatus(user: SystemUser) {
    if (user.status === 'active') {
      this.adminService.suspendUser(user.id).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => this.loadUsers(),
        error: (err) => {
          console.error('Error suspending user:', err);
          alert('Erreur lors de la suspension de l\'utilisateur');
        }
      });
    } else {
      this.adminService.activateUser(user.id).pipe(takeUntil(this.destroy$)).subscribe({
        next: () => this.loadUsers(),
        error: (err) => {
          console.error('Error activating user:', err);
          alert('Erreur lors de l\'activation de l\'utilisateur');
        }
      });
    }
  }

  ngOnDestroy() {
    this.destroy$.next();
    this.destroy$.complete();
  }
}
