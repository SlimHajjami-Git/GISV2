using GisAPI.Application.Common.Interfaces;

namespace GisAPI.Application.Features.Subscriptions.Commands.RenewSubscription;

/// <param name="Manual">Décidé par un opérateur, sans commande réglée : refusé dans le cycle automatique GPA (règle n°17).</param>
public record RenewSubscriptionCommand(
    int SocieteId,
    string BillingCycle,
    int? NewSubscriptionTypeId = null,
    bool Manual = false
) : ICommand<SubscriptionRenewalDto>;

public record SubscriptionRenewalDto(
    int SocieteId,
    string SocieteName,
    DateTime NewExpirationDate,
    string BillingCycle,
    decimal Amount,
    string Status,
    DateTime StartDate
);



