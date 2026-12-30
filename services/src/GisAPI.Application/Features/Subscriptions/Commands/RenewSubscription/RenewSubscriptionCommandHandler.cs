using GisAPI.Application.Common;
using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Auth.Commands.Login;
using GisAPI.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Features.Subscriptions.Commands.RenewSubscription;

public class RenewSubscriptionCommandHandler : IRequestHandler<RenewSubscriptionCommand, SubscriptionRenewalDto>
{
    private readonly IGisDbContext _context;

    public RenewSubscriptionCommandHandler(IGisDbContext context)
    {
        _context = context;
    }

    public async Task<SubscriptionRenewalDto> Handle(RenewSubscriptionCommand request, CancellationToken ct)
    {
        var societe = await _context.Societes
            .Include(s => s.SubscriptionType)
            .FirstOrDefaultAsync(s => s.Id == request.SocieteId, ct)
            ?? throw new NotFoundException("Societe", request.SocieteId);

        if (request.Manual && SubscriptionReminders.ManualChangeRefusal(societe) is string refusal)
            throw new DomainException(refusal);

        // Lu AVANT tout changement d'offre et de règlement : après, la société n'est plus en essai.
        var firstSubscription = SubscriptionPolicy.IsTrial(societe);

        // Update subscription type if requested
        if (request.NewSubscriptionTypeId.HasValue)
        {
            var newType = await _context.SubscriptionTypes
                .FirstOrDefaultAsync(st => st.Id == request.NewSubscriptionTypeId, ct)
                ?? throw new NotFoundException("SubscriptionType", request.NewSubscriptionTypeId);
            
            societe.SubscriptionTypeId = newType.Id;
            societe.SubscriptionType = newType;
        }

        // Calculate new expiration date and amount
        var subscriptionType = societe.SubscriptionType;
        decimal amount = 0;
        int daysToAdd = 365;

        if (subscriptionType != null)
        {
            switch (request.BillingCycle.ToLower())
            {
                case "monthly":
                    amount = subscriptionType.MonthlyPrice;
                    daysToAdd = subscriptionType.MonthlyDurationDays > 0 ? subscriptionType.MonthlyDurationDays : 30;
                    break;
                case "quarterly":
                    amount = subscriptionType.QuarterlyPrice;
                    daysToAdd = subscriptionType.QuarterlyDurationDays > 0 ? subscriptionType.QuarterlyDurationDays : 90;
                    break;
                // AVANT le default, impérativement : sans ce cas, une commande
                // semestrielle payée 6 mois tombait dans « yearly » et
                // prolongeait l'abonnement d'un AN au tarif de l'année.
                case "semiannual":
                    amount = subscriptionType.SemiannualPrice;
                    daysToAdd = subscriptionType.SemiannualDurationDays > 0 ? subscriptionType.SemiannualDurationDays : 180;
                    break;
                case "yearly":
                default:
                    amount = subscriptionType.YearlyPrice;
                    daysToAdd = subscriptionType.YearlyDurationDays > 0 ? subscriptionType.YearlyDurationDays : 365;
                    break;
            }

            // Plan tarifé PAR VÉHICULE (offre GPA) : le prix du cycle s'entend
            // par véhicule — on facture le parc réel, au moins 1.
            // IgnoreQueryFilters : ce chemin est emprunté par le sys_admin
            // (mark-paid, confirmation de commande) dont le filtre de tenant ne
            // pointe pas sur la société renouvelée ; le CompanyId est explicite.
            if (subscriptionType.PricePerVehicle)
            {
                var vehicleCount = await _context.Vehicles
                    .IgnoreQueryFilters()
                    .CountAsync(v => v.CompanyId == societe.Id, ct);
                amount *= Math.Max(1, vehicleCount);
            }
        }

        // Départ (règle n°18) : renouvellement avant l'échéance → à la suite, aucun jour payé perdu ;
        // pendant la grâce ou après suspension → aujourd'hui ; premier abonnement → aujourd'hui aussi,
        // l'essai gratuit s'arrête au règlement.
        var startDate = !firstSubscription && societe.SubscriptionExpiresAt > DateTime.UtcNow
            ? societe.SubscriptionExpiresAt.Value
            : DateTime.UtcNow;

        // Offre GPA : 6 mois ou 1 an de date à date (180 jours en feraient perdre deux à cinq).
        societe.SubscriptionExpiresAt = LoginCommandHandler.IsSelfServiceSubscription(societe)
            ? request.BillingCycle.ToLowerInvariant() switch
            {
                "semiannual" => startDate.AddMonths(6),
                "yearly" => startDate.AddYears(1),
                _ => startDate.AddDays(daysToAdd)
            }
            : startDate.AddDays(daysToAdd);
        if (firstSubscription) societe.SubscriptionStartedAt = startDate;
        societe.BillingCycle = request.BillingCycle;
        societe.SubscriptionStatus = "active";
        societe.IsActive = true;
        societe.LastPaymentAt = DateTime.UtcNow;
        societe.NextPaymentAmount = amount;
        societe.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(ct);

        return new SubscriptionRenewalDto(
            societe.Id,
            societe.Name,
            societe.SubscriptionExpiresAt.Value,
            societe.BillingCycle,
            amount,
            "renewed",
            startDate
        );
    }
}



