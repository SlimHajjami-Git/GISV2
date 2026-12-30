import { Component, OnInit, OnDestroy, ChangeDetectorRef } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Subject, takeUntil } from 'rxjs';
import { AppLayoutComponent } from './shared/app-layout.component';
import { USER_PREF_PIPES } from '../pipes/user-preference-pipes';
import { Router } from '@angular/router';
import { ApiService, OnlinePaymentConfig, SubscriptionOrder } from '../services/api.service';
import { AuthService } from '../services/auth.service';
import { CONTACT_GPA } from '../services/subscription-status.service';
import { environment } from '../environments/environment';
import { isClicToPayPage, pageViewFor, paymentErrorMessage } from './paiement.helpers';

/** Cycles de facturation connus du serveur ; semiannual = 6 mois. */
type BillingCycle = 'monthly' | 'quarterly' | 'semiannual' | 'yearly';

/** Même jour N mois plus tard, ramené au dernier jour du mois s'il n'existe pas (31 août → 28 février), comme DateTime.AddMonths. */
export function ajouterMois(depart: number, mois: number): Date {
  const d = new Date(depart);
  const jour = d.getDate();
  d.setDate(1);
  d.setMonth(d.getMonth() + mois);
  d.setDate(Math.min(jour, new Date(d.getFullYear(), d.getMonth() + 1, 0).getDate()));
  return d;
}

/**
 * Abonnement & paiement.
 *
 * CE QUE CETTE PAGE PROMET — rien qu'elle ne puisse tenir. Le paiement par carte
 * (ClicToPay, migration 067) n'apparaît que si le serveur le déclare ouvert
 * (/api/subscriptions/payment/config : identifiants marchand posés) ; sinon le
 * règlement reste hors ligne et la page le dit. Le paiement par carte ne fait
 * qu'envoyer le client sur la page ClicToPay : c'est le serveur qui vérifie le
 * résultat et valide la commande (écran /paiement/retour).
 *
 * TOUT VIENT DU SERVEUR — le plan courant, l'échéance et le montant dû sortent de
 * /api/subscriptions/current ; la grille des offres de /api/subscriptions. Aucun
 * prix n'est recalculé côté écran, et aucun symbole monétaire n'est écrit en dur :
 * la version précédente affichait « € » sur un déploiement facturé en dinars.
 */
