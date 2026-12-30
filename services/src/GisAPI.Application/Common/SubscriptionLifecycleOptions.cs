namespace GisAPI.Application.Common;

/// <summary>
/// Réglages communs du cycle d'abonnement GPA (règle n°16), section <c>SubscriptionLifecycle</c>
/// (variables <c>SubscriptionLifecycle__*</c>). Les délais du document (J-1, J+30…) sont des règles
/// validées, pas des réglages : ils sont dans <see cref="SubscriptionReminders"/>.
/// </summary>
public class SubscriptionLifecycleOptions
{
    /// <summary>Heure d'envoi des relances, dans le fuseau du client, du lundi au vendredi.</summary>
    public int SendHour { get; set; } = 9;

    /// <summary>
    /// Dernière heure (exclue) d'un envoi : une relance retardée par une panne ou un échec part
    /// dans la journée, jamais la nuit.
    /// </summary>
    public int LastSendHour { get; set; } = 18;

    /// <summary>Attente avant un nouvel essai après un échec d'envoi.</summary>
    public int RetryMinutes { get; set; } = 30;

    /// <summary>
    /// Suppression AUTOMATIQUE et DÉFINITIVE des données métier à J+30 / J+90. Fermée par défaut :
    /// le document demande de préciser d'abord le cycle de purge des sauvegardes et la procédure de
    /// restitution. Fermée, tout le reste du cycle fonctionne et rien n'est supprimé.
    /// </summary>
    public bool PurgeEnabled { get; set; }
}
