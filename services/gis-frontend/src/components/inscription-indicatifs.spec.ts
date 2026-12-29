import { TestBed } from '@angular/core/testing';
import { RegionService } from '../services/region.service';
import { RegisterComponent } from './register.component';

/**
 * Inscription, formulaire de la vitrine (29/12/2026) : le Canada, le Sénégal et la Côte d'Ivoire
 * étaient proposés comme pays sans leur indicatif, et l'exemple de numéro restait français
 * quel que soit l'indicatif choisi.
 */
describe('Inscription — indicatifs téléphoniques', () => {
  const registerCompany = jest.fn(() => ({ subscribe: jest.fn() }));

  const ecran = () => {
    TestBed.configureTestingModule({
      providers: [{ provide: RegionService, useValue: { isEurope: true } }]
    });
    return TestBed.runInInjectionContext(() => new RegisterComponent(
      {} as any, { registerCompany } as any, { detectChanges: () => {} } as any));
  };

  beforeEach(() => registerCompany.mockClear());

  it('chaque pays proposé a son indicatif', () => {
    const c = ecran();
    const indicatifs = c.dialCodes.map(d => d.flag);
    expect(c.countries.filter(p => !indicatifs.includes(p.code))).toEqual([]);
  });

  it.each([['CA', '+1'], ['SN', '+221'], ['CI', '+225']])('%s est proposé avec %s', (pays, indicatif) => {
    expect(ecran().dialCodes.find(d => d.flag === pays)?.code).toBe(indicatif);
  });

  it("l'exemple suit l'indicatif choisi, la France restant celui du départ", () => {
    const c = ecran();
    expect(c.phoneExample).toBe('6 12 34 56 78');
    c.dialCode = '+216';
    expect(c.phoneExample).toBe('20 123 456');
    c.dialCode = '+225';
    expect(c.phoneExample).toBe('07 12 34 56 78');
  });

  it('aucun indicatif en double, et un exemple sans indicatif pour chacun', () => {
    const { dialCodes } = ecran();
    expect(new Set(dialCodes.map(d => d.code)).size).toBe(dialCodes.length);
    dialCodes.forEach(d => expect(d.example).toMatch(/^\d[\d ]+\d$/));
  });

  it("le numéro envoyé reste l'indicatif suivi de la saisie, jamais l'exemple", () => {
    const c = ecran();
    Object.assign(c, {
      fullName: 'Awa Diop', email: 'awa@exemple.com', country: 'SN', dialCode: '+221',
      password: 'Motdepasse2026', passwordConfirm: 'Motdepasse2026', acceptTerms: true
    });

    c.onSubmitEu();
    expect(registerCompany).not.toHaveBeenCalled();

    c.phoneLocal = '77 123 45 67';
    c.onSubmitEu();
    expect(registerCompany).toHaveBeenCalledWith(
      expect.objectContaining({ phone: '+221 77 123 45 67', country: 'SN' }));
  });
});