@Component({
  selector: 'app-subscription',
  standalone: true,
  imports: [CommonModule, AppLayoutComponent, ...USER_PREF_PIPES],
  template: `
    <app-layout>
      <div class="sub-page">
        <header class="page-head">
          <div>
            <h1>Abonnement</h1>
            <p class="sub">Votre offre, son échéance et les formules disponibles.</p>
          </div>
        </header>

        @if (loading) {
          <div class="card skeleton">Chargement de votre abonnement…</div>
        } @else {

          <!-- Offre en cours -->
          <section class="card current" [class.expiring]="daysRemaining !== null && daysRemaining <= 7">
            <div class="current-main">
              <span class="label">Offre en cours</span>
              <h2>
                {{ currentPlan?.name || 'Aucune offre active' }}
                @if (isTrial) {
                  <span class="trial-badge">Essai gratuit</span>
                }
              </h2>
              @if (currentPlan?.description) {
                <p class="desc">{{ currentPlan.description }}</p>
              }
            </div>

            <div class="current-facts">
              <div class="fact">
                <!-- En essai, « Échéance » laissait croire à un abonnement payant
                     déjà engagé ; c'est la fin de l'essai qui est affichée. -->
                <span class="fact-label">{{ isTrial ? "Fin de l'essai gratuit" : 'Échéance' }}</span>
                @if (expiresAt) {
                  <!-- En toutes lettres et en français : le DatePipe, sans locale
                       fr enregistrée, écrivait « 10 September 2027 » (recette
                       client du 11/09/2026). -->
                  <span class="fact-value">{{ longDate(expiresAt) }}</span>
                  @if (daysRemaining !== null) {
                    <span class="fact-note" [class.warn]="daysRemaining <= 7">
                      {{ daysRemaining > 0 ? 'dans ' + daysRemaining + ' jour(s)' : 'échue' }}
                    </span>
                  }
                } @else {
                  <span class="fact-value muted">—</span>
                }
              </div>
              <div class="fact">
                <span class="fact-label">{{ isTrial ? "Règlement à la souscription" : 'Prochain règlement' }}</span>
                <!-- Le montant SUIT le cycle coché dans le panneau d'achat (recette client
                     du 11/09/2026 : « 96 € choisi en bas, 144 € affiché en haut ») ; panneau
                     fermé, c'est le prochain règlement connu du serveur. -->
                @if (headerAmount != null) {
                  <span class="fact-value">{{ headerAmount | appCurrency }}</span>
                  <span class="fact-note">{{ headerCycleLabel }}</span>
                  @if (headerFollowsChoice) {
                    <span class="fact-note">{{ headerChoiceNote }}</span>
                  }
                  <!-- Plan tarifé par véhicule : montrer le détail du calcul pour
                       que le montant ne tombe pas du ciel (3 € × N véhicules × 12). -->
                  @if (headerPerVehicle && perVehicleUnitMonthly != null) {
                    <span class="fact-note">
                      {{ perVehicleUnitMonthly | appCurrency }} / véhicule / mois
                      × {{ vehiclesBilled }} véhicule{{ vehiclesBilled > 1 ? 's' : '' }}@if (headerCycleMonths > 1) { × {{ headerCycleMonths }} mois}
                    </span>
                  }
                } @else {
                  <span class="fact-value muted">—</span>
                }
              </div>
            </div>
          </section>

          <!-- Consommation par rapport aux limites du plan -->
          @if (usage) {
            <section class="card">
              <h3 class="card-title">Utilisation</h3>
              <div class="quota-grid">
                @for (q of quotas; track q.label) {
                  <div class="quota">
                    <div class="quota-head">
                      <span>{{ q.label }}</span>
                      <!-- Une limite à 0 signifie « pas inclus dans l'offre »,
                           jamais « illimité ». L'affichage « ∞ » promettait des
                           boîtiers GPS sans limite sur un plan qui n'en autorise
                           aucun — exactement l'inverse. -->
                      <span class="quota-num">{{ q.current }} <span class="of">/ {{ q.max > 0 ? q.max : 'non inclus' }}</span></span>
                    </div>
                    <div class="bar"><div class="bar-fill" [style.width.%]="q.pct" [class.full]="q.pct >= 90"></div></div>
                  </div>
                }
              </div>
            </section>
          }

          <!-- Commande en cours : le client a commandé, la plateforme valide à
               réception du règlement. Une seule commande en attente à la fois. -->
          @if (pendingOrder) {
            <section class="card order-pending">
              <div class="order-head">
                <span class="order-dot"></span>
                <div>
                  <h3 class="card-title tight">Commande en attente de validation</h3>
                  <p class="order-line">
                    {{ pendingOrder.planName }} — {{ cycleLabel(pendingOrder.billingCycle) }} —
                    <strong>{{ pendingOrder.amount | appCurrency }}</strong>
                    <span class="order-date">passée le {{ pendingOrder.createdAt | date:'dd/MM/yyyy' }}</span>
                  </p>
                  @if (cardPaymentEnabled) {
                    <p class="order-hint">
                      Réglez-la par carte bancaire : votre abonnement est activé dès que la banque confirme le paiement.
                      Vous pouvez aussi régler par virement, nous validons sous 24&nbsp;h ouvrées.
                    </p>
                  } @else {
                    <p class="order-hint">
                      Nous activerons votre abonnement dès réception du règlement, sous 24&nbsp;h ouvrées.
                      Vous serez averti dans l'application.
                    </p>
                  }
                  <p class="order-hint">Pour changer de formule, choisissez-en une autre ci-dessous : elle remplacera cette commande.</p>
                </div>
                <div class="order-buttons">
                  @if (cardPaymentEnabled) {
                    <button class="btn-pay" [disabled]="busy" (click)="payPending()">
                      <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><rect x="2" y="5" width="20" height="14" rx="2"/><path d="M2 10h20"/></svg>
                      {{ busy && paying ? 'Redirection…' : 'Payer par carte' }}
                    </button>
                  }
                  <button class="btn-cancel-order" [disabled]="busy" (click)="cancelPending()">Annuler</button>
                </div>
              </div>
              @if (payError) { <p class="purchase-error">{{ payError }}</p> }
              @if (cardPaymentEnabled && cardPayment?.testMode) {
                <p class="test-note">Paiement en environnement de test ClicToPay : aucun débit réel.</p>
              }
            </section>
          }

          <!-- Dernier rejet : le client doit savoir pourquoi, sinon il recommande. -->
          @if (lastRejection) {
            <section class="card order-rejected">
              <strong>Votre dernière commande a été refusée.</strong>
              <p>{{ lastRejection.note }}</p>
            </section>
          }

          <!-- Grille des offres. Compte europeen (monnaie EUR) : les deux
             formules du site France, tarifees PAR VEHICULE — la grille des
             plans locaux en dinars n a aucun sens pour lui (recette client
             du 26/08/2026).
             Ces deux formules ne sont pas deux offres mais DEUX CYCLES du meme
             plan GPA : elles s achetent donc comme le reste, par le panneau de
             commande ci-dessous. Les liens « Nous contacter » qui les tenaient
             lieu de bouton renvoyaient le client vers un mail alors que la
             commande en ligne existe (recette client du 03/09/2026). -->
          <section class="card">
            <h3 class="card-title">Nos formules</h3>

            @if (isEuroAccount) {
            <!-- La carte « en cours » suit le cycle réellement souscrit : elle
                 était codée en dur sur l'annuel, si bien qu'un client semestriel
                 lisait l'annuel comme sa formule (recette client du 11/09/2026).
                 Aucune carte marquée pendant l'essai gratuit. -->
            <div class="plans plans-euro">
              <article class="plan" [class.is-current]="euroCurrentCycle === 'yearly'">
                <header>
                  <h4>Abonnement annuel</h4>
                  <span class="badges">
                    @if (euroCurrentCycle === 'yearly') { <span class="badge mine">Votre formule</span> }
                    <span class="badge">Recommandé</span>
                  </span>
                </header>
                <!-- Prix repris du plan serveur, jamais écrit en dur : la carte
                     et le montant commandé ne peuvent pas diverger. -->
                @if (euroUnitMonthly('yearly') !== null) {
                  <div class="price">
                    <strong>{{ euroUnitMonthly('yearly') | appCurrency }}</strong><span>/ véhicule / mois</span>
                  </div>
                }
                <p class="price-alt">Facturation annuelle</p>
                @if (euroCycleTotal('yearly') !== null) {
                  <p class="price-alt fleet-estimate">
                    Pour votre parc ({{ vehiclesBilled }} véhicule{{ vehiclesBilled > 1 ? 's' : '' }}) :
                    {{ euroCycleTotal('yearly') | appCurrency }} / an
                  </p>
                }
                <ul class="plan-limits">
                  <li>Toutes les fonctionnalités</li>
                  <li>Véhicules illimités</li>
                  <li>7 jours d'essai gratuits</li>
                </ul>
                <button class="btn-plan buy"
                        [disabled]="busy || isPendingChoice(euroPlan, 'yearly') || !canBuyCycle(euroPlan, 'yearly')"
                        (click)="openPurchase(euroPlan, 'yearly')">
                  {{ isPendingChoice(euroPlan, 'yearly') ? 'Commande en attente' : 'Choisir cette formule' }}
                </button>
              </article>
              <article class="plan" [class.is-current]="euroCurrentCycle === 'semiannual'">
                <header>
                  <h4>Abonnement semestriel</h4>
                  @if (euroCurrentCycle === 'semiannual') { <span class="badge mine">Votre formule</span> }
                </header>
                @if (euroUnitMonthly('semiannual') !== null) {
                  <div class="price">
                    <strong>{{ euroUnitMonthly('semiannual') | appCurrency }}</strong><span>/ véhicule / mois</span>
                  </div>
                }
                <p class="price-alt">Facturation semestrielle</p>
                @if (euroCycleTotal('semiannual') !== null) {
                  <p class="price-alt fleet-estimate">
                    Pour votre parc ({{ vehiclesBilled }} véhicule{{ vehiclesBilled > 1 ? 's' : '' }}) :
                    {{ euroCycleTotal('semiannual') | appCurrency }} / semestre
                  </p>
                }
                <ul class="plan-limits">
                  <li>Toutes les fonctionnalités</li>
                  <li>Véhicules illimités</li>
                  <li>Sans engagement pendant l'essai</li>
                </ul>
                <button class="btn-plan buy"
                        [disabled]="busy || isPendingChoice(euroPlan, 'semiannual') || !canBuyCycle(euroPlan, 'semiannual')"
                        (click)="openPurchase(euroPlan, 'semiannual')">
                  {{ isPendingChoice(euroPlan, 'semiannual') ? 'Commande en attente' : 'Choisir cette formule' }}
                </button>
              </article>
            </div>
            } @else {
            <div class="plans">
              @for (p of plans; track p.id) {
                <article class="plan" [class.is-current]="p.id === currentPlan?.id">
                  <header>
                    <h4>{{ p.name }}</h4>
                    @if (p.id === currentPlan?.id) { <span class="badge">Votre offre</span> }
                  </header>
                  <!-- Plan tarifé PAR VÉHICULE : le prix du cycle est unitaire.
                       Sans le dire — et sans montrer le montant pour LE parc du
                       client — l'écran annoncerait 36 là où la commande créée
                       vaut 36 × N véhicules (recette 01/09/2026). -->
                  <div class="price">
                    <strong>{{ p.yearlyPrice | appCurrency }}</strong>
                    <span>{{ p.pricePerVehicle ? '/ véhicule / an' : '/ an' }}</span>
                  </div>
                  @if (p.monthlyPrice > 0) {
                    <p class="price-alt">ou {{ p.monthlyPrice | appCurrency }} {{ p.pricePerVehicle ? '/ véhicule / mois' : '/ mois' }}</p>
                  }
                  @if (p.pricePerVehicle) {
                    <p class="price-alt fleet-estimate">
                      Pour votre parc ({{ vehiclesBilled }} véhicule{{ vehiclesBilled > 1 ? 's' : '' }}) :
                      {{ p.yearlyPrice * vehiclesBilled | appCurrency }} / an
                    </p>
                  }
                  <ul class="plan-limits">
                    <li>{{ p.pricePerVehicle ? 'Véhicules illimités' : p.maxVehicles + ' véhicules' }}</li>
                    <li>{{ p.maxUsers }} utilisateurs</li>
                    @if (p.gpsTracking) { <li>Suivi GPS temps réel</li> } @else { <li>Gestion sans boîtier GPS</li> }
                  </ul>

                  <!-- Seule l'offre GPA (sans matériel) s'achète en ligne : les
                       offres GPS impliquent des boîtiers, et pour l'installation
                       une intervention — elles se vendent avec un humain au bout
                       du fil. Le serveur refuse de toute façon les autres. -->
                  @if (isPurchasable(p)) {
                    <button class="btn-plan buy" [disabled]="busy"
                            (click)="openPurchase(p)">
                      Choisir cette formule
                    </button>
                  } @else {
                    <button class="btn-plan" disabled [title]="'Offre avec matériel GPS : écrivez à ' + contactGpa">Nous contacter</button>
                  }
                </article>
              }
            </div>
            }

            <!-- Panneau d'achat, COMMUN aux deux grilles : c'est lui qui mène à
                 createSubscriptionOrder. Choix du cycle, montant calculé par le
                 serveur à la commande — l'affichage ici n'est qu'un aperçu. -->
            @if (purchasePlan) {
              <div class="purchase-panel">
                <!-- Formule choisie depuis une carte « annuel / semestriel » : le cycle
                     est fixé par la carte, au montant écrit dessus. Redemander
                     « Semestriel / Annuel » ici doublonnait les cartes et brouillait
                     les montants de la page (recette du 19/10/2026). -->
                @if (!purchaseCycleFromCard) {
                  <h4>Commander « {{ purchasePlan.name }} »</h4>
                  @if (purchasePlan.pricePerVehicle) {
                    <p class="order-hint">
                      Tarif par véhicule — montants calculés pour votre parc de
                      {{ vehiclesBilled }} véhicule{{ vehiclesBilled > 1 ? 's' : '' }}.
                    </p>
                  }
                  <div class="cycle-choices">
                    @for (c of availableCycles(purchasePlan); track c.value) {
                      <label class="cycle" [class.active]="selectedCycle === c.value">
                        <input type="radio" name="cycle" [value]="c.value"
                               [checked]="selectedCycle === c.value"
                               (change)="selectedCycle = c.value" />
                        <span class="cycle-name">{{ c.label }}</span>
                        <span class="cycle-price">{{ c.price | appCurrency }}</span>
                      </label>
                    }
                  </div>
                }
                <!-- Ce que change le choix, AVANT de confirmer : cocher un cycle
                     n'enregistre rien, et une commande validée PROLONGE
                     l'abonnement à partir de l'échéance en cours. Le client qui
                     voyait « Semestriel » coché et son offre annuelle inchangée
                     en haut de page croyait à une erreur de prix (recette client
                     du 11/09/2026). Aperçu seulement : le serveur fait foi. -->
                <p class="cycle-effect">
                  <!-- Commande en attente : le panneau dit seulement ce qui la remplace,
                       sans redire l'offre en cours (trois montants dans un même
                       encadré, recette du 19/10/2026). -->
                  @if (!pendingOrder) {
                    @if (isTrial) {
                      @if (daysRemaining !== null && daysRemaining > 0) {
                        Votre règlement doit être validé avant la fin de l'essai gratuit pour éviter une interruption d'accès.
                      } @else {
                        L'accès sera rétabli dès la validation de votre règlement.
                      }
                    } @else if (currentPlan) {
                      @if (billingCycleLabel && nextPaymentAmount != null) {
                        Votre offre en cours ({{ billingCycleLabel }}, {{ nextPaymentAmount | appCurrency }})
                        reste inchangée jusqu'à la validation de votre règlement.
                      } @else {
                        Votre offre en cours reste inchangée jusqu'à la validation de votre règlement.
                      }
                    }
                  }
                  @if (selectedCyclePrice !== null && projectedExpiryLabel) {
                    Après validation : <strong>{{ selectedCyclePrice | appCurrency }}</strong>
                    — {{ cycleLabel(selectedCycle) }}, échéance
                    {{ extendsCurrentTerm ? 'repoussée' : 'fixée' }} au <strong>{{ projectedExpiryLabel }}</strong>.
                  }
                </p>
                <!-- Changement de formule : dit AVANT de confirmer que la commande
                     en attente sera remplacée (préparation du paiement en ligne). -->
                @if (pendingOrder) {
                  <p class="order-replace">
                    @if (selectionIsPending) {
                      Cette formule est déjà celle de votre commande en attente.
                    } @else {
                      Votre commande en attente ({{ pendingOrder.planName }} — {{ cycleLabel(pendingOrder.billingCycle) }} —
                      {{ pendingOrder.amount | appCurrency }}) sera remplacée par celle-ci.
                    }
                  </p>
                }
                <div class="purchase-actions">
                  @if (cardPaymentEnabled) {
                    <!-- Commande (ou remplacement) PUIS page ClicToPay : le montant payé est
                         celui que le serveur fige sur la commande, jamais celui de l'écran. -->
                    <button class="btn-plan buy" [disabled]="busy || selectionIsPending" (click)="payNow()">
                      {{ busy && paying ? 'Redirection vers le paiement…' : 'Payer par carte' }}
                    </button>
                    <button class="btn-transfer" [disabled]="busy || selectionIsPending" (click)="confirmPurchase()">
                      {{ busy && !paying ? 'Envoi…' : (pendingOrder ? 'Remplacer, régler par virement' : 'Commander, régler par virement') }}
                    </button>
                  } @else {
                    <button class="btn-plan buy" [disabled]="busy || selectionIsPending" (click)="confirmPurchase()">
                      {{ busy ? 'Envoi…' : (pendingOrder ? 'Remplacer ma commande' : 'Confirmer ma commande') }}
                    </button>
                  }
                  <button class="btn-cancel-order" [disabled]="busy" (click)="purchasePlan = null">Retour</button>
                </div>
                @if (cardPaymentEnabled) {
                  <p class="order-hint">
                    Par carte, vous réglez sur la page sécurisée ClicToPay et l'abonnement est activé dès la
                    confirmation de la banque. Par virement, nous l'activons à réception, sous 24&nbsp;h ouvrées.
                  </p>
                } @else {
                  <p class="order-hint">
                    Après votre commande, nous vous contactons pour le règlement
                    (virement ou autre) et activons l'abonnement dès réception.
                  </p>
                }
                @if (purchaseError) { <p class="purchase-error">{{ purchaseError }}</p> }
              </div>
            }

            <div class="notice">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/>
              </svg>
              @if (cardPaymentEnabled) {
                <div>
                  <strong>Paiement par carte bancaire sécurisé par ClicToPay (3-D Secure).</strong>
                  <p>Vos données de carte sont saisies chez ClicToPay, jamais dans {{ brand }}. Le règlement par virement reste possible.</p>
                </div>
              } @else {
                <div>
                  <strong>Le règlement se fait hors ligne pour l'instant.</strong>
                  <p>Votre commande est enregistrée immédiatement&nbsp;; l'abonnement est activé dès réception du règlement, sous 24&nbsp;h ouvrées.</p>
                </div>
              }
            </div>
          </section>
        }
      </div>
    </app-layout>
  `,
  styles: [`
    .sub-page { max-width: 1100px; margin: 0 auto; padding: 4px 0 40px; }

    .page-head { margin-bottom: 22px; }
    .page-head h1 { font-size: 24px; font-weight: 800; color: var(--text-primary, #0f172a); margin: 0 0 4px; letter-spacing: -.02em; }
    .page-head .sub { margin: 0; color: var(--text-secondary, #64748b); font-size: 14px; }

    .card {
      background: var(--bg-card, #fff);
      border: 1px solid var(--border-color, #e6eaf2);
      border-radius: 14px;
      padding: 22px 24px;
      margin-bottom: 18px;
    }
    .card-title { font-size: 15px; font-weight: 700; color: var(--text-primary, #0f172a); margin: 0 0 18px; }
    .skeleton { color: var(--text-secondary, #64748b); font-size: 14px; }

    .current { display: flex; flex-wrap: wrap; gap: 28px; align-items: flex-start; justify-content: space-between; }
    .current.expiring { border-color: #fca5a5; }
    .current-main .label { font-size: 11.5px; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; color: #4f46e5; }
    .current-main h2 { font-size: 22px; font-weight: 800; color: var(--text-primary, #0f172a); margin: 6px 0 4px; }
    .trial-badge {
      display: inline-block;
      vertical-align: middle;
      margin-left: 8px;
      padding: 3px 10px;
      border-radius: 999px;
      font-size: 11.5px;
      font-weight: 700;
      letter-spacing: .03em;
      background: #ecfdf5;
      border: 1px solid #6ee7b7;
      color: #047857;
    }
    .current-main .desc { margin: 0; font-size: 13.5px; color: var(--text-secondary, #64748b); max-width: 46ch; }

    .current-facts { display: flex; gap: 34px; }
    .fact { display: flex; flex-direction: column; gap: 3px; }
    .fact-label { font-size: 12px; color: var(--text-secondary, #64748b); }
    .fact-value { font-size: 17px; font-weight: 700; color: var(--text-primary, #0f172a); }
    .fact-value.muted { color: #94a3b8; font-weight: 600; }
    .fact-note { font-size: 12px; color: var(--text-secondary, #64748b); }
    .fact-note.warn { color: #b91c1c; font-weight: 600; }

    .quota-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 18px; }
    .quota-head { display: flex; justify-content: space-between; align-items: baseline; margin-bottom: 7px; font-size: 13px; color: var(--text-secondary, #64748b); }
    .quota-num { font-weight: 700; color: var(--text-primary, #0f172a); }
    .quota-num .of { font-weight: 500; color: #94a3b8; }
    .bar { height: 6px; border-radius: 99px; background: var(--bg-hover, #eef2f7); overflow: hidden; }
    .bar-fill { height: 100%; background: #4f46e5; border-radius: 99px; transition: width .3s; }
    .bar-fill.full { background: #dc2626; }

    .plans { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 16px; }
    .plan {
      border: 1px solid var(--border-color, #e6eaf2);
      border-radius: 12px;
      padding: 18px;
      display: flex; flex-direction: column; gap: 10px;
    }
    .plan.is-current { border-color: #4f46e5; box-shadow: 0 0 0 3px rgba(79,70,229,.1); }
    .plan header { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
    .plan h4 { margin: 0; font-size: 15.5px; font-weight: 700; color: var(--text-primary, #0f172a); }
    .badge { font-size: 11px; font-weight: 700; color: #4f46e5; background: rgba(79,70,229,.1); padding: 3px 8px; border-radius: 99px; white-space: nowrap; }
    .badge.mine { color: #fff; background: #4f46e5; }
    .badges { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 6px; }
    .price { display: flex; align-items: baseline; gap: 5px; }
    .price strong { font-size: 20px; font-weight: 800; color: var(--text-primary, #0f172a); }
    .price span { font-size: 12.5px; color: var(--text-secondary, #64748b); }
    .price-alt { margin: -4px 0 0; font-size: 12.5px; color: var(--text-secondary, #64748b); }
    .plan-limits { list-style: none; margin: 4px 0 0; padding: 0; display: flex; flex-direction: column; gap: 5px; }
    .plan-limits li { font-size: 13px; color: var(--text-secondary, #64748b); }
    .btn-plan {
      margin-top: auto;
      padding: 10px; border-radius: 9px; border: 1px solid var(--border-color, #e6eaf2);
      background: var(--bg-hover, #f8fafc); color: #94a3b8;
      font-size: 13.5px; font-weight: 600; cursor: not-allowed;
    }

    .btn-plan.buy {
      background: #4f46e5; color: #fff; border-color: #4f46e5; cursor: pointer;
      transition: all .2s;
    }
    .btn-plan.buy:hover:not(:disabled) { background: #4338ca; }
    .btn-plan.buy:disabled { opacity: .6; cursor: default; }

    .order-pending { border-color: #f59e0b; }
    .order-head { display: flex; gap: 14px; align-items: flex-start; }
    .order-dot {
      width: 10px; height: 10px; border-radius: 50%; margin-top: 6px;
      background: #f59e0b; flex-shrink: 0;
      box-shadow: 0 0 0 4px rgba(245,158,11,.15);
    }
    .card-title.tight { margin-bottom: 6px; }
    .order-line { margin: 0 0 4px; font-size: 14px; color: var(--text-primary, #0f172a); }
    .order-date { color: var(--text-secondary, #64748b); font-size: 12.5px; margin-left: 8px; }
    .order-hint { margin: 6px 0 0; font-size: 12.5px; color: var(--text-secondary, #64748b); line-height: 1.5; }
    .btn-cancel-order {
      margin-left: auto; padding: 8px 16px; border-radius: 9px;
      background: transparent; border: 1px solid var(--border-color, #e6eaf2);
      color: #b91c1c; font-size: 13px; font-weight: 600; cursor: pointer;
    }
    .btn-cancel-order:disabled { opacity: .5; cursor: default; }
    /* Paiement par carte (ClicToPay) sur la commande en attente. */
    .order-buttons { margin-left: auto; display: flex; gap: 8px; align-items: flex-start; flex-wrap: wrap; justify-content: flex-end; }
    .order-buttons .btn-cancel-order { margin-left: 0; }
    /* Commander et régler par virement : un moyen de paiement, pas une annulation (pas de rouge). */
    .btn-transfer {
      padding: 8px 16px; border-radius: 9px; background: transparent;
      border: 1px solid var(--border-color, #e6eaf2); color: var(--text-primary, #0f172a);
      font-size: 13px; font-weight: 600; cursor: pointer;
    }
    .btn-transfer:hover:not(:disabled) { background: var(--bg-hover, #eef2f7); }
    .btn-transfer:disabled { opacity: .5; cursor: default; }
    .btn-pay {
      display: inline-flex; align-items: center; gap: 7px;
      padding: 8px 16px; border-radius: 9px; border: 1px solid #4f46e5;
      background: #4f46e5; color: #fff; font-size: 13px; font-weight: 650; cursor: pointer; white-space: nowrap;
    }
    .btn-pay:hover:not(:disabled) { background: #4338ca; }
    .btn-pay:disabled { opacity: .6; cursor: default; }
    .btn-pay:focus-visible { outline: 3px solid rgba(79,70,229,.4); outline-offset: 2px; }
    .test-note {
      margin: 10px 0 0; padding: 6px 10px; border-radius: 8px; font-size: 12px;
      color: #92400e; background: #fef3c7; border: 1px solid #fcd34d;
    }
    @media (max-width: 600px) {
      .order-head { flex-wrap: wrap; }
      .order-buttons { margin-left: 0; width: 100%; justify-content: flex-start; }
    }

    .order-rejected {
      border-color: #fca5a5; font-size: 13.5px; color: var(--text-primary, #0f172a);
    }
    .order-rejected p { margin: 6px 0 0; color: var(--text-secondary, #64748b); }

    .purchase-panel {
      margin-top: 18px; padding: 18px;
      border: 1px solid #c7d2fe; border-radius: 12px;
      background: rgba(79,70,229,.04);
    }
    .purchase-panel h4 { margin: 0 0 14px; font-size: 15px; font-weight: 700; color: var(--text-primary, #0f172a); }
    .cycle-choices { display: grid; grid-template-columns: repeat(auto-fit, minmax(170px, 1fr)); gap: 10px; }
    .cycle {
      display: flex; flex-direction: column; gap: 4px;
      padding: 12px 14px; border: 1px solid var(--border-color, #e6eaf2);
      border-radius: 10px; cursor: pointer; background: var(--bg-card, #fff);
    }
    .cycle.active { border-color: #4f46e5; box-shadow: 0 0 0 3px rgba(79,70,229,.12); }
    .cycle input { display: none; }
    .cycle-name { font-size: 13px; font-weight: 600; color: var(--text-secondary, #64748b); }
    .cycle-price { font-size: 16px; font-weight: 800; color: var(--text-primary, #0f172a); }
    .cycle-effect {
      margin: 12px 0 0; padding: 10px 12px;
      border-radius: 9px; background: var(--bg-card, #fff);
      border: 1px dashed #c7d2fe;
      font-size: 13px; line-height: 1.55; color: var(--text-primary, #0f172a);
    }
    .cycle-effect:empty { display: none; }
    .cycle-effect:first-child { margin-top: 0; }
    .purchase-actions { display: flex; gap: 10px; margin-top: 14px; }
    .purchase-actions .btn-plan { margin-top: 0; width: auto; padding: 10px 22px; }
    .purchase-error { margin: 10px 0 0; font-size: 13px; color: #b91c1c; }
    .order-replace {
      margin: 12px 0 0; padding: 9px 12px; border-radius: 9px; font-size: 13px; line-height: 1.5;
      background: rgba(245,158,11,.1); border: 1px solid rgba(245,158,11,.45);
      color: var(--text-primary, #0f172a);
    }

    .notice {
      display: flex; gap: 12px; align-items: flex-start;
      margin-top: 20px; padding: 14px 16px;
      background: rgba(79,70,229,.06);
      border: 1px solid rgba(79,70,229,.2);
      border-radius: 11px;
      color: #3730a3;
    }
    .notice strong { display: block; font-size: 13.5px; margin-bottom: 3px; }
    /* Indigo foncé illisible sur le fond sombre : un indigo clair en thème sombre. */
    :host-context([data-theme="dark"]) .notice { color: #c7d2fe; border-color: rgba(129,140,248,.35); }
    .notice p { margin: 0; font-size: 13px; color: var(--text-secondary, #64748b); line-height: 1.5; }

    @media (max-width: 720px) {
      .current { flex-direction: column; gap: 20px; }
      .current-facts { gap: 24px; }
    }
  `]
})
export class SubscriptionComponent implements OnInit, OnDestroy {
  private destroy$ = new Subject<void>();
  readonly contactGpa = CONTACT_GPA;

