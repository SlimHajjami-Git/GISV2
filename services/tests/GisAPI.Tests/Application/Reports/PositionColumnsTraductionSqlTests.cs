using System.Text.RegularExpressions;
using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace GisAPI.Tests.Application.Reports;

/// <summary>
/// Les rapports qui parcourent des jours ou des mois de trames ne doivent demander à PostgreSQL QUE les
/// colonnes de l'index couvrant <c>idx_gps_positions_device_recorded_desc</c> (25/12/2026).
///
/// Une seule colonne de plus, et le plan repasse de « Index Only Scan » à une lecture de la table pour
/// chaque trame : mesuré sur TN, un boîtier et un mois passent de 328 lectures disque (9 s) à environ
/// 8 000 (plus de 3 minutes). Le fournisseur InMemory des autres tests ne voit pas la différence, d'où
/// la traduction Npgsql ici, sans connexion (ToQueryString n'ouvre rien).
/// </summary>
public class PositionColumnsTraductionSqlTests
{
    private static readonly string[] ColonnesDeLIndex =
    {
        "device_id", "recorded_at", "latitude", "longitude", "speed_kph", "course_deg",
        "ignition_on", "fuel_raw", "temperature_c", "address", "odometer_km"
    };

    private static GisDbContext ContexteNpgsql() => new(new DbContextOptionsBuilder<GisDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=jamais_ouverte")
        .Options);

    private static string ColonnesSelectionnees(string sql)
    {
        // ToQueryString commence par les paramètres en commentaire (« -- @__debut_0='…' ») : on part du SELECT.
        var debut = sql.IndexOf("SELECT", StringComparison.Ordinal);
        var select = sql[debut..sql.IndexOf("FROM", debut, StringComparison.Ordinal)];
        return string.Join(",", Regex.Matches(select, @"\.(\w+)").Select(m => m.Groups[1].Value).Distinct());
    }

    [Fact]
    public void La_lecture_par_index_ne_demande_que_les_colonnes_de_l_index_couvrant()
    {
        using var db = ContexteNpgsql();
        var debut = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var fin = debut.AddMonths(1);

        var sql = db.GpsPositions.AsNoTracking()
            .Where(p => p.DeviceId == 42 && p.RecordedAt >= debut && p.RecordedAt < fin)
            .OrderBy(p => p.RecordedAt)
            .SelectIndexedColumns()
            .ToQueryString();

        ColonnesSelectionnees(sql).Split(',').Should().BeEquivalentTo(ColonnesDeLIndex, sql);
    }

    [Fact]
    public void L_echantillonnage_du_rapport_mensuel_reste_traduisible_avec_la_lecture_par_index()
    {
        using var db = ContexteNpgsql();
        var appareils = new List<int> { 1, 2, 3 };
        var debut = new DateTime(2026, 11, 1, 1, 0, 0, DateTimeKind.Utc);
        var fin = debut.AddMonths(1);

        var sql = db.GpsPositions.AsNoTracking()
            .Where(p => appareils.Contains(p.DeviceId) &&
                        p.RecordedAt >= debut && p.RecordedAt < fin &&
                        p.RecordedAt.Minute % 3 == 0 && p.RecordedAt.Second < 10)
            .SelectIndexedColumns()
            .ToQueryString();

        ColonnesSelectionnees(sql).Split(',').Should().BeEquivalentTo(ColonnesDeLIndex, sql);
    }
}
