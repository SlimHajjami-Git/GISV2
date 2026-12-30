using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Auth.Commands.ForgotPassword;
using GisAPI.Application.Features.Auth.Commands.ResendConfirmation;
using GisAPI.Application.Features.Subscriptions.Commands.RenewSubscription;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace GisAPI.Tests.Application.Subscriptions;

/// <summary>
/// Règle n°15 pour les e-mails de compte (mention et adresse de contact, offre GPA seulement) et
/// règle n°17 (ni échéance ni règlement posés à la main dans le cycle automatique).
/// </summary>
public class ReglesContactEtGestionAutomatiqueTests
{
    private const string Mention = "Merci de ne pas répondre à cet e-mail";
    private static readonly DateTime Echeance = new(2027, 1, 6, 14, 0, 0, DateTimeKind.Utc);

    private static TestGisDbContext Base(string code, string statutCompte = "active", bool suspensionAuto = true, bool echeance = true)
    {
        var ctx = TestDbContextFactory.Create();
        ctx.SubscriptionTypes.Add(new SubscriptionType { Id = 3, Name = "Offre", Code = code, IsActive = true, YearlyPrice = 36m });
        var s = TestDataBuilder.CreateSociete(1, 3);
        s.SubscriptionExpiresAt = echeance ? Echeance : null;
        s.SubscriptionStartedAt = Echeance.AddDays(-365);
        s.AutoSuspendEnabled = suspensionAuto;
        ctx.Societes.Add(s);
        var u = TestDataBuilder.CreateUser(id: 71, companyId: 1, email: "admin@client.test");
        u.Status = statutCompte;
        u.Societe = s;
        ctx.Users.Add(u);
        ctx.SaveChanges();
        ctx.ChangeTracker.Clear();
        return ctx;
    }

    private static (Mock<IEmailService> mailer, List<string> html) Messagerie()
    {
        var html = new List<string>();
        var m = new Mock<IEmailService>();
        m.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Callback((string _, string _, string _, string h, CancellationToken _, bool _) => html.Add(h))
            .Returns(Task.CompletedTask);
        return (m, html);
    }

    private static string Texte(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));

    [Theory]
    [InlineData("plan-basique", true)]
    [InlineData("plan-pro", false)]   // client GPS : son adresse de contact n'est pas celle de l'offre GPA
    public async Task Mot_de_passe_oublie_la_mention_ne_part_qu_aux_clients_GPA(string code, bool attendue)
    {
        var (mailer, html) = Messagerie();
        await new ForgotPasswordCommandHandler(Base(code), mailer.Object, NullLogger<ForgotPasswordCommandHandler>.Instance)
            .Handle(new ForgotPasswordCommand("admin@client.test"), CancellationToken.None);

        var texte = Texte(html.Should().ContainSingle().Subject);
        texte.Contains(Mention).Should().Be(attendue);
        texte.Contains("contact@belive-calypso.com").Should().Be(attendue);
        texte.Should().Contain("Choisir un nouveau mot de passe");
    }

    [Fact]
    public async Task Renvoi_de_la_confirmation_porte_la_mention()
    {
        var (mailer, html) = Messagerie();
        await new ResendConfirmationCommandHandler(Base("plan-basique", "pending"), mailer.Object, NullLogger<ResendConfirmationCommandHandler>.Instance)
            .Handle(new ResendConfirmationCommand("admin@client.test"), CancellationToken.None);

        Texte(html.Should().ContainSingle().Subject).Should().Contain(Mention).And.Contain("contact@belive-calypso.com");
    }

    [Fact]
    public async Task Marquer_paye_a_la_main_est_refuse_pour_un_client_GPA_et_ne_change_rien()
    {
        var ctx = Base("plan-basique");
        var act = () => new RenewSubscriptionCommandHandler(ctx)
            .Handle(new RenewSubscriptionCommand(1, "yearly", Manual: true), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>().WithMessage("*Commandes clients*");
        ctx.ChangeTracker.Clear();
        var s = await ctx.Societes.SingleAsync();
        s.SubscriptionExpiresAt.Should().Be(Echeance);
        s.LastPaymentAt.Should().BeNull();
    }

    [Theory]
    [InlineData("plan-pro", true, true, true)]       // client GPS : inchangé
    [InlineData("plan-basique", false, true, true)]  // démonstration : hors cycle automatique
    [InlineData("plan-basique", true, false, true)]  // aucune échéance : il faut pouvoir en poser une première
    [InlineData("plan-basique", true, true, false)]  // commande réglée (carte ou virement confirmé)
    public async Task Le_renouvellement_reste_possible_hors_du_cycle_automatique(string code, bool suspensionAuto, bool echeance, bool manuel)
    {
        var ctx = Base(code, suspensionAuto: suspensionAuto, echeance: echeance);
        var r = await new RenewSubscriptionCommandHandler(ctx)
            .Handle(new RenewSubscriptionCommand(1, "yearly", Manual: manuel), CancellationToken.None);
        r.NewExpirationDate.Should().BeAfter(DateTime.UtcNow);
    }
}