  loading = true;
  plans: any[] = [];
  /** Compte facture en euros (Societe.Settings.Currency) : offre europeenne. */
  isEuroAccount = false;
  currentPlan: any = null;
  usage: any = null;
  expiresAt: string | null = null;
  nextPaymentAmount: number | null = null;
  billingCycle: string | null = null;
  /** Essai gratuit en cours (offre libre-service jamais réglée) — serveur. */
  isTrial = false;
  /** Plan tarifé par véhicule : le montant affiché = prix × parc réel. */
  pricePerVehicle = false;

  // ── Achat en libre-service ──
  orders: SubscriptionOrder[] = [];
  purchasePlan: any = null;
  selectedCycle: BillingCycle = 'yearly';
  /** Le cycle vient de la carte cliquée (formules annuel / semestriel) : pas de second choix. */
  purchaseCycleFromCard = false;
  busy = false;
  purchaseError: string | null = null;

  // ── Paiement par carte (ClicToPay, migration 067) ──
  /** Ouvert seulement si le serveur le déclare (identifiants marchand posés). */
  cardPayment: OnlinePaymentConfig | null = null;
  /** Le bouton occupé est celui du paiement (et non la commande par virement). */
  paying = false;
  payError: string | null = null;

  // Miroir de CreateSubscriptionOrderCommand.SelfPurchasablePlanCodes : seule
  // l'offre GPA (sans matériel) s'achète sans humain. Le serveur fait foi ;
  // ici on évite juste d'afficher un bouton qui échouera.
  private static readonly SELF_PURCHASABLE_CODES = ['plan-basique'];

