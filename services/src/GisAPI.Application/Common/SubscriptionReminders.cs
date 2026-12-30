using GisAPI.Application.Features.Auth.Commands.Login;
using GisAPI.Domain.Entities;

namespace GisAPI.Application.Common;

/// <summary>
/// Calendrier des relances d'abonnement de l'offre GPA (« Calypso GPA — Règles de gestion des
/// abonnements », version validée du 29/12/2026, règles 1 à 14 et 16). Règle pure : quelle étape
/// est due maintenant pour cette société, et quand ses données doivent être supprimées.
///
/// <para>Seulement les sociétés en LIBRE-SERVICE : les clients GPS sont facturés par Belive. Une
/// société dont la suspension automatique est désactivée (compte de démonstration) n'est ni
/// relancée, ni supprimée.</para>
///
/// <para>Les délais courent depuis l'échéance RÉELLE, en jours calendaires, à la date du client. Un
/// envoi qui tombe le week-end passe au mardi : le précédent pour un rappel ou un dernier avis (il
/// doit arriver avant l'événement), le suivant pour un avis ou une relance.</para>
///
/// <para>Une seule étape est due à la fois : la plus récente. Une étape manquée (panne) part donc
/// encore tant que la suivante n'est pas atteinte ; ensuite elle est caduque et ne part jamais.</para>
/// </summary>
public static class SubscriptionReminders
{
    /// <summary>Type de la notification dans la cloche : préfixe + étape.</summary>
    public const string NotificationTypePrefix = "subscription_reminder_";
    public const string ActionUrl = "/subscription";

    public const int TrialRetentionDays = 30;
    public const int PaidRetentionDays = 90;

    public const string TrialEndsSoon = "essai_j-1";
    public const string TrialEnded = "essai_j";
    public const string TrialFollowUp1 = "essai_j+7";
    public const string TrialFollowUp2 = "essai_j+21";
    public const string TrialLastNotice = "essai_j+27";

    public const string RenewalIn7Days = "abonnement_j-7";
    public const string RenewalTomorrow = "abonnement_j-1";
    public const string Expired = "abonnement_j";
    public const string Suspended = "abonnement_j+7";
    public const string FollowUp1 = "abonnement_j+15";
    public const string FollowUp2 = "abonnement_j+30";
    public const string FollowUp3 = "abonnement_j+60";
    public const string LastNotice = "abonnement_j+83";

    public const string PaymentConfirmed = "paiement_confirme";
    public const string PaymentRefused = "paiement_refuse";

    /// <param name="PrecedingTuesday">Week-end : mardi précédent (vrai) ou suivant (faux).</param>
    /// <param name="WaitsForEvent">
    /// L'étape ANNONCE un changement d'état (fin, suspension) : jamais envoyée avant qu'il ait eu
    /// lieu. Un essai commencé à 15 h finit à 15 h, l'avis de 9 h serait faux.
    /// </param>
    private sealed record Step(string Kind, int OffsetDays, bool PrecedingTuesday, bool WaitsForEvent = false);

    private static readonly Step[] TrialSteps =
    {
        new(TrialEndsSoon, -1, true),
        new(TrialEnded, 0, false, WaitsForEvent: true),
        new(TrialFollowUp1, 7, false),
        new(TrialFollowUp2, 21, false),
        new(TrialLastNotice, 27, true),
    };

    private static readonly Step[] PaidSteps =
    {
        new(RenewalIn7Days, -7, true),
        new(RenewalTomorrow, -1, true),
        new(Expired, 0, false, WaitsForEvent: true),
        new(Suspended, SubscriptionPolicy.GraceDays, false, WaitsForEvent: true),
        new(FollowUp1, 15, false),
        new(FollowUp2, 30, false),
        new(FollowUp3, 60, false),
        new(LastNotice, 83, true),
    };

    public static bool IsLastNotice(string kind) => kind is TrialLastNotice or LastNotice;

    /// <summary>L'étape due et l'échéance (UTC) à laquelle elle se rapporte.</summary>
    public record DueStep(string Kind, DateTime ExpiresAtUtc, bool Trial, DateTime DeletionAtUtc, int? GraceDaysLeft);

    public static TimeZoneInfo ZoneOf(Societe s) => QuietHoursPolicy.ResolveTimeZone(s.Settings?.Timezone);

    /// <summary>Le cycle automatique s'applique-t-il à cette société (règle n°17) ?</summary>
    public static bool InScope(Societe s) =>
        LoginCommandHandler.IsSelfServiceSubscription(s) && s.AutoSuspendEnabled;

