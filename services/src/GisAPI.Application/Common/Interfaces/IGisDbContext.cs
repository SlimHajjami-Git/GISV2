using GisAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Common.Interfaces;

public interface IGisDbContext
{
    DbSet<SubscriptionType> SubscriptionTypes { get; }
    DbSet<Societe> Societes { get; }
    DbSet<Role> Roles { get; }
    DbSet<User> Users { get; }
    DbSet<Driver> Drivers { get; }
    DbSet<UserSettings> UserSettings { get; }
    DbSet<Vehicle> Vehicles { get; }
    DbSet<VehicleDocument> VehicleDocuments { get; }
    DbSet<GpsDevice> GpsDevices { get; }
    /// <summary>IMEI des boîtiers supprimés par l'administration (migration 057).</summary>
    DbSet<GpsDeviceBlocklistEntry> GpsDeviceBlocklist { get; }
    DbSet<GpsPosition> GpsPositions { get; }
    DbSet<BatteryStartReading> BatteryStartReadings { get; }
    DbSet<GpsAlert> GpsAlerts { get; }
    DbSet<Geofence> Geofences { get; }
    DbSet<GeofenceVehicle> GeofenceVehicles { get; }
    DbSet<GeofenceEvent> GeofenceEvents { get; }
    // Passages sur point d'intérêt : exposés pour l'inventaire « fiche boîtier
    // strictement vide » du remplacement de boîtier (poi_visits.device_id).
    DbSet<PoiVisit> PoiVisits { get; }
    DbSet<MaintenanceRecord> MaintenanceRecords { get; }
    DbSet<MaintenancePart> MaintenanceParts { get; }
    DbSet<VehicleCost> VehicleCosts { get; }
    DbSet<VehicleStop> VehicleStops { get; }
    DbSet<FuelRecord> FuelRecords { get; }
    DbSet<VehicleAssignment> VehicleAssignments { get; }
    DbSet<UserVehicle> UserVehicles { get; }
    DbSet<Supplier> Suppliers { get; }
    DbSet<SupplierService> SupplierServices { get; }
    // Calypso 7 — AccidentClaim was unified into AccidentEvent. Documents
    // and third parties are now child tables of accident_events.
    DbSet<AccidentEvent> AccidentEvents { get; }
    DbSet<AccidentEventDocument> AccidentEventDocuments { get; }
    DbSet<AccidentEventThirdParty> AccidentEventThirdParties { get; }
    DbSet<TowEvent> TowEvents { get; }
    DbSet<SubscriptionOrder> SubscriptionOrders { get; }

    // "Argus tunisien" — global (non-tenant) car market knowledge base feeding
    // the public AI assistant's buying-advisor tools.
    DbSet<CarMarketModel> CarMarketModels { get; }
    DbSet<MaintenanceTemplate> MaintenanceTemplates { get; }
    DbSet<VehicleMaintenanceSchedule> VehicleMaintenanceSchedules { get; }
    DbSet<MaintenanceLog> MaintenanceLogs { get; }
    DbSet<MaintenanceTemplatePart> MaintenanceTemplateParts { get; }
    DbSet<MaintenanceNotification> MaintenanceNotifications { get; }
    DbSet<MaintenanceAlertSettings> MaintenanceAlertSettings { get; }
    
    // Fleet Management
    DbSet<Department> Departments { get; }
    DbSet<FuelType> FuelTypes { get; }
    DbSet<FuelPricing> FuelPricings { get; }
    DbSet<FuelEntry> FuelEntries { get; }
    DbSet<VehicleLoadPeriod> VehicleLoadPeriods { get; }
    DbSet<SpeedLimitAlert> SpeedLimitAlerts { get; }
    // Échéancier d'acquisition persisté (apport, mensualités, achat) — migration 044
    DbSet<AcquisitionPayment> AcquisitionPayments { get; }

    // Brands & Models
    DbSet<Brand> Brands { get; }
    DbSet<VehicleModel> VehicleModels { get; }
    DbSet<PartCategory> PartCategories { get; }
    DbSet<VehiclePart> VehicleParts { get; }
    DbSet<PartPricing> PartPricings { get; }
    
    // Repairs
    DbSet<Repair> Repairs { get; }
    DbSet<RepairPart> RepairParts { get; }
    
    // Notifications
    DbSet<Notification> Notifications { get; }
    DbSet<UserDeviceToken> UserDeviceTokens { get; }

    // Tours
    DbSet<Tour> Tours { get; }
    DbSet<TourWaypoint> TourWaypoints { get; }
    DbSet<TourPause> TourPauses { get; }
    DbSet<DriverAppPosition> DriverAppPositions { get; }

    // Trips
    DbSet<Trip> Trips { get; }

    // Chat
    DbSet<ChatMessage> ChatMessages { get; }
    DbSet<AiChatMessage> AiChatMessages { get; }

    // Device Events
    DbSet<DeviceEvent> DeviceEvents { get; }

    // Device Commands (GO / STOP / CONFN config sent over TCP via Rust)
    DbSet<DeviceCommand> DeviceCommands { get; }

    // Auth
    DbSet<RefreshToken> RefreshTokens { get; }
    DbSet<ApiToken> ApiTokens { get; }
    DbSet<ApiKey> ApiKeys { get; }   // clés d'automatisation (migration 069)
    DbSet<OnlinePayment> OnlinePayments { get; }
    DbSet<SubscriptionMessage> SubscriptionMessages { get; }
    DbSet<SystemError> SystemErrors { get; }   // journal d'erreurs (migration 070)

    // Reservations / Emprunts
    DbSet<Reservation> Reservations { get; }
    DbSet<Contract> Contracts { get; }

    // Alert Emails
    DbSet<AlertEmail> AlertEmails { get; }

    // Invoice scan quota (one row per successful AI scan)
    DbSet<InvoiceScanLog> InvoiceScanLogs { get; }

    // Crédit IA mensuel (migration 052) : un appel à l'IA réussi, hors scan de facture
    DbSet<AiUsageLog> AiUsageLogs { get; }

    // Audit log (login / logout / activity history)
    DbSet<AuditLog> AuditLogs { get; }

    /// <summary>
    /// Underlying database facade — exposed so MediatR handlers can run
    /// raw SQL (<c>Database.SqlQueryRaw&lt;T&gt;</c>) for queries the
    /// LINQ provider can't express efficiently, e.g. <c>DISTINCT ON</c>
    /// in Postgres. Same surface as <c>DbContext.Database</c>; do not
    /// abuse it — prefer LINQ when it's expressive enough.
    /// </summary>
    Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database { get; }

    /// <summary>
    /// Modèle EF : noms réels de tables et de colonnes, pour le SQL écrit à la main qui doit
    /// tourner sur PostgreSQL (prod) comme sur SQLite (tests) — suppression par lots (09/10/2026).
    /// </summary>
    Microsoft.EntityFrameworkCore.Metadata.IModel Model { get; }

    /// <summary>
    /// Suivi des entités — exposé pour qu'un handler puisse abandonner ses
    /// modifications en attente après un conflit (ex. deux requêtes qui génèrent
    /// le même échéancier d'acquisition en même temps). Même surface que
    /// <c>DbContext.ChangeTracker</c> ; à n'utiliser que pour ça.
    /// </summary>
    Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker ChangeTracker { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);
}



