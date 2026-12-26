using FluentAssertions;
using GisAPI.Application.Features.Admin.Users;
using GisAPI.Application.Features.Admin.Users.Queries.GetAdminUserLogins;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Tests.Common;
using Xunit;

namespace GisAPI.Tests.Application.Admin;

/// <summary>
/// Historique des connexions d'un utilisateur, écran Users de la console admin (25/12/2026).
///
/// Ce qui est vérifié : toutes les formes de lignes de connexion du compte remontent, y compris
/// celles qui n'ont PAS son identifiant dans UserId (refus de connexion : UserId vide ; prise de
/// POV : UserId = l'administrateur). Celles d'un autre compte, et les autres actions sur ce
/// compte, n'y figurent pas. La synthèse sur 30 jours ignore les lignes plus anciennes, et ne
/// compte que les adresses IP des connexions réussies.
/// </summary>
public class AdminUserLoginHistoryTests
{
    private const int CompanyId = 7;
    private const int UserId = 42;
    private const int AutreId = 43;
    private const int AdminId = 1;

    private static TestGisDbContext Seed()
    {
        var ctx = TestDbContextFactory.Create();
        ctx.SubscriptionTypes.Add(TestDataBuilder.CreateSubscriptionType());
        ctx.Societes.Add(TestDataBuilder.CreateSociete(id: CompanyId));
        ctx.Users.AddRange(
            TestDataBuilder.CreateUser(id: AdminId, companyId: CompanyId, email: "admin@test.com"),
            TestDataBuilder.CreateUser(id: UserId, companyId: CompanyId, email: "chauffeur@test.com"),
            TestDataBuilder.CreateUser(id: AutreId, companyId: CompanyId, email: "autre@test.com"));
        return ctx;
    }

    private static AuditLog Ligne(string action, int? userId, int entityId, DateTime quand, string? ip = null, string entityType = "User") => new()
    {
        UserId = userId,
        CompanyId = CompanyId,
        Action = action,
        EntityType = entityType,
        EntityId = entityId,
        IpAddress = ip,
        UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/158.0.0.0",
        Timestamp = quand
    };

    private static async Task<AdminUserLoginHistoryDto> QueryAsync(TestGisDbContext ctx, int userId = UserId, int limit = 200)
    {
        ctx.ChangeTracker.Clear();
        return await new GetAdminUserLoginsQueryHandler(ctx)
            .Handle(new GetAdminUserLoginsQuery(userId, limit), CancellationToken.None);
    }

    [Fact]
    public async Task Toutes_les_lignes_de_connexion_du_compte_remontent_et_seulement_elles()
    {
        await using var ctx = Seed();
        var maintenant = DateTime.UtcNow;
        ctx.AuditLogs.AddRange(
            Ligne("login", UserId, UserId, maintenant.AddHours(-5), "10.0.0.1"),
            Ligne("session", UserId, UserId, maintenant.AddHours(-4), "10.0.0.1"),
            // Refus : UserId vide, le compte n'est désigné que par EntityId (RecordFailedLoginAsync).
            Ligne("login_failed", null, UserId, maintenant.AddHours(-3), "10.0.0.9"),
            // Prise de POV : UserId = l'administrateur qui agit, EntityId = le compte visé.
            Ligne("impersonate", AdminId, UserId, maintenant.AddHours(-2)),
            Ligne("logout", UserId, UserId, maintenant.AddHours(-1), "10.0.0.1"),
            // Bruit : connexion d'un autre compte, action non liée à la connexion sur ce compte,
            // et ligne d'un autre type d'entité qui porte le même identifiant.
            Ligne("login", AutreId, AutreId, maintenant.AddHours(-1), "10.0.0.2"),
            Ligne("modification_users", AdminId, UserId, maintenant.AddMinutes(-30), entityType: "users"),
            Ligne("login", AdminId, UserId, maintenant.AddMinutes(-20), entityType: "Vehicle"));
        await ctx.SaveChangesAsync();

        var historique = await QueryAsync(ctx);

        historique.UserId.Should().Be(UserId);
        historique.Events.Select(e => e.Action).Should().Equal("logout", "impersonate", "login_failed", "session", "login");
        historique.Events.Should().OnlyContain(e => e.UserAgent != null);
    }

    [Fact]
    public async Task La_synthese_sur_30_jours_ignore_les_lignes_anciennes_et_les_adresses_des_refus()
    {
        await using var ctx = Seed();
        var maintenant = DateTime.UtcNow;
        ctx.AuditLogs.AddRange(
            Ligne("login", UserId, UserId, maintenant.AddDays(-40), "10.0.0.50"),
            Ligne("login", UserId, UserId, maintenant.AddDays(-10), "10.0.0.1"),
            Ligne("login", UserId, UserId, maintenant.AddDays(-2), "10.0.0.1"),
            Ligne("session", UserId, UserId, maintenant.AddDays(-1), "10.0.0.2"),
            Ligne("login_failed", null, UserId, maintenant.AddDays(-1), "10.0.0.99"),
            Ligne("login_failed", null, UserId, maintenant.AddHours(-1), "10.0.0.99"));
        await ctx.SaveChangesAsync();

        var historique = await QueryAsync(ctx);

        historique.Events.Should().HaveCount(6, "la liste n'est pas bornée à 30 jours");
        historique.Logins30Days.Should().Be(2);
        historique.Sessions30Days.Should().Be(1);
        historique.Failures30Days.Should().Be(2);
        historique.DistinctIps30Days.Should().Be(2, "10.0.0.1 et 10.0.0.2 ; l'adresse des refus ne compte pas");
    }

    [Fact]
    public async Task La_liste_est_bornee_aux_plus_recentes()
    {
        await using var ctx = Seed();
        var maintenant = DateTime.UtcNow;
        for (var i = 0; i < 10; i++)
            ctx.AuditLogs.Add(Ligne("login", UserId, UserId, maintenant.AddHours(-i), "10.0.0.1"));
        await ctx.SaveChangesAsync();

        var historique = await QueryAsync(ctx, limit: 3);

        historique.Events.Should().HaveCount(3);
        historique.Events.Should().BeInDescendingOrder(e => e.Timestamp);
        historique.Logins30Days.Should().Be(10, "la synthèse ne dépend pas du nombre de lignes affichées");
    }

    [Fact]
    public async Task Un_compte_inconnu_rend_introuvable()
    {
        await using var ctx = Seed();

        var act = () => QueryAsync(ctx, userId: 999);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
