using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Admin.Companies.Commands.ResetCompanyData;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Infrastructure.MultiTenancy;
using GisAPI.Infrastructure.Persistence;
using GisAPI.Services;
using GisAPI.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Xunit;

namespace GisAPI.Tests.Integration;

/// <summary>
/// Cycle GPA sur un VRAI PostgreSQL, avec les tables de la migration 072 jouée telle quelle (deux fois :
/// elle doit être rejouable) et non celles d'EF. SQLite ne prouve ni la traduction des requêtes, ni les
/// dates timestamptz en heure locale, ni le verrou entre la suppression des données et un règlement.
///
/// ACTIVATION : variable GIS_PG_TEST_CONN, serveur JETABLE, jamais TN ni DZ (voir SuppressionBoitierPostgresTests).
/// </summary>
public class CycleGpaPostgresTests : IAsyncLifetime
{
    private static readonly string? BaseConnectionString = Environment.GetEnvironmentVariable("GIS_PG_TEST_CONN");
    private static bool Enabled => !string.IsNullOrWhiteSpace(BaseConnectionString);

    static CycleGpaPostgresTests()
    {
        if (Enabled) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    }

    private const int Client = 30;
    private const int Autre = 31;
    // Essai fini depuis 28 jours, un jour ouvré à 10 h UTC : dernier avis dû maintenant.
    private static readonly DateTime Echeance = new(2027, 1, 6, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DernierAvis = new(2027, 2, 3, 10, 0, 0, DateTimeKind.Utc);

    private string _databaseName = "";
    private NpgsqlDataSource? _dataSource;

    public async Task InitializeAsync()
    {
        if (!Enabled) return;
        _databaseName = $"gisv2_gpa_{Guid.NewGuid():N}";
        await ServeurAsync($"CREATE DATABASE \"{_databaseName}\"");
        var builder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(BaseConnectionString) { Database = _databaseName }.ConnectionString);
        builder.EnableDynamicJson();
        _dataSource = builder.Build();
        try
        {
            await using var ctx = Contexte();
            await ctx.Database.EnsureCreatedAsync();
            await ctx.Database.ExecuteSqlRawAsync("""
                DROP TABLE subscription_messages;
                ALTER TABLE societes DROP COLUMN data_restitution_requested_at, DROP COLUMN data_restitution_closed_at, DROP COLUMN data_purged_at;
                """);
            var sql = await File.ReadAllTextAsync(Migration());
            for (var i = 0; i < 2; i++)
            {
                await using var cmd = _dataSource.CreateCommand(sql);
                await cmd.ExecuteNonQueryAsync();
            }
            await SemerAsync(ctx);
        }
        catch { await DisposeAsync(); throw; }
    }

    public async Task DisposeAsync()
    {
        if (!Enabled) return;
        if (_dataSource != null) await _dataSource.DisposeAsync();
        await ServeurAsync($"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)");
    }

