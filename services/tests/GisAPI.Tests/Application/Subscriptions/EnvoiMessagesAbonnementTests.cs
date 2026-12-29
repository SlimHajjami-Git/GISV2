using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Admin.Companies.Commands.SetDataRestitution;
using GisAPI.Application.Features.Admin.Subscriptions.Queries.GetSubscriptionMessages;
using GisAPI.Application.Features.Subscriptions.Commands.RenewSubscription;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Services;
using GisAPI.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using R = GisAPI.Application.Common.SubscriptionReminders;

namespace GisAPI.Tests.Application.Subscriptions;

/// <summary>
/// Envoi réel des messages : une fois par destinataire et par cycle, nouvel essai après un échec,
/// rien de périmé, historique complet (règles n°15, 16, 17).
/// </summary>
public class EnvoiMessagesAbonnementTests
{
    private const int CompanyId = 30;
    // Mercredi 6 janvier 2027, 15 h à Tunis.
    private static readonly DateTime Echeance = new(2027, 1, 6, 14, 0, 0, DateTimeKind.Utc);
    private static readonly SubscriptionLifecycleOptions Options = new();

    private readonly Mock<INotificationService> _cloche = new();
    private readonly FauxCourrier _courrier = new();

    private sealed class FauxCourrier : IEmailService
    {
        public List<(string To, string Subject, byte[]? Piece)> Partis { get; } = new();
        public bool EnPanne { get; set; }