    /// <summary>
    /// Règle n°17 : dans le cycle automatique GPA, aucune échéance ni aucun règlement n'est posé à la main.
    /// Motif du refus, ou null si la modification est permise (client GPS, démonstration, échéance jamais fixée).
    /// </summary>
    public static string? ManualChangeRefusal(Societe s) =>
        InScope(s) && s.SubscriptionExpiresAt != null
            ? "Abonnement GPA géré automatiquement : l'échéance ne se modifie pas à la main. Pour un virement reçu, confirmez la commande du client dans Abonnements, « Commandes clients »."
            : null;

    /// <summary>Restitution des données demandée et pas encore traitée : la suppression attend.</summary>
    public static bool RestitutionInProgress(Societe s) =>
        s.DataRestitutionRequestedAt != null && s.DataRestitutionClosedAt == null;

    /// <summary>Date de suppression des données métier : J+30 après un essai, J+90 après un abonnement payé.</summary>
    public static DateTime DeletionAt(DateTime expiresAtUtc, bool trial) =>
        expiresAtUtc.AddDays(trial ? TrialRetentionDays : PaidRetentionDays);

    /// <summary>Données déjà supprimées pour le cycle en cours (un renouvellement ouvre un nouveau cycle).</summary>
    public static bool IsPurged(Societe s) =>
        s.DataPurgedAt != null && s.SubscriptionExpiresAt != null && s.DataPurgedAt >= s.SubscriptionExpiresAt;

    /// <summary>Envoi permis maintenant : du lundi au vendredi, aux heures de bureau du client.</summary>
    public static bool InSendingWindow(DateTime nowUtc, TimeZoneInfo zone, SubscriptionLifecycleOptions options)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
               && local.Hour >= options.SendHour && local.Hour < options.LastSendHour;
    }

    /// <summary>L'étape due à cet instant, ou null. Ne regarde PAS <see cref="InSendingWindow"/>.</summary>
    public static DueStep? Due(Societe s, DateTime nowUtc, SubscriptionLifecycleOptions options, TimeZoneInfo? readZone = null)
    {
        if (!InScope(s) || IsPurged(s)) return null;

        var state = SubscriptionPolicy.Evaluate(s, nowUtc, readZone ?? TimeZoneInfo.Local);
        // Suspension ou résiliation par Belive : rien à rappeler au client.
        if (state.Reason is "suspended" or "cancelled" || state.ExpiresAt is not DateTime expires) return null;

        var trial = SubscriptionPolicy.IsTrial(s);
        var deletion = DeletionAt(expires, trial);
        if (nowUtc >= deletion) return null;

        var zone = ZoneOf(s);
        // La plus récente ; à égalité (dernier avis avancé au mardi où tombe aussi une relance
        // reportée), la dernière du calendrier : le client ne reçoit pas deux e-mails à la fois.
        var step = (trial ? TrialSteps : PaidSteps)
            .Where(x => ScheduledAt(x, expires, zone, options) <= nowUtc)
            .OrderBy(x => ScheduledAt(x, expires, zone, options)).ThenBy(x => x.OffsetDays)
            .LastOrDefault();
        if (step == null) return null;

        // L'état réel doit correspondre à ce que dit le message : jamais « se termine demain »
        // quand c'est fini, ni « suspendu » quand l'accès est ouvert.
        var coherent = step.OffsetDays < 0 ? state.Reason == "expiring"
            : step.Kind == Expired ? state.Reason == "grace"
            : state.IsBlocked;
        if (!coherent) return null;

        // Restitution en cours : la suppression est reportée, les messages qui l'annoncent seraient faux.
        if (step.OffsetDays > 0 && RestitutionInProgress(s)) return null;

        return new DueStep(step.Kind, expires, trial, deletion, state.GraceDaysLeft);
    }

    /// <summary>Instant d'envoi prévu (UTC) : l'heure d'envoi du client, décalée au mardi le week-end.</summary>
    private static DateTime ScheduledAt(Step step, DateTime expiresUtc, TimeZoneInfo zone, SubscriptionLifecycleOptions options)
    {
        var day = TimeZoneInfo.ConvertTimeFromUtc(expiresUtc, zone).Date.AddDays(step.OffsetDays);
        day = day.DayOfWeek switch
        {
            DayOfWeek.Saturday => day.AddDays(step.PrecedingTuesday ? -4 : 3),
            DayOfWeek.Sunday => day.AddDays(step.PrecedingTuesday ? -5 : 2),
            _ => day
        };
        var at = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.AddHours(options.SendHour), DateTimeKind.Unspecified), zone);
        var eventAt = expiresUtc.AddDays(step.OffsetDays);
        return step.WaitsForEvent && eventAt > at ? eventAt : at;
    }
}