  brand = (environment as any).brandName || 'Calypso';

  constructor(
    private apiService: ApiService,
    private authService: AuthService,
    private cdr: ChangeDetectorRef,
    private router: Router
  ) {}

  ngOnInit(): void {
    this.isEuroAccount = this.authService.getCurrentUserSync()?.currency === 'EUR';
    this.apiService.getCurrentSubscription().pipe(takeUntil(this.destroy$)).subscribe({
      next: (res: any) => {
        this.currentPlan = res?.subscriptionType ?? null;
        this.usage = res?.usage ?? null;
        this.expiresAt = res?.expiresAt ?? null;
        this.nextPaymentAmount = res?.nextPaymentAmount ?? null;
        this.billingCycle = res?.billingCycle ?? null;
        this.isTrial = !!res?.isTrial;
        this.pricePerVehicle = !!res?.pricePerVehicle;
        this.loading = false;
        this.cdr.detectChanges();
      },
      error: () => { this.loading = false; this.cdr.detectChanges(); }
    });

    this.apiService.getSubscriptions().pipe(takeUntil(this.destroy$)).subscribe({
      next: (res: any) => { this.plans = res ?? []; this.cdr.detectChanges(); },
      error: () => { this.plans = []; }
    });

    this.loadOrders();

    // Paiement par carte : bouton affiché seulement si le serveur l'a ouvert. En cas d'échec
    // de la lecture, il reste masqué : le règlement par virement fonctionne toujours.
    this.apiService.getPaymentConfig().pipe(takeUntil(this.destroy$)).subscribe({
      next: (cfg) => { this.cardPayment = cfg; this.cdr.detectChanges(); },
      error: () => { this.cardPayment = null; }
    });
  }

