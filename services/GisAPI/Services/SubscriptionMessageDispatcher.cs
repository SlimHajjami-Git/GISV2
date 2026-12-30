using GisAPI.Application.Common;
using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Admin.Companies.Commands.ResetCompanyData;
using GisAPI.Application.Features.Reports.Common;
using GisAPI.Domain.Common;
using GisAPI.Domain.Entities;
using GisAPI.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Services;

/// <summary>
/// Envoi des messages d'abonnement GPA (règles n°15, 16, 19 et 20) : toutes les 5 minutes, dépose les
/// relances dues (<see cref="SubscriptionReminders"/>), envoie ce qui attend, retente ce qui a échoué,
/// annule ce qui est devenu caduc. La base est la seule mémoire : un arrêt du serveur ne perd rien.
/// Puis, si elle est activée, la suppression des données arrivées au terme de leur conservation.
/// </summary>
public class SubscriptionMessageDispatcher : BackgroundService
{
    private static readonly TimeSpan Cycle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    /// <summary>Au-delà, une confirmation de paiement jamais partie n'est plus retentée (adresse morte).</summary>
    private static readonly TimeSpan PaymentMessageLifetime = TimeSpan.FromDays(7);

    private readonly IServiceProvider _services;
    private readonly SubscriptionLifecycleOptions _options;
    private readonly ILogger<SubscriptionMessageDispatcher> _logger;

    public SubscriptionMessageDispatcher(IServiceProvider services, SubscriptionLifecycleOptions options,
        ILogger<SubscriptionMessageDispatcher> logger)
    {
        _services = services;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<GisDbContext>();
                var sent = await DispatchAsync(db,
                    scope.ServiceProvider.GetRequiredService<INotificationService>(),
                    scope.ServiceProvider.GetRequiredService<IEmailService>(),
                    _options, () => DateTime.UtcNow, _logger, stoppingToken);
                if (sent > 0) _logger.LogInformation("Messages d'abonnement : {Count} envoyé(s)", sent);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Envoi des messages d'abonnement en échec");
            }

            if (_options.PurgeEnabled)
            {
                try { await PurgeAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Suppression des données arrivées à échéance en échec");
                }
            }

