using GisAPI.Domain.Common;

namespace GisAPI.Domain.Entities;

/// <summary>
/// Un message d'abonnement à un administrateur de société (migration 072) : relance planifiée,
/// confirmation ou refus de paiement. Sert à la fois de file d'envoi (nouvel essai après un échec),
/// de garde contre les doublons (<see cref="DedupKey"/>) et d'historique pour l'équipe.
/// </summary>
public class SubscriptionMessage : TenantEntity
{
    public const string StatusPending = "pending";
    public const string StatusSent = "sent";
    public const string StatusFailed = "failed";
    public const string StatusCancelled = "cancelled";

    public string CompanyName { get; set; } = string.Empty;
    public int UserId { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;

    /// <summary>Étape du calendrier (SubscriptionReminders) ou message de paiement.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Unique : étape + échéance + destinataire, ou commande / tentative + destinataire.</summary>
    public string DedupKey { get; set; } = string.Empty;

    /// <summary>Échéance du cycle concerné ; pour un paiement confirmé, la nouvelle échéance.</summary>
    public DateTime? CycleExpiresAt { get; set; }
    public DateTime? PeriodStartsAt { get; set; }
    public int? SubscriptionOrderId { get; set; }

    /// <summary>État de l'abonnement au dernier essai (historique de la règle n°15).</summary>
    public string? SubscriptionStatus { get; set; }

    public string Status { get; set; } = StatusPending;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; } = DateTime.UtcNow;
    public string? LastError { get; set; }
    public DateTime? SentAt { get; set; }
}