  get cardPaymentEnabled(): boolean {
    return !!this.cardPayment?.enabled;
  }

  /** Payer par carte la commande déjà en attente. */
  payPending(): void {
    const order = this.pendingOrder;
    if (!order || this.busy) return;
    this.busy = true;
    this.paying = true;
    this.payError = null;
    this.startCardPayment(order.id, (msg) => { this.payError = msg; });
  }

  /**
   * Panneau d'achat : commander (ou remplacer la commande en attente) PUIS payer par carte.
   * La commande est créée d'abord : c'est elle qui fige le montant que ClicToPay débitera.
   */
  payNow(): void {
    if (!this.purchasePlan || this.busy) return;
    this.busy = true;
    this.paying = true;
    this.purchaseError = null;
    this.apiService.createSubscriptionOrder(this.purchasePlan.id, this.selectedCycle, this.pendingOrder?.id)
      .pipe(takeUntil(this.destroy$)).subscribe({
        next: (order) => this.startCardPayment(order.id, (msg) => {
          // La commande existe : le client la retrouve en attente et peut payer plus tard.
          this.purchasePlan = null;
          this.payError = msg;
          this.loadOrders();
        }),
        error: (err) => {
          this.busy = false;
          this.paying = false;
          this.purchaseError = paymentErrorMessage(err, `La commande n'a pas pu être enregistrée. Réessayez ou écrivez à ${CONTACT_GPA}.`);
          this.loadOrders();
          this.cdr.detectChanges();
        }
      });
  }

