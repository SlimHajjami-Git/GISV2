namespace GisAPI.Domain.Entities;

/// <summary>
/// Un PROBLÈME du journal d'erreurs (migration 070) : une ligne par problème distinct, dont les
/// répétitions incrémentent <see cref="Occurrences"/>. Écrite uniquement par la fonction SQL
/// record_system_error, commune à l'API et à l'ingestion Rust ; l'API ne fait que lire et résoudre.
/// Journal technique réservé à l'administrateur système : pas de filtre par société.
/// </summary>
public class SystemError
{
    public long Id { get; set; }
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Empreinte sans le boîtier : dit combien de boîtiers partagent le même problème.</summary>
    public string GroupKey { get; set; } = string.Empty;

    /// <summary>critical | error | warning</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>Qui a constaté l'erreur : api | ingest | frontend.</summary>
    public string Service { get; set; } = string.Empty;

    /// <summary>D'où elle vient : voir <see cref="SystemErrorOrigins"/>.</summary>
    public string Origin { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;
    public string? Component { get; set; }

    /// <summary>Fichier et ligne du code en cause.</summary>
    public string? Location { get; set; }

    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public string? HttpMethod { get; set; }
    public string? HttpPath { get; set; }
    public int? HttpStatus { get; set; }

    /// <summary>Écran où se trouvait l'utilisateur.</summary>
    public string? Page { get; set; }

    /// <summary>Les 10 dernières références de requête (en-tête X-Correlation-Id), la plus récente en tête.</summary>
    public List<string> TraceIds { get; set; } = new();

    public int? CompanyId { get; set; }
    public int? UserId { get; set; }
    public int? VehicleId { get; set; }
    public int? DeviceId { get; set; }
    public string? DeviceUid { get; set; }
    public string? Mat { get; set; }

    /// <summary>JSON : trame brute, protocole, valeurs du message…</summary>
    public string? Context { get; set; }

    public long Occurrences { get; set; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public int? ResolvedByUserId { get; set; }

    /// <summary>Combien de fois le problème est revenu après avoir été marqué résolu.</summary>
    public int ReopenedCount { get; set; }
}

/// <summary>Valeurs de severity : contrat avec la migration 070 et gps-ingest-rust/src/error_journal.rs.</summary>
public static class SystemErrorSeverities
{
    public const string Critical = "critical";
    public const string Error = "error";
    public const string Warning = "warning";
}

/// <summary>Valeurs de origin : contrat avec gps-ingest-rust/src/error_journal.rs et l'écran /admin/errors.</summary>
public static class SystemErrorOrigins
{
    public const string Device = "device";
    public const string Api = "api";
    public const string Ingest = "ingest";
    public const string Frontend = "frontend";
    public const string Database = "database";
    public const string RabbitMq = "rabbitmq";
    public const string Redis = "redis";
    public const string External = "external";
    public const string Network = "network";
    /// <summary>Requête refusée : saisie, droits, adresse inconnue.</summary>
    public const string Request = "request";
}