            try { await Task.Delay(Cycle, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Un passage complet ; renvoie le nombre d'e-mails partis.</summary>
    public static async Task<int> DispatchAsync(
        IGisDbContext db, INotificationService notifications, IEmailService email,
        SubscriptionLifecycleOptions options, Func<DateTime> clock, ILogger logger, CancellationToken ct)
    {
        var sent = 0;

        // Sociétés GPA, plus celles qui ont encore une relance ouverte (offre changée entre-temps).
        var companyIds = await db.Societes.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.SubscriptionExpiresAt != null && s.SubscriptionType != null && s.SubscriptionType.Code == "plan-basique")
            .Select(s => s.Id).ToListAsync(ct);
        var withOpen = await db.SubscriptionMessages.AsNoTracking().IgnoreQueryFilters()
            .Where(m => m.Status == SubscriptionMessage.StatusPending || m.Status == SubscriptionMessage.StatusFailed)
            .Select(m => m.CompanyId).Distinct().ToListAsync(ct);

        foreach (var companyId in companyIds.Union(withOpen))
        {
            try { sent += await DispatchCompanyAsync(db, notifications, email, options, clock, logger, companyId, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Une société en erreur ne prive pas les suivantes de leurs messages.
                logger.LogError(ex, "Messages d'abonnement en échec pour la société {CompanyId}", companyId);
                db.ChangeTracker.Clear();
            }
        }
        return sent;
    }

    private static async Task<int> DispatchCompanyAsync(
        IGisDbContext db, INotificationService notifications, IEmailService email,
        SubscriptionLifecycleOptions options, Func<DateTime> clock, ILogger logger, int companyId, CancellationToken ct)
    {
        // Relue juste avant l'envoi (règle n°16) : un règlement validé il y a une minute compte.
        var societe = await db.Societes.AsNoTracking().IgnoreQueryFilters()
            .Include(s => s.SubscriptionType).FirstOrDefaultAsync(s => s.Id == companyId, ct);
        if (societe == null) return 0;

        var now = clock();
        var due = SubscriptionReminders.Due(societe, now, options);
        // Le jour suffit à désigner le cycle : une échéance corrigée d'une heure ne relance pas tout.
        var cycle = due == null ? null : $"{due.ExpiresAtUtc:yyyyMMdd}";
        var duePrefix = due == null ? null : $"{due.Kind}:{cycle}:";

        await CancelObsoleteAsync(db, companyId, duePrefix, now, ct);

        if (due != null && SubscriptionReminders.InSendingWindow(now, SubscriptionReminders.ZoneOf(societe), options))
        {
            var known = await db.SubscriptionMessages.AsNoTracking().IgnoreQueryFilters()
                .Where(m => m.CompanyId == companyId && m.DedupKey.StartsWith(duePrefix!))
                .Select(m => m.DedupKey).ToListAsync(ct);
            foreach (var row in await SubscriptionMessageQueue.PrepareAsync(db, societe, due.Kind, cycle!, now, ct))
            {
                if (known.Contains(row.DedupKey)) continue;
                row.CycleExpiresAt = due.ExpiresAtUtc;
                db.SubscriptionMessages.Add(row);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    // Un autre pod l'a déposée en même temps (index unique) : c'est la même relance.
                    db.ChangeTracker.Clear();
                }
            }
        }

        var paymentsSince = now - PaymentMessageLifetime;
        var inWindow = SubscriptionReminders.InSendingWindow(now, SubscriptionReminders.ZoneOf(societe), options);
        var ready = await db.SubscriptionMessages.AsNoTracking().IgnoreQueryFilters()
            .Where(m => m.CompanyId == companyId && m.NextAttemptAt <= now
                        && (m.Status == SubscriptionMessage.StatusPending || m.Status == SubscriptionMessage.StatusFailed))
            .OrderBy(m => m.Id).ToListAsync(ct);

        var sent = 0;
        foreach (var message in ready)
        {
            var payment = IsPayment(message.Kind);
            // Un message de paiement répond à une action du client : sans attendre 9 h ni le mardi.
            if (payment ? message.CreatedAt.ToUniversalTime() < paymentsSince : !inWindow) continue;
            if (await SendAsync(db, notifications, email, options, clock, logger, societe, due, message, ct)) sent++;
        }
        return sent;
    }

    private static bool IsPayment(string kind) =>
        kind is SubscriptionReminders.PaymentConfirmed or SubscriptionReminders.PaymentRefused;

    /// <summary>Relances jamais parties et dépassées : réglé entre-temps, étape suivante atteinte, restitution demandée.</summary>
    private static Task CancelObsoleteAsync(IGisDbContext db, int companyId, string? duePrefix, DateTime now, CancellationToken ct) =>
        db.SubscriptionMessages.IgnoreQueryFilters()
            .Where(m => m.CompanyId == companyId
                        && (m.Status == SubscriptionMessage.StatusPending || m.Status == SubscriptionMessage.StatusFailed)
                        && m.Kind != SubscriptionReminders.PaymentConfirmed && m.Kind != SubscriptionReminders.PaymentRefused
                        && (duePrefix == null || !m.DedupKey.StartsWith(duePrefix)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, SubscriptionMessage.StatusCancelled)
                .SetProperty(m => m.UpdatedAt, now), ct);

    private static async Task<bool> SendAsync(
        IGisDbContext db, INotificationService notifications, IEmailService email,
        SubscriptionLifecycleOptions options, Func<DateTime> clock, ILogger logger,
        Societe societe, SubscriptionReminders.DueStep? due, SubscriptionMessage message, CancellationToken ct)
    {
        var now = clock();
        var status = StatusCode(societe, now);

        // Réservation : de deux pods, un seul envoie. Si celui-ci s'arrête en plein envoi, le message
        // reste « à envoyer » et repart après l'attente.
        var attempts = message.Attempts;
        var claimed = await db.SubscriptionMessages.IgnoreQueryFilters()
            .Where(m => m.Id == message.Id && m.Attempts == attempts
                        && (m.Status == SubscriptionMessage.StatusPending || m.Status == SubscriptionMessage.StatusFailed))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Attempts, attempts + 1)
                .SetProperty(m => m.NextAttemptAt, now.AddMinutes(options.RetryMinutes))
                .SetProperty(m => m.SubscriptionStatus, status)
                .SetProperty(m => m.UpdatedAt, now), ct);
        if (claimed == 0) return false;