  /** Demande la page ClicToPay pour la commande, puis y envoie le client. */
  private startCardPayment(orderId: number, onError: (message: string) => void): void {
    this.apiService.paySubscriptionOrder(orderId, pageViewFor(window.innerWidth))
      .pipe(takeUntil(this.destroy$)).subscribe({
        next: (start) => {
          // Une tentative précédente était déjà payée (autre onglet) : le résultat, pas une 2e page.
          if (start.alreadyPaid) {
            this.router.navigate(['/paiement/retour'], { queryParams: { ref: start.reference } });
            return;
          }
          if (!isClicToPayPage(start.formUrl)) {
            this.busy = false;
            this.paying = false;
            onError(`Le service de paiement a renvoyé une adresse inattendue. Écrivez à ${CONTACT_GPA}.`);
            this.cdr.detectChanges();
            return;
          }
          this.redirectTo(start.formUrl as string);
        },
        error: (err) => {
          this.busy = false;
          this.paying = false;
          onError(paymentErrorMessage(err, `Le paiement n'a pas pu être préparé. Réessayez ou écrivez à ${CONTACT_GPA}.`));
          this.cdr.detectChanges();
        }
      });
  }

  /** Quitte Calypso pour la page de paiement ClicToPay (isolé pour les tests). */
  redirectTo(url: string): void {
    window.location.assign(url);
  }

  private loadOrders(): void {
    this.apiService.getMySubscriptionOrders().pipe(takeUntil(this.destroy$)).subscribe({
      next: (res) => { this.orders = res ?? []; this.cdr.detectChanges(); },
      error: () => { this.orders = []; }
    });
  }

  /** La commande en attente, s'il y en a une (le serveur n'en autorise qu'une). */
  get pendingOrder(): SubscriptionOrder | null {
    return this.orders.find(o => o.status === 'pending') ?? null;
  }

  /** Le dernier rejet, montré seulement s'il est plus récent que toute autre issue. */
  get lastRejection(): SubscriptionOrder | null {
    const latest = this.orders[0]; // le serveur renvoie les plus récentes en tête
    return latest?.status === 'rejected' && latest.note ? latest : null;
  }

  /**
   * Cette formule (plan + cycle, au montant actuel) est-elle déjà la commande en
   * attente ? La recommander n'aurait pas de sens : son bouton est grisé. Toute
   * autre formule reste commandable et remplace la commande en attente.
   */
  isPendingChoice(plan: any, cycle: BillingCycle): boolean {
    const o = this.pendingOrder;
    if (!o || !plan || o.subscriptionTypeId !== plan.id || o.billingCycle !== cycle) return false;
    const price = this.availableCycles(plan).find(c => c.value === cycle)?.price;
    return price == null || Math.abs(price - o.amount) < 0.005;
  }

  /** Le choix en cours dans le panneau de commande est-il déjà la commande en attente ? */
  get selectionIsPending(): boolean {
    return !!this.purchasePlan && this.isPendingChoice(this.purchasePlan, this.selectedCycle);
  }

  isPurchasable(plan: any): boolean {
    return SubscriptionComponent.SELF_PURCHASABLE_CODES.includes(plan?.code)
      && plan?.isActive !== false;
  }

  cycleLabel(cycle: string): string {
    switch (cycle) {
      case 'monthly': return 'mensuel';
      case 'quarterly': return 'trimestriel';
      case 'semiannual': return 'semestriel';
      case 'yearly': return 'annuel';
      default: return cycle;
    }
  }

  /**
   * Les cycles proposables pour un plan : un cycle à 0 n'est pas vendable.
   * Pour un plan tarifé PAR VÉHICULE, le prix affiché est celui que le serveur
   * facturera réellement (prix du cycle × parc, au moins 1 véhicule) — montrer
   * le prix unitaire au moment où le client s'engage serait mensonger.
   */
  availableCycles(plan: any): Array<{ value: BillingCycle; label: string; price: number }> {
    const factor = plan?.pricePerVehicle ? this.vehiclesBilled : 1;
    const all: Array<{ value: BillingCycle; label: string; price: number }> = [
      { value: 'monthly', label: 'Mensuel', price: (plan?.monthlyPrice ?? 0) * factor },
      { value: 'quarterly', label: 'Trimestriel', price: (plan?.quarterlyPrice ?? 0) * factor },
      { value: 'semiannual', label: 'Semestriel', price: (plan?.semiannualPrice ?? 0) * factor },
      { value: 'yearly', label: 'Annuel', price: (plan?.yearlyPrice ?? 0) * factor }
    ];
    return all.filter(c => c.price > 0);
  }

  /** Ce cycle est-il vendable pour ce plan ? (prix renseigné côté serveur) */
  canBuyCycle(plan: any, cycle: BillingCycle): boolean {
    return this.availableCycles(plan).some(c => c.value === cycle);
  }

