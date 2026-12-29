import { of, throwError } from 'rxjs';
import { AdminRelancesComponent, TYPES_RELANCE } from './admin-relances.component';

/** Historique des relances GPA (règle n°15) : consultation seule, chaque type de message est traduit. */
describe('Console admin — relances abonnement', () => {
  const message = { id: 1, companyId: 30, companyName: 'Client GPA', recipientEmail: 'a@b.tn', kind: 'abonnement_j', status: 'sent',
    attempts: 1, createdAt: '2027-01-06T14:00:00Z', sentAt: '2027-01-06T14:00:05Z', lastAttemptAt: null, subscriptionStatus: 'grace', lastError: null };
  const ecran = (reponse: any = of({ items: [message], total: 120 })) => {
    const admin: any = { getSubscriptionMessages: jest.fn(() => reponse) };
    return { admin, c: new AdminRelancesComponent(admin, { markForCheck: () => {} } as any) };
  };

  it('charge, traduit et pagine', () => {
    const { c, admin } = ecran();
    c.ngOnInit();
    expect(c.type(c.items[0].kind)).toBe('Abonnement — échéance');
    expect(c.envoi('failed')).toBe('Échec');
    expect(c.abonnement('grace')).toBe('Période de grâce');
    expect(c.pages).toBe(3);
    c.aller(2);
    expect(admin.getSubscriptionMessages).toHaveBeenLastCalledWith('', '', 2, 50);
    c.statut = 'failed'; c.recherche = 'client'; c.filtrer();
    expect(admin.getSubscriptionMessages).toHaveBeenLastCalledWith('failed', 'client', 1, 50);
  });

  it('les 13 relances et les 2 messages de paiement ont un libellé', () => expect(Object.keys(TYPES_RELANCE)).toHaveLength(15));

  it('une erreur du serveur est dite, la liste est vidée', () => {
    const { c } = ecran(throwError(() => ({ error: { message: 'Historique réservé' } })));
    c.ngOnInit();
    expect(c.erreur).toBe('Historique réservé');
    expect(c.items).toEqual([]);
  });
});
