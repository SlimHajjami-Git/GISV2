using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Controllers;
using GisAPI.Domain.Entities;
using GisAPI.Infrastructure.Persistence;
using GisAPI.Middleware;
using GisAPI.Tests.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GisAPI.Tests.Application.Subscriptions;

/// <summary>
/// Offre GPA (29/12/2026) : l'essai gratuit dure 7 jours, sans période de grâce ; ensuite le
/// client règle pour continuer. Un client qui a déjà payé garde ses 7 jours de grâce, et les
/// clients installés par Belive ne changent pas.
/// </summary>
public class EssaiSansGraceTests
{
    private const int CompanyId = 30;
    private static readonly DateTime Now = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

    private static Societe Client(DateTime echeance, bool paye = false, string code = "plan-basique",
        bool suspensionAuto = true, int duree = 7) => new()
    {
        Id = CompanyId, Name = "Client GPA", IsActive = true, SubscriptionStatus = "active",
        SubscriptionType = new SubscriptionType { Id = 3, Name = "Offre", Code = code },
        SubscriptionTypeId = 3,
        AutoSuspendEnabled = suspensionAuto,
        SubscriptionStartedAt = echeance.AddDays(-duree),
        SubscriptionExpiresAt = echeance,
        LastPaymentAt = paye ? echeance.AddDays(-duree) : null,
        Settings = new SocieteSettings { Timezone = "Africa/Tunis" }
    };

    private static SubscriptionPolicy.State Etat(Societe s) => SubscriptionPolicy.Evaluate(s, Now, TimeZoneInfo.Utc);

    // ── La règle ──

    [Fact]
    public void L_essai_reste_ouvert_jusqu_a_la_derniere_minute_puis_se_bloque_aussitot()
    {
        Etat(Client(Now.AddMinutes(1))).Should().Match<SubscriptionPolicy.State>(x => !x.IsBlocked && x.Reason == "expiring");
        Etat(Client(Now)).Should().Match<SubscriptionPolicy.State>(x => x.IsBlocked && x.Reason == "expired");
        Etat(Client(Now.AddMinutes(-1))).Should().Match<SubscriptionPolicy.State>(x => x.IsBlocked && x.GraceDaysLeft == 0);
        Etat(Client(Now.AddDays(-3))).IsBlocked.Should().BeTrue();
    }

    [Fact]
    public void Un_client_qui_a_paye_garde_ses_sept_jours_de_grace()
    {
        Etat(Client(Now.AddDays(-3), paye: true, duree: 365)).Should()
            .Match<SubscriptionPolicy.State>(x => !x.IsBlocked && x.Reason == "grace" && x.GraceDaysLeft == 4);
        Etat(Client(Now.AddDays(-8), paye: true, duree: 365)).IsBlocked.Should().BeTrue();
    }

    [Fact]
    public void Les_clients_installes_par_Belive_gardent_leur_grace()
    {
        // Offre avec GPS, et client GPA installé à la main pour un an sans règlement enregistré.
        Etat(Client(Now.AddDays(-3), code: "plan-standard")).Reason.Should().Be("grace");
        Etat(Client(Now.AddDays(-3), duree: 365)).Reason.Should().Be("grace");
    }

    [Fact]
    public void Suspension_automatique_desactivee_par_Belive_l_essai_termine_reste_ouvert() =>
        Etat(Client(Now.AddDays(-3), suspensionAuto: false)).Should()
            .Match<SubscriptionPolicy.State>(x => !x.IsBlocked && x.Reason == "expired");

    [Fact]
    public void L_administrateur_d_un_essai_termine_peut_se_connecter_pour_payer_pas_les_autres()
    {
        var etat = Etat(Client(Now.AddMinutes(-1)));
        SubscriptionPolicy.PeutRegulariser(etat, administrateurEnLibreService: true).Should().BeTrue();
        SubscriptionPolicy.PeutRegulariser(etat, administrateurEnLibreService: false).Should().BeFalse();
    }

    // ── Branchement réel : le contrôle à chaque requête et le bandeau doivent charger l'offre ──
    // (sans elle, un essai passerait pour un abonnement et retrouverait 7 jours de grâce)

    /// <summary>GisDbContext en mémoire, sans les colonnes propres à PostgreSQL (même montage que ReparationsAnnuleesHorsCoutsTests).</summary>
    private sealed class ContexteEnMemoire : GisDbContext
    {
        public ContexteEnMemoire(DbContextOptions<GisDbContext> options)
            : base(options, TestDbContextFactory.CreateMockTenantService(CompanyId).Object) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
                foreach (var property in entity.GetDeclaredProperties().ToList())
                    if (!Simple(property.ClrType) && !property.IsKey() && !property.IsForeignKey())
                        modelBuilder.Entity(entity.ClrType).Ignore(property.Name);
        }

        private static bool Simple(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime)
                || t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid) || t == typeof(byte[])
                || t == typeof(DateOnly) || t == typeof(TimeOnly);
        }
    }

    /// <summary>Écrit la société puis rouvre un contexte NEUF : rien n'est déjà chargé, comme en production.</summary>
    private static GisDbContext Base(Societe s)
    {
        var options = new DbContextOptionsBuilder<GisDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), b => b.EnableNullChecks(false)).Options;
        using (var ctx = new ContexteEnMemoire(options)) { ctx.Societes.Add(s); ctx.SaveChanges(); }
        return new ContexteEnMemoire(options);
    }

    private static ClaimsPrincipal Compte() => new(new ClaimsIdentity(
        new[] { new Claim("companyId", CompanyId.ToString()) }, "test"));

    private static async Task<(bool Passe, int Code)> Requete(Societe s, string chemin)
    {
        await using var ctx = Base(s);
        var passe = false;
        var http = new DefaultHttpContext { User = Compte() };
        http.Request.Path = chemin;
        http.Response.Body = new MemoryStream();
        await new SubscriptionExpirationMiddleware(_ => { passe = true; return Task.CompletedTask; },
            NullLogger<SubscriptionExpirationMiddleware>.Instance).InvokeAsync(http, ctx);
        return (passe, http.Response.StatusCode);
    }

    [Fact]
    public async Task Essai_termine_les_ecrans_sont_refuses_mais_l_abonnement_reste_joignable()
    {
        (await Requete(Client(DateTime.UtcNow.AddHours(-3)), "/api/vehicles")).Should().Be((false, 403));
        (await Requete(Client(DateTime.UtcNow.AddHours(-3)), "/api/subscriptions/orders")).Passe.Should().BeTrue();
        (await Requete(Client(DateTime.UtcNow.AddHours(3)), "/api/vehicles")).Passe.Should().BeTrue();
        (await Requete(Client(DateTime.UtcNow.AddHours(-3), paye: true, duree: 365), "/api/vehicles")).Passe.Should().BeTrue();
    }

    [Fact]
    public async Task Le_bandeau_dit_que_c_est_un_essai_et_qu_il_est_bloque()
    {
        await using var ctx = Base(Client(DateTime.UtcNow.AddHours(-3)));
        var controleur = new SubscriptionsController(ctx)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Compte() } }
        };

        var json = JsonSerializer.Serialize(((OkObjectResult)await controleur.GetBanner()).Value);
        json.Should().Contain("\"level\":\"blocked\"").And.Contain("\"reason\":\"expired\"").And.Contain("\"isTrial\":true")
            .And.Contain("\"selfService\":true").And.MatchRegex("\"dataRetainedUntil\":\"\\d");
    }
}