  /**
   * Le plan derrière les deux formules européennes : elles ne décrivent pas
   * deux offres mais DEUX CYCLES du même plan GPA, le seul que le serveur
   * autorise à l'achat en ligne. Celui du compte s'il convient, sinon celui de
   * la grille renvoyée par le serveur.
   */
  get euroPlan(): any | null {
    if (this.isPurchasable(this.currentPlan)) return this.currentPlan;
    return this.plans.find(p => this.isPurchasable(p)) ?? null;
  }

  /**
   * Le cycle souscrit, s'il correspond à l'une des deux cartes européennes :
   * même plan que ces cartes, hors essai gratuit (rien n'est encore souscrit).
   * null = aucune carte à marquer « Votre formule ».
   */
  get euroCurrentCycle(): BillingCycle | null {
    if (this.isTrial || !this.currentPlan || !this.euroPlan) return null;
    if (this.currentPlan.id !== this.euroPlan.id) return null;
    const cycle = (this.billingCycle || '').toLowerCase();
    return cycle === 'yearly' || cycle === 'semiannual' ? cycle : null;
  }

  // ── Aperçu de l'effet d'une commande (panneau d'achat) ──

  /** Montant du cycle coché pour le plan commandé, tel que le serveur le facturera. */
  get selectedCyclePrice(): number | null {
    if (!this.purchasePlan) return null;
    return this.availableCycles(this.purchasePlan).find(c => c.value === this.selectedCycle)?.price ?? null;
  }

  /**
   * L'échéance en cours est-elle encore à venir ? (la commande la prolonge alors) Jamais pendant
   * l'essai : le premier abonnement commence à la validation du règlement.
   */
  get extendsCurrentTerm(): boolean {
    if (!this.expiresAt || this.isTrial) return false;
    const t = new Date(this.expiresAt).getTime();
    return !isNaN(t) && t > Date.now();
  }

  /**
   * Échéance après validation de la commande — miroir EXACT de
   * RenewSubscriptionCommandHandler : départ = max(maintenant, échéance en
   * cours), plus la durée du cycle portée par le plan commandé (repli 30 / 90 /
   * 180 / 365 jours). Une commande prolonge l'abonnement, elle ne remplace pas
   * la période déjà réglée.
   */
  get projectedExpiry(): Date | null {
    if (!this.purchasePlan) return null;
    const start = this.extendsCurrentTerm ? new Date(this.expiresAt as string).getTime() : Date.now();
    // Offre GPA : 6 mois ou 1 an de date à date, comme le serveur.
    if (SubscriptionComponent.SELF_PURCHASABLE_CODES.includes(this.purchasePlan.code)
        && (this.selectedCycle === 'semiannual' || this.selectedCycle === 'yearly'))
      return ajouterMois(start, this.selectedCycle === 'yearly' ? 12 : 6);
    return new Date(start + this.cycleDurationDays(this.purchasePlan, this.selectedCycle) * 86400000);
  }

  get projectedExpiryLabel(): string {
    return this.longDate(this.projectedExpiry);
  }

  /** Durée d'un cycle pour un plan, avec les mêmes replis que le serveur. */
  private cycleDurationDays(plan: any, cycle: BillingCycle): number {
    const pick = (v: any, fallback: number) => (Number(v) > 0 ? Number(v) : fallback);
    switch (cycle) {
      case 'monthly': return pick(plan?.monthlyDurationDays, 30);
      case 'quarterly': return pick(plan?.quarterlyDurationDays, 90);
      case 'semiannual': return pick(plan?.semiannualDurationDays, 180);
      default: return pick(plan?.yearlyDurationDays, 365);
    }
  }

  /**
   * Date en toutes lettres, en français (« 10 septembre 2027 »), sans dépendre
   * d'une locale Angular enregistrée. Chaîne vide si la date est absente ou
   * illisible.
   */
  longDate(value: Date | string | null | undefined): string {
    if (!value) return '';
    const d = value instanceof Date ? value : new Date(value);
    if (isNaN(d.getTime())) return '';
    return d.toLocaleDateString('fr-FR', { day: 'numeric', month: 'long', year: 'numeric' });
  }

  /** Montant du cycle pour LE parc du client — ce que le serveur facturera. */
  euroCycleTotal(cycle: BillingCycle): number | null {
    return this.availableCycles(this.euroPlan).find(c => c.value === cycle)?.price ?? null;
  }

  /** Le même montant ramené au véhicule et au mois, comme l'annonce la vitrine. */
  euroUnitMonthly(cycle: BillingCycle): number | null {
    const total = this.euroCycleTotal(cycle);
    if (total == null) return null;
    return Math.round((total / this.vehiclesBilled / this.monthsOf(cycle)) * 100) / 100;
  }

  openPurchase(plan: any, cycle?: BillingCycle): void {
    if (!plan) return;
    this.purchasePlan = plan;
    this.purchaseError = null;
    const cycles = this.availableCycles(plan);
    // Le cycle demandé (carte « annuel » ou « semestriel ») fait foi s'il est
    // vendable ; sinon l'annuel (le moins cher au mois), sinon le premier.
    const wanted = cycle && cycles.some(c => c.value === cycle) ? cycle : null;
    this.purchaseCycleFromCard = !!wanted;
    this.selectedCycle = wanted
      ?? (cycles.some(c => c.value === 'yearly') ? 'yearly' : (cycles[0]?.value ?? 'yearly'));
  }

  confirmPurchase(): void {
    if (!this.purchasePlan || this.busy) return;
    this.busy = true;
    this.purchaseError = null;
    // Une commande en attente est REMPLACÉE par celle-ci : le serveur reçoit
    // laquelle, et refuse si elle a été traitée entre-temps.
    this.apiService.createSubscriptionOrder(this.purchasePlan.id, this.selectedCycle, this.pendingOrder?.id)
      .pipe(takeUntil(this.destroy$)).subscribe({
        next: () => {
          this.busy = false;
          this.purchasePlan = null;
          this.loadOrders();
        },
        error: (err) => {
          this.busy = false;
          this.purchaseError = err?.error?.message || err?.error?.error
            || `La commande n'a pas pu être enregistrée. Réessayez ou écrivez à ${CONTACT_GPA}.`;
          // La commande en attente a pu être traitée entre-temps : état à jour.
          this.loadOrders();
          this.cdr.detectChanges();
        }
      });
  }

  cancelPending(): void {
    const order = this.pendingOrder;
    if (!order || this.busy) return;
    if (!confirm('Annuler cette commande ?')) return;
    this.busy = true;
    this.apiService.cancelSubscriptionOrder(order.id)
      .pipe(takeUntil(this.destroy$)).subscribe({
        next: () => { this.busy = false; this.loadOrders(); },
        error: () => { this.busy = false; this.loadOrders(); }
      });
  }

  ngOnDestroy(): void {
    this.destroy$.next();
    this.destroy$.complete();
  }

  /** Jours restants avant échéance, ou null si aucune échéance n'est posée. */
  get daysRemaining(): number | null {
    if (!this.expiresAt) return null;
    const ms = new Date(this.expiresAt).getTime() - Date.now();
    return Math.ceil(ms / 86400000);
  }

