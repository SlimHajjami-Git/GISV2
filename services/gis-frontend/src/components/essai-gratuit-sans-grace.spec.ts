import { of } from 'rxjs';
import { AppLayoutComponent } from './shared/app-layout.component';
import { SubscriptionBlockedComponent } from './subscription-blocked.component';
import { SubscriptionComponent, ajouterMois } from './subscription.component';

declare const require: (m: string) => any;
declare const __dirname: string;
const { readFileSync } = require('fs');
const { join } = require('path');

/**
 * Offre GPA (29/12/2026) : l'essai gratuit n'est plus suivi de 7 jours de grâce. Le bandeau
 * parle d'essai (rien n'est encore souscrit) et prévient de la suspension ; les écrans ne
 * promettent plus de délai ni d'usage gratuit après l'essai.
 */
describe('Essai gratuit GPA sans période de grâce', () => {
  const texte = (b: any): string => AppLayoutComponent.prototype.subBannerText.call({} as any, b);
  const essai = { level: 'danger', reason: 'expiring', isTrial: true, graceDaysLeft: null, expiresAt: null };

  it("pendant l'essai, le bandeau annonce la fin de l'essai et la suspension", () => {
    expect(texte({ ...essai, daysRemaining: 3 })).toBe(
      "L'essai gratuit de votre société se termine dans 3 jours — l'accès sera ensuite suspendu jusqu'au règlement");
    expect(texte({ ...essai, daysRemaining: 1 })).toContain('se termine dans moins de 24 heures');
  });

  it('essai terminé mais toléré par Belive : pas de suspension annoncée', () => {
    expect(texte({ ...essai, reason: 'expired', daysRemaining: -2 })).toContain('est terminé — merci de régulariser');
  });

  it('un abonnement payé garde ses textes, période de grâce comprise', () => {
    expect(texte({ level: 'danger', reason: 'grace', isTrial: false, daysRemaining: -3, graceDaysLeft: 4 }))
      .toBe("L'abonnement de votre société a expiré — l'accès sera suspendu dans 4 jours");
    expect(texte({ level: 'danger', reason: 'expiring', daysRemaining: 5, graceDaysLeft: null }))
      .toBe("L'abonnement de votre société expire dans 5 jours");
  });

  it('offre GPA en grâce : texte validé et bouton pour qui peut régler', () => {
    const grace = { level: 'danger', reason: 'grace', selfService: true, isTrial: false, daysRemaining: -3, graceDaysLeft: 4 } as any;
    expect(texte(grace)).toBe(
      "Votre abonnement est arrivé à échéance. Il vous reste 4 jours pour le renouveler avant la suspension de votre accès.");
    const bouton = (b: any, admin: boolean, url = '/dashboard') => AppLayoutComponent.prototype.subBannerAction.call(
      { permissionService: { canManageOwnSubscription: () => admin }, router: { url } } as any, b);
    expect(bouton(grace, true)).toBe('Renouveler mon abonnement');
    expect(bouton({ ...grace, isTrial: true }, true)).toBe('Choisir mon abonnement');
    expect(bouton(grace, false)).toBeNull();
    expect(bouton(grace, true, '/subscription')).toBeNull();
    expect(bouton({ ...grace, selfService: false }, true)).toBeNull();
  });

  it('page de suspension : date de conservation et contact Calypso pour GPA, contact inchangé pour un client GPS', () => {
    const page = (gpa: boolean) => {
      const http = { get: jest.fn(() => of({ dataRetainedUntil: '2027-04-06T14:00:00Z' })) };
      const c = new SubscriptionBlockedComponent({ snapshot: { queryParamMap: { get: () => 'expired' } } } as any, {} as any, http as any,
        { getCurrentUserSync: () => ({ selfServiceSubscription: gpa }) } as any, {} as any);
      c.ngOnInit();
      return c;
    };
    expect(page(true).conservation).toBe('6 avril 2027');
    expect(page(true).contactEmail).toBe('contact@belive-calypso.com');
    expect(page(false).conservation).toBe('');
    expect(page(false).contactEmail).toBe('contact@belive.tn');
  });

  it("l'écran Abonnement annonce la même échéance que le serveur : 6 mois ou 1 an, essai non reporté", () => {
    expect(ajouterMois(new Date(2027, 7, 31, 10).getTime(), 6)).toEqual(new Date(2028, 1, 29, 10));
    expect(ajouterMois(new Date(2027, 0, 6, 10).getTime(), 12)).toEqual(new Date(2028, 0, 6, 10));
    const prolonge = (isTrial: boolean) => Object.getOwnPropertyDescriptor(SubscriptionComponent.prototype, 'extendsCurrentTerm')!
      .get!.call({ isTrial, expiresAt: new Date(Date.now() + 5 * 86400000).toISOString() });
    expect(prolonge(true)).toBe(false);
    expect(prolonge(false)).toBe(true);
  });

  it("aucun écran ne promet de continuer gratuitement après l'essai", () => {
    const source = (f: string) => readFileSync(join(__dirname, f), 'utf8');
    expect(source('confirm-email.component.ts')).not.toContain('continuez gratuitement');
    expect(source('subscription.component.ts')).not.toContain("essai gratuit se poursuit jusqu'à la validation");
  });
});
