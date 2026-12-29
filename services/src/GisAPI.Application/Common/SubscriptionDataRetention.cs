using GisAPI.Application.Common.Interfaces;
using GisAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GisAPI.Application.Common;

/// <summary>
/// Quelles sociétés GPA sont arrivées au terme de la conservation de leurs données (J+30 après un
/// essai, J+90 après un abonnement ; règles n°6 et 14). La suppression est DÉFINITIVE : au moindre
/// doute, la société attend.
/// </summary>
public static class SubscriptionDataRetention
{
    public static async Task<List<int>> DueForPurgeAsync(IGisDbContext db, DateTime nowUtc, ILogger logger, CancellationToken ct)
    {
        var societes = await db.Societes.AsNoTracking().IgnoreQueryFilters()
            .Include(s => s.SubscriptionType)
            .Where(s => s.SubscriptionExpiresAt != null && s.SubscriptionType != null && s.SubscriptionType.Code == "plan-basique")
            .ToListAsync(ct);

        var due = new List<int>();
        foreach (var societe in societes)
        {
            if (!IsDue(societe, nowUtc)) continue;
            var blocker = await BlockerAsync(db, societe, ct);
            if (blocker == null) due.Add(societe.Id);
            else logger.LogInformation("Suppression des données de la société {CompanyId} en attente : {Reason}", societe.Id, blocker);
        }
        return due;
    }

    /// <summary>Terme atteint, d'après la fiche de la société seule.</summary>
    public static bool IsDue(Societe s, DateTime nowUtc)
    {
        if (!SubscriptionReminders.InScope(s) || SubscriptionReminders.IsPurged(s) || SubscriptionReminders.RestitutionInProgress(s))
            return false;
        var state = SubscriptionPolicy.Evaluate(s, nowUtc);
        // Bloquée par l'échéance seulement : une suspension décidée par Belive n'engage pas ce délai.
        return state is { IsBlocked: true, Reason: "expired", ExpiresAt: DateTime expires }
               && nowUtc >= SubscriptionReminders.DeletionAt(expires, SubscriptionPolicy.IsTrial(s));
    }

    /// <summary>Ce qui interdit encore la suppression, ou null.</summary>
    public static async Task<string?> BlockerAsync(IGisDbContext db, Societe societe, CancellationToken ct)
    {
        // Le client doit avoir reçu le dernier avis de CE cycle. À la mise en service, les sociétés
        // expirées depuis des mois ne sont donc jamais supprimées sans avoir été prévenues.
        var cycle = $":{SubscriptionPolicy.Evaluate(societe, DateTime.UtcNow).ExpiresAt:yyyyMMdd}:";
        var warned = await db.SubscriptionMessages.AsNoTracking().IgnoreQueryFilters()
            .AnyAsync(m => m.CompanyId == societe.Id && m.Status == SubscriptionMessage.StatusSent
                           && (m.Kind == SubscriptionReminders.TrialLastNotice || m.Kind == SubscriptionReminders.LastNotice)
                           && m.DedupKey.Contains(cycle), ct);
        if (!warned) return "dernier avis jamais parti";

        if (await db.SubscriptionOrders.AsNoTracking().IgnoreQueryFilters()
                .AnyAsync(o => o.CompanyId == societe.Id && o.Status == "pending", ct))
            return "commande en attente de règlement";
        if (await db.OnlinePayments.AsNoTracking().IgnoreQueryFilters()
                .AnyAsync(p => p.CompanyId == societe.Id
                               && (p.Status == OnlinePayment.StatusPending || p.Status == OnlinePayment.StatusAnomaly), ct))
            return "paiement en ligne à vérifier";
        return null;
    }
}
