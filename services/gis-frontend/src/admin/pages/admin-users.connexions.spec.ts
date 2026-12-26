import { decrireAppareil, detailConnexion, libelleConnexion } from './admin-users.helpers';

describe('Users (console admin) : historique des connexions', () => {
  describe('decrireAppareil', () => {
    it.each([
      ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36', 'Chrome · Windows'],
      ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0', 'Edge · Windows'],
      ['Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36', 'Chrome · Android 10'],
      ['Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1', 'Safari · iPhone'],
      ['Mozilla/5.0 (Macintosh; Intel Mac OS X 14.6; rv:133.0) Gecko/20100101 Firefox/133.0', 'Firefox · macOS'],
    ])('navigateur : %s', (ua, attendu) => {
      expect(decrireAppareil(ua)).toBe(attendu);
    });

    it('reconnaît l’application mobile (client HTTP natif et WebView)', () => {
      expect(decrireAppareil('Dalvik/2.1.0 (Linux; U; Android 15; SM-G998B Build/AP3A.240905.015.A2)'))
        .toBe('Application mobile · Android 15');
      expect(decrireAppareil('Mozilla/5.0 (Linux; Android 13; SM-A536B; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/131.0.0.0 Mobile Safari/537.36'))
        .toBe('Application mobile · Android 13');
    });

    it('ne plante sur rien et abrège l’inconnu', () => {
      expect(decrireAppareil(null)).toBe('Inconnu');
      expect(decrireAppareil('   ')).toBe('Inconnu');
      expect(decrireAppareil('curl/8.5.0')).toBe('curl/8.5.0');
      expect(decrireAppareil('x'.repeat(60))).toBe(`${'x'.repeat(40)}…`);
    });
  });

  it('libellés en français, action inconnue laissée telle quelle', () => {
    expect(libelleConnexion('login')).toBe('Connexion');
    expect(libelleConnexion('session')).toBe('Reprise de session');
    expect(libelleConnexion('logout')).toBe('Déconnexion');
    expect(libelleConnexion('login_failed')).toBe('Connexion refusée');
    expect(libelleConnexion('impersonate')).toBe('Accès administrateur (POV)');
    expect(libelleConnexion('autre')).toBe('autre');
  });

  it('détail : motif du refus, auteur du POV, rien pour une connexion ordinaire', () => {
    expect(detailConnexion('login_failed', 'Échec de connexion : mot de passe incorrect')).toBe('mot de passe incorrect');
    expect(detailConnexion('impersonate', 'Karim a pris le POV de x@y.tn (société Z)')).toBe('Karim a pris le POV de x@y.tn (société Z)');
    expect(detailConnexion('login', 'Connexion utilisateur')).toBe('');
    expect(detailConnexion('login_failed', null)).toBe('');
  });
});