        try
        {
            var firstName = await db.Users.AsNoTracking().IgnoreQueryFilters()
                .Where(u => u.Id == message.UserId).Select(u => u.FirstName).FirstOrDefaultAsync(ct);
            var (content, attachment) = await ComposeAsync(db, societe, due, message, firstName, now, ct);

            // La cloche et le mobile une seule fois, au premier essai : ils ne dépendent pas du relais.
            if (attempts == 0)
            {
                try
                {
                    await notifications.CreateAndSendAsync(
                        companyId: societe.Id, userId: message.UserId,
                        type: SubscriptionReminders.NotificationTypePrefix + message.Kind,
                        title: content.Subject, message: content.BellMessage,
                        priority: message.Kind is SubscriptionReminders.PaymentConfirmed ? "normal" : "high",
                        actionUrl: SubscriptionReminders.ActionUrl, ct: ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Notification d'abonnement non créée (message {Id})", message.Id);
                }
            }

            if (attachment != null)
                await email.SendEmailWithAttachmentAsync(message.RecipientEmail, firstName ?? "", content.Subject, content.Html,
                    attachment, $"recu-calypso-{message.SubscriptionOrderId}.pdf", "application/pdf", ct);
            else
                await email.SendEmailAsync(message.RecipientEmail, firstName ?? "", content.Subject, content.Html, ct, throwOnFailure: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = ex.GetBaseException().Message;
            if (error.Length > 500) error = error[..500];
            var failedAt = clock();
            await db.SubscriptionMessages.IgnoreQueryFilters().Where(m => m.Id == message.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, SubscriptionMessage.StatusFailed)
                    .SetProperty(m => m.LastError, error)
                    .SetProperty(m => m.UpdatedAt, failedAt), ct);
            logger.LogWarning(ex, "Message d'abonnement {Id} ({Kind}) non parti, essai {Attempt} : nouvel essai dans {Minutes} min",
                message.Id, message.Kind, attempts + 1, options.RetryMinutes);
            return false;
        }

        var sentAt = clock();
        // Jeton neutre : l'e-mail est parti, l'arrêt du serveur ne doit pas le faire repartir.
        await db.SubscriptionMessages.IgnoreQueryFilters().Where(m => m.Id == message.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, SubscriptionMessage.StatusSent)
                .SetProperty(m => m.SentAt, sentAt)
                .SetProperty(m => m.LastError, (string?)null)
                .SetProperty(m => m.UpdatedAt, sentAt), CancellationToken.None);
        return true;
    }

    private static async Task<(SubscriptionEmail Content, byte[]? Attachment)> ComposeAsync(
        IGisDbContext db, Societe societe, SubscriptionReminders.DueStep? due, SubscriptionMessage message,
        string? firstName, DateTime now, CancellationToken ct)
    {
        var zone = SubscriptionReminders.ZoneOf(societe);
        var currency = ReportCurrency.Resolve(societe.Settings?.Currency);

        if (message.Kind == SubscriptionReminders.PaymentRefused)
            return (SubscriptionEmailTemplates.PaymentRefused(firstName, AppUrls.PublicBaseUrl), null);

        if (message.Kind == SubscriptionReminders.PaymentConfirmed)
        {
            var order = await db.SubscriptionOrders.AsNoTracking().IgnoreQueryFilters()
                .FirstAsync(o => o.Id == message.SubscriptionOrderId, ct);
            // Payé par carte : la devise réellement débitée.
            var paidCurrency = await db.OnlinePayments.AsNoTracking().IgnoreQueryFilters()
                .Where(p => p.SubscriptionOrderId == order.Id && p.Status == OnlinePayment.StatusPaid)
                .Select(p => p.Currency).FirstOrDefaultAsync(ct);
            var vehicles = await db.Vehicles.AsNoTracking().IgnoreQueryFilters().CountAsync(v => v.CompanyId == societe.Id, ct);
            var context = new SubscriptionEmailTemplates.PaymentContext(
                firstName, zone, AppUrls.PublicBaseUrl, societe.Name, order.BillingCycle, Math.Max(1, vehicles),
                message.PeriodStartsAt?.ToUniversalTime(), message.CycleExpiresAt?.ToUniversalTime(),
                SubscriptionEmailTemplates.Money(order.Amount, paidCurrency ?? currency));
            return (SubscriptionEmailTemplates.PaymentConfirmed(context),
                SubscriptionReceiptPdf.Build(context, order.Id, (order.ProcessedAt ?? message.CreatedAt).ToUniversalTime()));
        }

        // Prix d'appel : le mois d'une formule annuelle, dans la devise du client.
        var plan = societe.SubscriptionType;
        var price = plan is { PricePerVehicle: true, YearlyPrice: > 0 }
            ? SubscriptionEmailTemplates.Money(Math.Round(plan.YearlyPrice / 12m, 2), currency)
            : null;
        return (SubscriptionEmailTemplates.Reminder(
            due ?? throw new InvalidOperationException("Relance sans étape due."),
            new SubscriptionEmailTemplates.ReminderContext(firstName, now, zone, AppUrls.PublicBaseUrl, price)), null);
    }

    /// <summary>État affiché dans l'historique : trial | active | grace | suspended.</summary>
    private static string StatusCode(Societe societe, DateTime now)
    {
        var state = SubscriptionPolicy.Evaluate(societe, now);
        return state.IsBlocked ? "suspended"
            : state.Reason == "grace" ? "grace"
            : SubscriptionPolicy.IsTrial(societe) ? "trial" : "active";
    }

    // ── Suppression des données au terme de leur conservation (règles n°6 et 14) ──

    private async Task PurgeAsync(CancellationToken ct)
    {
        List<int> ids;
        using (var scope = _services.CreateScope())
            ids = await SubscriptionDataRetention.DueForPurgeAsync(
                scope.ServiceProvider.GetRequiredService<GisDbContext>(), DateTime.UtcNow, _logger, ct);

        foreach (var id in ids)
        {
            using var scope = _services.CreateScope();
            var uploads = Path.Combine(
                scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "uploads");
            try
            {
                var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
                await mediator.Send(new ResetCompanyDataCommand(id, "", uploads, EndOfRetention: true), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Suppression des données de la société {CompanyId} en échec : rien n'a été supprimé", id);
            }
        }
    }
}