    private static async Task ServeurAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(BaseConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Migration()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "migrations", "072_relances_gpa.sql");
            if (File.Exists(f)) return f;
        }
        throw new FileNotFoundException("migrations/072_relances_gpa.sql");
    }

    /// <summary>Contexte du service de fond : aucun tenant, options de l'API.</summary>
    private GisDbContext Contexte() => new(new DbContextOptionsBuilder<GisDbContext>()
        .UseNpgsql(_dataSource!, o => o.EnableRetryOnFailure(3))
        // EF garde un fournisseur interne par source de données et refuse au-delà de vingt dans un même
        // processus : hors cache, cette classe ne consomme pas la place des autres.
        .EnableServiceProviderCaching(false)
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options, new CurrentTenantService());

    private static async Task SemerAsync(GisDbContext ctx)
    {
        ctx.SubscriptionTypes.Add(new SubscriptionType { Id = 3, Name = "GPA", Code = "plan-basique", IsActive = true, PricePerVehicle = true, YearlyPrice = 36m });
        foreach (var id in new[] { Client, Autre })
        {
            var s = TestDataBuilder.CreateSociete(id, 3);
            s.Name = $"Société {id}";
            s.SubscriptionExpiresAt = id == Client ? Echeance : Echeance.AddYears(1);
            s.SubscriptionStartedAt = Echeance.AddDays(-7);
            s.Settings = new SocieteSettings { Timezone = "Africa/Tunis", Currency = "EUR" };
            ctx.Societes.Add(s);
        }
        await ctx.SaveChangesAsync();
        ctx.Roles.Add(new Role { Id = 7, Name = "Administrateur", SocieteId = Client, IsCompanyAdmin = true });
        await ctx.SaveChangesAsync();
        var admin = TestDataBuilder.CreateUser(id: 71, companyId: Client, email: "admin@client.tn");
        admin.RoleId = 7;
        ctx.Users.Add(admin);
        ctx.Vehicles.Add(TestDataBuilder.CreateVehicle(500, Client));
        ctx.Vehicles.Add(TestDataBuilder.CreateVehicle(501, Autre));
        await ctx.SaveChangesAsync();
    }

    private async Task<int> EnvoyerAsync(DateTime now, Mock<IEmailService> courrier)
    {
        await using var ctx = Contexte();
        return await SubscriptionMessageDispatcher.DispatchAsync(ctx, Mock.Of<INotificationService>(), courrier.Object,
            new SubscriptionLifecycleOptions(), () => now, NullLogger.Instance, CancellationToken.None);
    }

    private async Task<ResetCompanyDataResult> SupprimerAsync()
    {
        await using var ctx = Contexte();
        return await new ResetCompanyDataCommandHandler(ctx, new CompanyDataStore(ctx), new CurrentTenantService(),
                NullLogger<ResetCompanyDataCommandHandler>.Instance)
            .Handle(new ResetCompanyDataCommand(Client, "", null, EndOfRetention: true), CancellationToken.None);
    }

    [Fact]
    public async Task Deux_pods_en_meme_temps_un_seul_e_mail()
    {
        if (!Enabled) return;
        var courrier = new Mock<IEmailService>();
        var envois = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => EnvoyerAsync(DernierAvis, courrier)));
        envois.Sum().Should().Be(1);
        courrier.Verify(c => c.SendEmailAsync("admin@client.tn", It.IsAny<string>(),
            "Dernier rappel – Votre environnement Calypso expire dans 2 jours", It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
    }

    [Fact]
    public async Task Suppression_au_terme_les_donnees_partent_le_compte_les_preuves_et_les_autres_societes_restent()
    {
        if (!Enabled) return;
        // Échéance passée pour de vrai : la suppression se juge à l'horloge du serveur.
        await using (var ctx = Contexte())
        {
            var expire = DateTime.UtcNow.AddDays(-31);
            await ctx.Societes.IgnoreQueryFilters().Where(s => s.Id == Client).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.SubscriptionExpiresAt, expire).SetProperty(x => x.SubscriptionStartedAt, expire.AddDays(-7)));
        }
        await FluentActions.Awaiting(SupprimerAsync).Should().ThrowAsync<DomainException>().WithMessage("*dernier avis jamais parti*");

        await using (var ctx = Contexte())
        {
            var expire = SubscriptionPolicy.Evaluate(await ctx.Societes.IgnoreQueryFilters().Include(s => s.SubscriptionType).FirstAsync(s => s.Id == Client), DateTime.UtcNow).ExpiresAt!.Value;
            ctx.SubscriptionMessages.Add(new SubscriptionMessage
            {
                CompanyId = Client, CompanyName = "Société 30", UserId = 71, RecipientEmail = "admin@client.tn", Kind = SubscriptionReminders.TrialLastNotice,
                DedupKey = $"{SubscriptionReminders.TrialLastNotice}:{expire:yyyyMMdd}:71", Status = SubscriptionMessage.StatusSent
            });
            await ctx.SaveChangesAsync();
        }

        (await SupprimerAsync()).TotalRows.Should().BeGreaterThan(0);

        await using var apres = Contexte();
        (await apres.Vehicles.IgnoreQueryFilters().Select(v => v.Id).ToListAsync()).Should().Equal(501);
        (await apres.Users.IgnoreQueryFilters().CountAsync(u => u.CompanyId == Client)).Should().Be(1);
        (await apres.SubscriptionMessages.IgnoreQueryFilters().CountAsync()).Should().Be(1);
        (await apres.AuditLogs.IgnoreQueryFilters().Select(a => a.Action).ToListAsync()).Should().Contain("company_data_purge");
        var client = await apres.Societes.IgnoreQueryFilters().Include(s => s.SubscriptionType).FirstAsync(s => s.Id == Client);
        SubscriptionReminders.IsPurged(client).Should().BeTrue();
        // Une seconde suppression n'a plus d'objet.
        await FluentActions.Awaiting(SupprimerAsync).Should().ThrowAsync<DomainException>().WithMessage("*terme non atteint*");
    }

    /// <summary>La remise à zéro manuelle de la fiche société emprunte la même transaction.</summary>
    [Fact]
    public async Task La_remise_a_zero_par_l_administrateur_fonctionne_avec_la_reprise_automatique_de_la_connexion()
    {
        if (!Enabled) return;
        await using (var ctx = Contexte())
        {
            var admin = new CurrentTenantService();
            admin.SetTenant(1, 71, "admin@belive.tn", new[] { "system_admin" }, Array.Empty<string>());
            await new ResetCompanyDataCommandHandler(ctx, new CompanyDataStore(ctx), admin, NullLogger<ResetCompanyDataCommandHandler>.Instance)
                .Handle(new ResetCompanyDataCommand(Client, "Société 30", null), CancellationToken.None);
        }
        await using var apres = Contexte();
        (await apres.Vehicles.IgnoreQueryFilters().Select(v => v.Id).ToListAsync()).Should().Equal(501);
        (await apres.Societes.IgnoreQueryFilters().Where(s => s.Id == Client).Select(s => s.DataPurgedAt).FirstAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Un_reglement_valide_pendant_la_suppression_l_emporte_et_rien_n_est_supprime()
    {
        if (!Enabled) return;
        var expire = DateTime.UtcNow.AddDays(-31);
        await using (var ctx = Contexte())
        {
            await ctx.Societes.IgnoreQueryFilters().Where(s => s.Id == Client).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.SubscriptionExpiresAt, expire).SetProperty(x => x.SubscriptionStartedAt, expire.AddDays(-7)));
            ctx.SubscriptionMessages.Add(new SubscriptionMessage
            {
                CompanyId = Client, CompanyName = "Société 30", UserId = 71, RecipientEmail = "admin@client.tn", Kind = SubscriptionReminders.TrialLastNotice,
                DedupKey = $"{SubscriptionReminders.TrialLastNotice}:{expire:yyyyMMdd}:71", Status = SubscriptionMessage.StatusSent
            });
            await ctx.SaveChangesAsync();
        }

        // Le règlement tient la ligne de la société ; la suppression démarre, attend, puis découvre qu'il a payé.
        await using var conn = await _dataSource!.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"UPDATE societes SET subscription_expires_at = now() + interval '1 year' WHERE id = {Client}", conn, tx))
            await cmd.ExecuteNonQueryAsync();
        var suppression = SupprimerAsync();
        await Task.Delay(1500);
        suppression.IsCompleted.Should().BeFalse("elle attend le verrou");
        await tx.CommitAsync();

        await FluentActions.Awaiting(() => suppression).Should().ThrowAsync<DomainException>();
        await using var apres = Contexte();
        (await apres.Vehicles.IgnoreQueryFilters().CountAsync(v => v.CompanyId == Client)).Should().Be(1);
        (await apres.Societes.IgnoreQueryFilters().Where(s => s.Id == Client).Select(s => s.DataPurgedAt).FirstAsync()).Should().BeNull();
    }
}
