/**
 * Écran Users de la console admin : la liste est triée par « Dernière connexion », de la
 * plus récente à la plus ancienne (demande de Karim, 05/11/2026). Les comptes qui ne se
 * sont jamais connectés (« Jamais ») viennent en dernier ; à égalité, ordre alphabétique.
 */
export function trierParDerniereConnexion<T extends { name?: string; lastLoginAt?: Date | string | null }>(users: T[]): T[] {
  const instant = (u: T): number => {
    const t = u.lastLoginAt ? new Date(u.lastLoginAt).getTime() : NaN;
    return Number.isNaN(t) ? -Infinity : t;
  };
  return [...users].sort((a, b) => {
    const ecart = instant(b) - instant(a);
    if (ecart > 0) return 1;
    if (ecart < 0) return -1;
    return (a.name || '').localeCompare(b.name || '', 'fr', { sensitivity: 'base' });
  });
}

/** Événements de l'historique des connexions (audit_logs, voir GetAdminUserLoginsQueryHandler). */
export type ActionConnexion = 'login' | 'session' | 'logout' | 'login_failed' | 'impersonate';

const LIBELLES_CONNEXION: Record<ActionConnexion, string> = {
  login: 'Connexion',
  session: 'Reprise de session',
  logout: 'Déconnexion',
  login_failed: 'Connexion refusée',
  impersonate: 'Accès administrateur (POV)',
};

export function libelleConnexion(action: string): string {
  return LIBELLES_CONNEXION[action as ActionConnexion] ?? action;
}

/**
 * Détail utile d'un événement : le motif d'un refus (« mot de passe incorrect »…) ou
 * l'administrateur qui a pris le POV. Rien pour une connexion ordinaire, dont la
 * description (« Connexion utilisateur ») répète le libellé.
 */
export function detailConnexion(action: string, description?: string | null): string {
  if (!description) return '';
  if (action === 'login_failed') return description.replace(/^Échec de connexion\s*:\s*/i, '');
  if (action === 'impersonate') return description;
  return '';
}

/**
 * « Mozilla/5.0 (Windows NT 10.0…) … Chrome/158… » → « Chrome · Windows ».
 * L'application mobile Calypso appelle l'API par le client HTTP natif d'Android
 * (« Dalvik/2.1.0 (Linux; U; Android 15; …) ») ou depuis sa WebView (« ; wv) ») :
 * on l'affiche comme telle, avec la version d'Android.
 */
export function decrireAppareil(userAgent?: string | null): string {
  const ua = (userAgent || '').trim();
  if (!ua) return 'Inconnu';

  const android = /Android\s+([\d.]+)/i.exec(ua);
  const systemeAndroid = android ? `Android ${android[1].split('.')[0]}` : 'Android';
  if (/^Dalvik\//i.test(ua) || /;\s*wv\)/i.test(ua)) return `Application mobile · ${systemeAndroid}`;
  if (!/^Mozilla\//i.test(ua) && /CFNetwork|Darwin/i.test(ua)) return 'Application mobile · iOS';

  let navigateur = '';
  if (/Edg(e|A|iOS)?\//.test(ua)) navigateur = 'Edge';
  else if (/OPR\/|Opera/.test(ua)) navigateur = 'Opera';
  else if (/SamsungBrowser\//.test(ua)) navigateur = 'Samsung Internet';
  else if (/Firefox\/|FxiOS\//.test(ua)) navigateur = 'Firefox';
  else if (/Chrome\/|CriOS\//.test(ua)) navigateur = 'Chrome';
  else if (/Safari\//.test(ua)) navigateur = 'Safari';

  let systeme = '';
  if (/Windows NT/.test(ua)) systeme = 'Windows';
  else if (android) systeme = systemeAndroid;
  else if (/iPhone/.test(ua)) systeme = 'iPhone';
  else if (/iPad/.test(ua)) systeme = 'iPad';
  else if (/Mac OS X|Macintosh/.test(ua)) systeme = 'macOS';
  else if (/CrOS/.test(ua)) systeme = 'ChromeOS';
  else if (/Linux/.test(ua)) systeme = 'Linux';

  if (navigateur || systeme) return [navigateur, systeme].filter(Boolean).join(' · ');
  return ua.length > 40 ? `${ua.slice(0, 40)}…` : ua;
}