        public Task SendEmailAsync(string toEmail, string toName, string subject, string htmlBody, CancellationToken ct = default, bool throwOnFailure = false)
        {
            throwOnFailure.Should().BeTrue("sans cela un échec serait noté « envoyé »");
            if (EnPanne) throw new InvalidOperationException("relais injoignable");
            Partis.Add((toEmail, subject, null));
            return Task.CompletedTask;
        }
        public Task SendEmailWithAttachmentAsync(string toEmail, string toName, string subject, string htmlBody, byte[] attachmentBytes, string attachmentFileName, string attachmentMediaType, CancellationToken ct = default, string? ccEmail = null)
        {
            if (EnPanne) throw new InvalidOperationException("relais injoignable");
            Partis.Add((toEmail, subject, attachmentBytes));
            return Task.CompletedTask;
        }
        public Task SendNotificationEmailAsync(string a, string b, string c, string d, string e, string? f = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendNotificationEmailAsync(string a, string b, string c, string d, string e, string? f, bool g, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static TestGisDbContext Base(bool essai = false, string code = "plan-basique")
    {
        var ctx = TestDbContextFactory.Create();
        ctx.SubscriptionTypes.Add(new SubscriptionType { Id = 3, Name = "GPA", Code = code, IsActive = true, PricePerVehicle = true, YearlyPrice = 36m });
        var s = TestDataBuilder.CreateSociete(CompanyId, 3);
        s.SubscriptionExpiresAt = Echeance;
        s.SubscriptionStartedAt = Echeance.AddDays(essai ? -7 : -365);
        s.LastPaymentAt = essai ? null : Echeance.AddDays(-365);
        s.Settings = new SocieteSettings { Timezone = "Africa/Tunis", Currency = "EUR" };
        ctx.Societes.Add(s);
        ctx.Roles.Add(new Role { Id = 7, Name = "Administrateur", SocieteId = CompanyId, IsCompanyAdmin = true });
        ctx.Roles.Add(new Role { Id = 8, Name = "Employé", SocieteId = CompanyId, IsCompanyAdmin = false });
        var admin = TestDataBuilder.CreateUser(id: 71, companyId: CompanyId, email: "admin@client.tn"); admin.RoleId = 7;
        var employe = TestDataBuilder.CreateUser(id: 72, companyId: CompanyId, email: "employe@client.tn"); employe.RoleId = 8;
        ctx.Users.AddRange(admin, employe);
        ctx.SaveChanges();
        ctx.ChangeTracker.Clear();
        return ctx;
    }

    private Task<int> Passer(TestGisDbContext ctx, DateTime now) =>
        SubscriptionMessageDispatcher.DispatchAsync(ctx, _cloche.Object, _courrier, Options, () => now, NullLogger.Instance, CancellationToken.None);

    private void ClocheAppelee(Times fois) => _cloche.Verify(n => n.CreateAndSendAsync(CompanyId, 71, It.IsAny<string>(),
        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(),
        "/subscription", It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), fois);

    [Fact]
    public async Task L_administrateur_seul_recoit_l_avis_une_seule_fois_et_l_historique_le_dit()
    {
        using var ctx = Base();
        var t = Echeance.AddMinutes(5);
        (await Passer(ctx, t)).Should().Be(1);
        (await Passer(ctx, t.AddMinutes(5))).Should().Be(0);
        (await Passer(ctx, t.AddDays(1))).Should().Be(0);

        _courrier.Partis.Should().ContainSingle(m => m.To == "admin@client.tn" && m.Subject == "Calypso – Votre abonnement est arrivé à échéance");
        ClocheAppelee(Times.Once());
        ctx.SubscriptionMessages.AsNoTracking().Single().Should().Match<SubscriptionMessage>(m =>
            m.Status == "sent" && m.Kind == R.Expired && m.Attempts == 1 && m.SentAt != null
            && m.CompanyName == "Test Company" && m.SubscriptionStatus == "grace");
    }

    [Fact]
    public async Task Relais_en_panne_l_echec_est_note_puis_l_envoi_est_retente_sans_doubler_la_cloche()
    {
        using var ctx = Base();
        var t = Echeance.AddMinutes(5);
        _courrier.EnPanne = true;
        (await Passer(ctx, t)).Should().Be(0);
        ctx.SubscriptionMessages.AsNoTracking().Single().Should().Match<SubscriptionMessage>(m => m.Status == "failed" && m.LastError == "relais injoignable");

        _courrier.EnPanne = false;
        (await Passer(ctx, t.AddMinutes(5))).Should().Be(0, "l'attente de 30 minutes n'est pas écoulée");
        (await Passer(ctx, t.AddMinutes(31))).Should().Be(1);
        ctx.SubscriptionMessages.AsNoTracking().Single().Should().Match<SubscriptionMessage>(m => m.Status == "sent" && m.Attempts == 2 && m.LastError == null);
        ClocheAppelee(Times.Once());
    }

    [Fact]
    public async Task Regle_pendant_la_panne_la_relance_est_annulee()
    {
        using var ctx = Base();
        _courrier.EnPanne = true;
        await Passer(ctx, Echeance.AddMinutes(5));
        await ctx.Societes.ExecuteUpdateAsync(s => s.SetProperty(x => x.SubscriptionExpiresAt, Echeance.AddYears(1)));

        _courrier.EnPanne = false;
        (await Passer(ctx, Echeance.AddHours(1))).Should().Be(0);
        ctx.SubscriptionMessages.AsNoTracking().Single().Status.Should().Be("cancelled");
        _courrier.Partis.Should().BeEmpty();
    }

    [Fact]
    public async Task Le_soir_et_le_week_end_rien_ne_part_ni_client_GPS()
    {
        using var ctx = Base();
        (await Passer(ctx, new DateTime(2027, 1, 6, 20, 0, 0, DateTimeKind.Utc))).Should().Be(0);
        (await Passer(ctx, new DateTime(2027, 1, 9, 10, 0, 0, DateTimeKind.Utc))).Should().Be(0);
        ctx.SubscriptionMessages.Should().BeEmpty();
        using var gps = Base(code: "plan-standard");
        (await Passer(gps, Echeance.AddMinutes(5))).Should().Be(0);
    }

    [Fact]
    public async Task Confirmation_de_paiement_part_meme_la_nuit_avec_le_recu_en_PDF()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        using var ctx = Base();
        ctx.SubscriptionOrders.Add(new SubscriptionOrder { Id = 90, CompanyId = CompanyId, SubscriptionTypeId = 3, BillingCycle = "yearly", Amount = 36m, Status = "confirmed" });
        ctx.SaveChanges();
        var nuit = new DateTime(2027, 1, 2, 23, 0, 0, DateTimeKind.Utc);   // samedi
        var societe = ctx.Societes.AsNoTracking().Include(s => s.SubscriptionType).Single();
        await SubscriptionMessageQueue.QueuePaymentConfirmedAsync(ctx, societe, 90, nuit, nuit.AddYears(1), nuit, CancellationToken.None);

        (await Passer(ctx, nuit)).Should().Be(1);
        var mail = _courrier.Partis.Single();
        mail.Subject.Should().Be("Calypso – Confirmation de votre abonnement");
        System.Text.Encoding.ASCII.GetString(mail.Piece!, 0, 4).Should().Be("%PDF");
    }

    // ── Durée et départ de l'abonnement (règle n°18) ──

    [Theory]
    [InlineData("semiannual", 6)]
    [InlineData("yearly", 12)]
    public async Task Premier_abonnement_demarre_au_reglement_pas_a_la_fin_de_l_essai(string cycle, int mois)
    {
        using var ctx = Base(essai: true);
        await ctx.Societes.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.SubscriptionStartedAt, DateTime.UtcNow.AddDays(-2)).SetProperty(x => x.SubscriptionExpiresAt, DateTime.UtcNow.AddDays(5)));
        var r = await new RenewSubscriptionCommandHandler(ctx).Handle(new RenewSubscriptionCommand(CompanyId, cycle), CancellationToken.None);
        r.StartDate.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        r.NewExpirationDate.Should().Be(r.StartDate.AddMonths(mois));
        SubscriptionPolicy.IsTrial(ctx.Societes.Include(s => s.SubscriptionType).Single()).Should().BeFalse();
    }

