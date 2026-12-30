using GisAPI.Application.Common.Interfaces;
using GisAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Common;

/// <summary>
/// Dépôt des messages d'abonnement dans la file (table subscription_messages). L'envoi est fait à
/// part, par SubscriptionMessageDispatcher : un relais de messagerie en panne ne fait ni échouer un
/// paiement, ni perdre un message.
/// </summary>
public static class SubscriptionMessageQueue
{
    /// <summary>Une ligne par administrateur actif de la société : eux seuls reçoivent ces messages (règle n°15).</summary>
    /// <param name="reference">Ce qui rend le message unique : l'échéance du cycle, la commande, la tentative.</param>
    public static async Task<List<SubscriptionMessage>> PrepareAsync(
        IGisDbContext db, Societe societe, string kind, string reference, DateTime nowUtc, CancellationToken ct)
    {
        // IgnoreQueryFilters : appelé par le service de fond et par la plateforme, hors du tenant.
        var admins = await db.Users.AsNoTracking().IgnoreQueryFilters()
            .Where(u => u.CompanyId == societe.Id && u.Status == "active" && u.Role != null && u.Role.IsCompanyAdmin
                        && u.Email != null && u.Email != "")
            .Select(u => new { u.Id, u.Email })
            .ToListAsync(ct);

        return admins.Select(a => new SubscriptionMessage
        {
            CompanyId = societe.Id,
            CompanyName = societe.Name,
            UserId = a.Id,
            RecipientEmail = a.Email,
            Kind = kind,
            DedupKey = $"{kind}:{reference}:{a.Id}",
            NextAttemptAt = nowUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        }).ToList();
    }

    /// <summary>
    /// Règlement validé (règle n°19). À appeler DANS la transaction qui valide la commande : elle
    /// n'aboutit qu'une fois, la confirmation aussi, même si la banque notifie deux fois.
    /// </summary>
    public static async Task QueuePaymentConfirmedAsync(
        IGisDbContext db, Societe societe, int orderId, DateTime startsAt, DateTime expiresAt, DateTime nowUtc, CancellationToken ct)
    {
        var rows = await PrepareAsync(db, societe, SubscriptionReminders.PaymentConfirmed, $"commande-{orderId}", nowUtc, ct);
        foreach (var row in rows)
        {
            row.SubscriptionOrderId = orderId;
            row.PeriodStartsAt = startsAt;
            row.CycleExpiresAt = expiresAt;
        }
        db.SubscriptionMessages.AddRange(rows);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Règlement refusé par la banque (règle n°20).</summary>
    public static async Task QueuePaymentRefusedAsync(
        IGisDbContext db, Societe societe, OnlinePayment payment, DateTime nowUtc, CancellationToken ct)
    {
        var rows = await PrepareAsync(db, societe, SubscriptionReminders.PaymentRefused, $"tentative-{payment.Id}", nowUtc, ct);
        foreach (var row in rows) row.SubscriptionOrderId = payment.SubscriptionOrderId;
        db.SubscriptionMessages.AddRange(rows);
        await db.SaveChangesAsync(ct);
    }
}
