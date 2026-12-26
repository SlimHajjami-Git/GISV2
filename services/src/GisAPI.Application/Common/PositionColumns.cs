using GisAPI.Domain.Entities;

namespace GisAPI.Application.Common;

/// <summary>
/// Lecture des positions par l'INDEX seul, pour les rapports qui parcourent des jours ou des mois de trames.
///
/// <para>Pourquoi (rapports « très lents », 25/12/2026) : charger la ligne complète oblige PostgreSQL à
/// lire, pour CHAQUE trame, la page de la table où elle est rangée. Les trames d'un boîtier y sont
/// éparpillées entre celles de tout le parc (une page par trame, ou presque), et le disque de TN répond
/// en 20 à 28 ms par lecture aléatoire (iostat, 25/12). Mesuré sur TN, un boîtier actif et un mois par
/// l'index couvrant <c>idx_gps_positions_device_recorded_desc</c> seul : 328 pages lues, 9 s, les trames
/// d'un boîtier y étant rangées côte à côte. En ligne complète, s'y ajoute la page de table de chacune
/// des ~8 000 trames parcourues : de l'ordre de 3 minutes (estimation, non chronométrée).</para>
///
/// <para>Les champs absents de cet index restent à leur valeur par défaut (Id 0, Rpm, PowerVoltage,
/// FuelRateLPer100Km… à null) : ne l'utiliser que dans un code qui ne les lit pas.</para>
/// </summary>
public static class PositionColumns
{
    /// <summary>
    /// Ne garde que les colonnes de l'index couvrant (device_id, recorded_at + INCLUDE). À placer après
    /// Where/OrderBy, juste avant la matérialisation.
    /// </summary>
    public static IQueryable<GpsPosition> SelectIndexedColumns(this IQueryable<GpsPosition> query) =>
        query.Select(p => new GpsPosition
        {
            DeviceId = p.DeviceId,
            RecordedAt = p.RecordedAt,
            Latitude = p.Latitude,
            Longitude = p.Longitude,
            SpeedKph = p.SpeedKph,
            CourseDeg = p.CourseDeg,
            IgnitionOn = p.IgnitionOn,
            FuelRaw = p.FuelRaw,
            TemperatureC = p.TemperatureC,
            Address = p.Address,
            OdometerKm = p.OdometerKm
        });
}