  get billingCycleLabel(): string {
    return this.billingLabelOf(this.billingCycle);
  }

  /** « facturation semestrielle » pour un cycle donné. */
  billingLabelOf(cycle: string | null): string {
    switch ((cycle || '').toLowerCase()) {
      case 'monthly': return 'facturation mensuelle';
      case 'quarterly': return 'facturation trimestrielle';
      case 'semiannual': return 'facturation semestrielle';
      case 'yearly': return 'facturation annuelle';
      default: return '';
    }
  }

  // ── Montant en tête de page ──
  // Une commande en attente fait foi, panneau ouvert ou non : c'est elle que le
  // client va régler, et la carte de la commande juste en dessous doit dire la
  // même chose (« 336 € semestriel » en haut, « annuel 504 € » dans la commande,
  // recette du 19/10/2026). Sans commande en attente, il suit le cycle coché dans
  // le panneau d'achat : le client qui cochait « Semestriel — 96 € » lisait
  // toujours « 144 € » en haut et croyait à une erreur de prix (recette client
  // du 11/09/2026). Sinon : prochain règlement tel que le serveur le connaît.
  // L'échéance, elle, ne bouge pas : rien n'est appliqué avant la validation.

  /**
   * Une commande attend : le montant en tête est le sien, MÊME panneau ouvert.
   * Il doit dire la même chose que la carte « Commande en attente » juste en
   * dessous ; c'est le panneau qui annonce ce que le remplacement changera
   * (« 504 € » en haut, « semestriel 336 € » dans la commande : recette du 19/10/2026).
   */
  private get headerFollowsPending(): boolean {
    return !!this.pendingOrder;
  }

  /** Pas de commande en attente, panneau d'achat ouvert sur un cycle chiffré. */
  private get headerFollowsPurchase(): boolean {
    return !this.pendingOrder && !!this.purchasePlan && this.selectedCyclePrice != null;
  }

  get headerAmount(): number | null {
    if (this.headerFollowsPurchase) return this.selectedCyclePrice;
    return this.headerFollowsPending ? this.pendingOrder!.amount : this.nextPaymentAmount;
  }

  get headerCycleLabel(): string {
    if (this.headerFollowsPurchase) return this.billingLabelOf(this.selectedCycle);
    return this.headerFollowsPending ? this.billingLabelOf(this.pendingOrder!.billingCycle) : this.billingCycleLabel;
  }

  get headerCycleMonths(): number {
    if (this.headerFollowsPurchase) return this.monthsOf(this.selectedCycle);
    return this.headerFollowsPending ? this.monthsOf(this.pendingOrder!.billingCycle) : this.cycleMonths;
  }

  /** Tarif par véhicule du plan affiché en tête (plan coché, plan commandé, sinon plan en cours). */
  get headerPerVehicle(): boolean {
    if (this.headerFollowsPurchase) return !!this.purchasePlan.pricePerVehicle;
    const commande = this.headerFollowsPending ? this.pendingPlan : null;
    return commande ? !!commande.pricePerVehicle : this.pricePerVehicle;
  }

  /** Le plan de la commande en attente (grille des offres, ou plan en cours). */
  private get pendingPlan(): any | null {
    const id = this.pendingOrder?.subscriptionTypeId;
    if (id == null) return null;
    return this.plans.find(p => p.id === id) ?? (this.currentPlan?.id === id ? this.currentPlan : null);
  }

  /** Ce que le montant en tête reflète : le cycle coché, ou l'offre ET le cycle si le plan commandé n'est pas le plan en cours. */
  get headerChoiceNote(): string {
    if (this.headerFollowsPending) {
      const o = this.pendingOrder!;
      const autreOffre = !!this.currentPlan && o.subscriptionTypeId !== this.currentPlan.id;
      return (autreOffre ? `votre commande en attente (offre « ${o.planName} »)` : 'votre commande en attente')
        + ' — appliquée après validation de votre règlement';
    }
    const autrePlan = !!this.purchasePlan && !!this.currentPlan && this.purchasePlan.id !== this.currentPlan.id;
    return (autrePlan
      ? `selon l'offre « ${this.purchasePlan?.name} » et le cycle choisis ci-dessous`
      : 'selon le cycle choisi ci-dessous') + ' — appliqué après validation de votre règlement';
  }

  /** Le montant affiché diffère du prochain règlement connu : on le dit sous le montant. */
  get headerFollowsChoice(): boolean {
    if (this.headerFollowsPending) {
      const o = this.pendingOrder!;
      return o.amount !== this.nextPaymentAmount || o.billingCycle !== (this.billingCycle || '').toLowerCase();
    }
    return this.headerFollowsPurchase
      && (this.selectedCyclePrice !== this.nextPaymentAmount
        || this.selectedCycle !== (this.billingCycle || '').toLowerCase());
  }

  /** Véhicules facturés : le parc réel, au moins 1 (miroir du calcul serveur). */
  get vehiclesBilled(): number {
    return Math.max(1, this.usage?.vehicles?.current ?? 1);
  }

  /** Mois couverts par le cycle de facturation (casse serveur normalisée). */
  get cycleMonths(): number {
    return this.monthsOf(this.billingCycle);
  }

  /**
   * Mois couverts par un cycle. Le semestre DOIT être ici : sans lui il tombait
   * dans le repli annuel et le détail affichait « 2 € / véhicule / mois × 12 »
   * pour un abonnement facturé 4 € × 6 mois.
   */
  private monthsOf(cycle: string | null): number {
    switch ((cycle || 'yearly').toLowerCase()) {
      case 'monthly': return 1;
      case 'quarterly': return 3;
      case 'semiannual': return 6;
      default: return 12;
    }
  }

  /**
   * Prix mensuel par véhicule, retrouvé depuis le montant du cycle pour que le
   * détail affiché (« 3 € / véhicule / mois × 2 véhicules × 12 mois ») colle
   * toujours au montant serveur, quel que soit le tarif du plan.
   */
  get perVehicleUnitMonthly(): number | null {
    if (!this.headerPerVehicle || this.headerAmount == null) return null;
    const unit = this.headerAmount / this.vehiclesBilled / this.headerCycleMonths;
    return Math.round(unit * 100) / 100;
  }

  /** Les quotas du plan, mis en regard de la consommation réelle. */
  get quotas(): Array<{ label: string; current: number; max: number; pct: number }> {
    if (!this.usage) return [];
    const build = (label: string, node: any) => {
      const current = node?.current ?? 0;
      const max = node?.max ?? 0;
      return { label, current, max, pct: max > 0 ? Math.min(100, (current / max) * 100) : 0 };
    };
    const rows = [
      build('Véhicules', this.usage.vehicles),
      build('Utilisateurs', this.usage.users),
      build('Boîtiers GPS', this.usage.devices),
      build('Géofences', this.usage.geofences)
    ];
    // Une offre sans GPS plafonne les boîtiers et les géofences à 0 : afficher
    // « 0 / non inclus » ne renseigne sur rien et encombre l'écran (recette
    // client du 03/09/2026). On ne garde que les quotas réellement applicables.
    return rows.filter(r => r.max > 0);
  }
}