    [Theory]
    [InlineData(20, true)]    // avant l'échéance : à la suite, aucun jour payé perdu
    [InlineData(-3, false)]   // pendant la grâce
    [InlineData(-40, false)]  // après suspension
    public async Task Renouvellement_a_la_suite_avant_l_echeance_sinon_a_la_date_du_reglement(int jours, bool alaSuite)
    {
        using var ctx = Base();
        var echeance = DateTime.UtcNow.AddDays(jours);
        await ctx.Societes.ExecuteUpdateAsync(s => s.SetProperty(x => x.SubscriptionExpiresAt, echeance));
        var r = await new RenewSubscriptionCommandHandler(ctx).Handle(new RenewSubscriptionCommand(CompanyId, "yearly"), CancellationToken.None);
        r.StartDate.Should().BeCloseTo(alaSuite ? echeance : DateTime.UtcNow, TimeSpan.FromMinutes(1));
        r.NewExpirationDate.Should().Be(r.StartDate.AddYears(1));
    }

    // ── Suppression des données : ce qui la bloque ──

    [Fact]
    public async Task Suppression_seulement_apres_le_dernier_avis_et_sans_paiement_en_cours()
    {
        using var ctx = Base();
        var t = Echeance.AddDays(91);
        Task<List<int>> Dues() => SubscriptionDataRetention.DueForPurgeAsync(ctx, t, NullLogger.Instance, CancellationToken.None);

        (await Dues()).Should().BeEmpty("le client n'a jamais été prévenu");

        _courrier.EnPanne = true;
        await Passer(ctx, Echeance.AddDays(84));
        (await Dues()).Should().BeEmpty("le dernier avis n'est pas parti");
        _courrier.EnPanne = false;
        await Passer(ctx, Echeance.AddDays(85));
        (await Dues()).Should().Equal(CompanyId);

        ctx.SubscriptionOrders.Add(new SubscriptionOrder { Id = 91, CompanyId = CompanyId, SubscriptionTypeId = 3, BillingCycle = "yearly", Amount = 36m, Status = "pending" });
        ctx.SaveChanges();
        (await Dues()).Should().BeEmpty("un règlement est attendu");
    }

    [Fact]
    public async Task Restitution_tracee_reservee_a_l_administrateur_systeme_et_retient_la_suppression()
    {
        using var ctx = Base();
        await Passer(ctx, Echeance.AddDays(84));
        var client = TestDbContextFactory.CreateMockTenantService(companyId: CompanyId, userId: 71);
        await FluentActions.Awaiting(() => new SetDataRestitutionCommandHandler(ctx, client.Object)
            .Handle(new SetDataRestitutionCommand(CompanyId, true), CancellationToken.None)).Should().ThrowAsync<ForbiddenAccessException>();

        var admin = TestDbContextFactory.CreateMockTenantService(companyId: 1, userId: 1);
        admin.Setup(a => a.IsSystemAdmin).Returns(true);
        var handler = new SetDataRestitutionCommandHandler(ctx, admin.Object);
        (await handler.Handle(new SetDataRestitutionCommand(CompanyId, true), CancellationToken.None)).InProgress.Should().BeTrue();
        (await SubscriptionDataRetention.DueForPurgeAsync(ctx, Echeance.AddDays(91), NullLogger.Instance, CancellationToken.None)).Should().BeEmpty();
        await handler.Handle(new SetDataRestitutionCommand(CompanyId, false), CancellationToken.None);
        (await SubscriptionDataRetention.DueForPurgeAsync(ctx, Echeance.AddDays(91), NullLogger.Instance, CancellationToken.None)).Should().Equal(CompanyId);
        ctx.AuditLogs.Select(a => a.Action).Should().Equal("data_restitution_requested", "data_restitution_closed");
    }

    [Fact]
    public async Task L_historique_est_reserve_a_l_administrateur_systeme_et_se_filtre()
    {
        using var ctx = Base();
        await Passer(ctx, Echeance.AddMinutes(5));
        var admin = TestDbContextFactory.CreateMockTenantService(companyId: 1, userId: 1);
        admin.Setup(a => a.IsSystemAdmin).Returns(true);
        var h = new GetSubscriptionMessagesQueryHandler(ctx, admin.Object);
        (await h.Handle(new GetSubscriptionMessagesQuery(null, "sent", "ADMIN@"), CancellationToken.None)).Items.Should().ContainSingle();
        (await h.Handle(new GetSubscriptionMessagesQuery(null, "failed", null), CancellationToken.None)).Total.Should().Be(0);

        var client = TestDbContextFactory.CreateMockTenantService(companyId: CompanyId, userId: 71);
        await FluentActions.Awaiting(() => new GetSubscriptionMessagesQueryHandler(ctx, client.Object)
            .Handle(new GetSubscriptionMessagesQuery(null, null, null), CancellationToken.None)).Should().ThrowAsync<ForbiddenAccessException>();
    }
}
