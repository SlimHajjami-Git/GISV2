using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace GisAPI.Diagnostics;

/// <summary>
/// Une erreur à journaliser. Les noms JSON sont le CONTRAT de la fonction SQL record_system_error
/// (migration 070), partagé avec gps-ingest-rust/src/error_journal.rs.
/// </summary>
public sealed class ErrorEntry
{
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; private set; } = "";
    [JsonPropertyName("group_key")] public string GroupKey { get; private set; } = "";
    [JsonPropertyName("severity")] public required string Severity { get; init; }
    [JsonPropertyName("service")] public required string Service { get; init; }
    [JsonPropertyName("origin")] public required string Origin { get; init; }
    [JsonPropertyName("code")] public required string Code { get; init; }
    [JsonPropertyName("component")] public string? Component { get; init; }
    [JsonPropertyName("location")] public string? Location { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    [JsonPropertyName("http_method")] public string? HttpMethod { get; init; }
    [JsonPropertyName("http_path")] public string? HttpPath { get; init; }
    [JsonPropertyName("http_status")] public int? HttpStatus { get; init; }
    [JsonPropertyName("page")] public string? Page { get; init; }
    [JsonPropertyName("trace_id")] public string? TraceId { get; init; }
    [JsonPropertyName("company_id")] public int? CompanyId { get; init; }
    [JsonPropertyName("user_id")] public int? UserId { get; init; }
    [JsonPropertyName("vehicle_id")] public int? VehicleId { get; init; }
    [JsonPropertyName("device_id")] public int? DeviceId { get; init; }
    [JsonPropertyName("device_uid")] public string? DeviceUid { get; init; }
    [JsonPropertyName("context")] public Dictionary<string, string?>? Context { get; init; }
    [JsonPropertyName("occurrences")] public long Occurrences { get; private set; } = 1;
    [JsonPropertyName("first_seen_at")] public DateTimeOffset FirstSeenAt { get; private set; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("last_seen_at")] public DateTimeOffset LastSeenAt { get; private set; } = DateTimeOffset.UtcNow;

    // Le serveur accepte n'importe quel mot comme méthode HTTP : inventée, elle créerait une ligne par mot.
    private static readonly HashSet<string> KnownMethods = new() { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    /// <summary>
    /// Ce qui distingue deux problèmes : JAMAIS une valeur variable (identifiant, montant, date),
    /// sinon chaque occurrence créerait sa ligne.
    /// </summary>
    public ErrorEntry WithKey(string discriminant)
    {
        var method = HttpMethod == null || KnownMethods.Contains(HttpMethod) ? HttpMethod : "?";
        var group = $"{Service}|{Origin}|{Code}|{Component}|{method}|{HttpStatus}|{discriminant}";
        GroupKey = Hash(group);
        Fingerprint = Hash($"{group}|{DeviceId}|{DeviceUid}");
        return this;
    }

    public ErrorEntry SeenAt(DateTimeOffset at)
    {
        FirstSeenAt = LastSeenAt = at;
        return this;
    }

    /// <summary>Absorbe une occurrence plus ancienne du même problème : le détail récent est gardé.</summary>
    public void Absorb(ErrorEntry older)
    {
        Occurrences += older.Occurrences;
        if (older.FirstSeenAt < FirstSeenAt) FirstSeenAt = older.FirstSeenAt;
        if (older.LastSeenAt > LastSeenAt) LastSeenAt = older.LastSeenAt;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..40].ToLowerInvariant();
}
