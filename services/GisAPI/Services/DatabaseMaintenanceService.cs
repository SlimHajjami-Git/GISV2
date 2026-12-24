using System.Diagnostics;
using GisAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GisAPI.Services;

public record BackupInfo(string Name, long SizeBytes, DateTime CreatedAt, bool Auto);
public record PurgeTable(string Table, string DateColumn, string Label);
public record PurgePreviewRow(string Table, string Label, long RowsToDelete, long TotalRows);

/// <summary>
/// Sauvegardes pg_dump + purge de l'historique ancien. Réservé sys_admin
/// (contrôleur sous /api/admin/*, verrouillé par PermissionMiddleware).
///
/// Sécurité :
/// - pg_dump/psql tournent dans le pod API (postgresql-client ajouté à l'image),
///   contre le service postgres via la chaîne de connexion EF ;
/// - les backups sont écrits dans BackupDir (volume monté), noms validés pour
///   empêcher tout path traversal ;
/// - la purge ne touche QUE des tables d'historique explicitement listées, avec
///   une borne temporelle, par lots, et crée TOUJOURS un backup avant de
///   supprimer.
/// </summary>
public class DatabaseMaintenanceService
{
    // Seules ces tables sont purgeables — jamais l'opérationnel (véhicules,
    // sociétés, abonnements, utilisateurs, dépenses…).
    public static readonly PurgeTable[] PurgeableTables =
    {
        new("gps_positions",   "recorded_at", "Positions GPS"),
        new("gps_alerts",      "timestamp",   "Alertes GPS"),
        new("frame_debug_log", "created_at",  "Journal des trames"),
        new("geofence_events", "timestamp",   "Événements de zones"),
        new("device_events",   "created_at",  "Événements boîtiers"),
        new("vehicle_stops",   "created_at",  "Arrêts véhicules"),
        new("system_errors",   "last_seen_at", "Journal d'erreurs"),
    };

    private readonly GisDbContext _context;
    private readonly ILogger<DatabaseMaintenanceService> _logger;
    private readonly string _backupDir;
    private readonly string _rawConn;

    public DatabaseMaintenanceService(GisDbContext context, IConfiguration config, ILogger<DatabaseMaintenanceService> logger)
    {
        _context = context;
        _logger = logger;
        _backupDir = config["Backup:Directory"] ?? "/backups";
        // IMPORTANT : lire la chaîne depuis la CONFIG, pas depuis
        // context.Database.GetConnectionString() — Npgsql retire le mot de passe
        // de la chaîne active (Persist Security Info=false par défaut), ce qui
        // faisait échouer pg_dump/psql (« no password supplied »).
        _rawConn = config.GetConnectionString("DefaultConnection")
                   ?? context.Database.GetConnectionString()
                   ?? "";
    }

    /// <summary>Chaîne de connexion COMPLÈTE (mot de passe inclus). Repli sur la
    /// variable d'env POSTGRES_PASSWORD si la chaîne n'en contient pas.</summary>
    private NpgsqlConnectionStringBuilder Conn()
    {
        var b = new NpgsqlConnectionStringBuilder(_rawConn);
        if (string.IsNullOrEmpty(b.Password))
        {
            var envPw = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD");
            if (!string.IsNullOrEmpty(envPw)) b.Password = envPw;
        }
        return b;
    }

    // ─────────────────── Sauvegardes ───────────────────

    public IReadOnlyList<BackupInfo> ListBackups()
    {
        if (!Directory.Exists(_backupDir)) return Array.Empty<BackupInfo>();
        return new DirectoryInfo(_backupDir).GetFiles("*.dump")
            .OrderByDescending(f => f.CreationTimeUtc)
            .Select(f => new BackupInfo(f.Name, f.Length, f.CreationTimeUtc,
                f.Name.StartsWith("auto_", StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>Crée un backup pg_dump -Fc. prefix "manual" ou "presuppr".</summary>
    public async Task<BackupInfo> CreateBackupAsync(string prefix, CancellationToken ct)
    {
        Directory.CreateDirectory(_backupDir);
        var c = Conn();
        // Horodatage passé en paramètre serveur (Date.Now interdit ici serait
        // dans un workflow ; ici c'est du runtime normal, UtcNow est OK).
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var safePrefix = new string(prefix.Where(char.IsLetterOrDigit).ToArray());
        var name = $"{safePrefix}_{stamp}.dump";
        var path = Path.Combine(_backupDir, name);
        // On écrit d'abord dans un temporaire (préfixé d'un point, suffixé
        // .part) : il n'est visible ni dans la liste des sauvegardes ni dans
        // les globs de rotation du CronJob, et il est publié par un rename
        // atomique une fois le dump VALIDÉ. Un fichier partiel ne peut donc
        // jamais être pris pour une sauvegarde exploitable.
        var tmpPath = Path.Combine(_backupDir, $".{safePrefix}_{stamp}.part");

        var psi = new ProcessStartInfo("pg_dump")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-Fc");                 // format custom (compressé, restaurable)
        // zstd:9 : ~16 % plus petit que le gzip:6 par défaut, et plus rapide.
        // NE JAMAIS descendre à zstd:3 (mesuré +2,8 % sur ce schéma).
        psi.ArgumentList.Add("--compress=zstd:9");
        psi.ArgumentList.Add("-h"); psi.ArgumentList.Add(c.Host ?? "postgres");
        psi.ArgumentList.Add("-p"); psi.ArgumentList.Add((c.Port == 0 ? 5432 : c.Port).ToString());
        psi.ArgumentList.Add("-U"); psi.ArgumentList.Add(c.Username ?? "postgres");
        psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(c.Database ?? "gis_v2");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(tmpPath);
        psi.Environment["PGPASSWORD"] = c.Password ?? "";

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("pg_dump introuvable dans l'image.");
        try
        {
            var stderr = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"pg_dump a échoué (code {p.ExitCode}) : {stderr}");

            // Une sauvegarde non relisible ne vaut rien : on le vérifie ici
            // plutôt que le jour où on en a besoin.
            await ValidateDumpAsync(tmpPath, c, ct);

            File.Move(tmpPath, path);
        }
        catch
        {
            // Couvre AUSSI l'annulation de la requête HTTP (onglet fermé,
            // timeout de proxy) : sans ce bloc, WaitForExitAsync(ct) levait
            // avant tout nettoyage et laissait un pg_dump orphelin de ~2 Go
            // sur le disque à chaque annulation.
            try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } } catch { /* best effort */ }
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* best effort */ }
            throw;
        }

        var fi = new FileInfo(path);
        _logger.LogInformation("Backup créé : {Name} ({Size} octets)", name, fi.Length);
        return new BackupInfo(name, fi.Length, fi.CreationTimeUtc, safePrefix.StartsWith("auto"));
    }

    /// <summary>
    /// Vérifie qu'un dump est relisible en listant sa table des matières
    /// (pg_restore -l). Lève si le fichier est tronqué ou corrompu.
    /// </summary>
    private static async Task ValidateDumpAsync(string dumpPath, NpgsqlConnectionStringBuilder c, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("pg_restore")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add(dumpPath);
        psi.Environment["PGPASSWORD"] = c.Password ?? "";

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("pg_restore introuvable dans l'image.");
        _ = await p.StandardOutput.ReadToEndAsync(ct);
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"Sauvegarde illisible, elle a été supprimée (pg_restore -l code {p.ExitCode}) : {stderr}");
    }

    /// <summary>Résout un nom de backup en chemin sûr (anti path-traversal).</summary>
    public string? ResolveBackupPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..") ||
            name.Contains('/') || name.Contains('\\') || !name.EndsWith(".dump"))
            return null;
        var path = Path.Combine(_backupDir, name);
        return File.Exists(path) ? path : null;
    }

    public bool DeleteBackup(string name)
    {
        var path = ResolveBackupPath(name);
        if (path == null) return false;
        File.Delete(path);
        return true;
    }

    // ─────────────────── Stockage ───────────────────

    public record StorageInfo(long DbSizeBytes, long BackupsBytes, long DiskTotalBytes, long DiskFreeBytes);

    /// <summary>Taille de la base (pg_database_size), poids cumulé des backups,
    /// et capacité/espace libre du disque portant le volume /backups.</summary>
    public async Task<StorageInfo> GetStorageAsync(CancellationToken ct)
    {
        long dbSize = 0;
        try { dbSize = await ScalarAsync("SELECT pg_database_size(current_database())", null, ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "pg_database_size indisponible"); }

        long backups = 0;
        if (Directory.Exists(_backupDir))
            backups = new DirectoryInfo(_backupDir).GetFiles("*.dump").Sum(f => f.Length);

        long total = 0, free = 0;
        try
        {
            Directory.CreateDirectory(_backupDir);
            var di = new DriveInfo(_backupDir);
            total = di.TotalSize;
            free = di.AvailableFreeSpace;
        }
        catch (Exception ex) { _logger.LogWarning(ex, "DriveInfo indisponible pour {Dir}", _backupDir); }

        return new StorageInfo(dbSize, backups, total, free);
    }

    // ─────────────────── Purge ───────────────────

    public async Task<IReadOnlyList<PurgePreviewRow>> PreviewPurgeAsync(int months, IEnumerable<string> tables, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddMonths(-months);
        var selected = PurgeableTables.Where(t => tables.Contains(t.Table)).ToList();
        var rows = new List<PurgePreviewRow>();
        foreach (var t in selected)
        {
            try
            {
                var toDelete = await ScalarAsync(
                    $"SELECT COUNT(*) FROM {t.Table} WHERE {t.DateColumn} < @cutoff", cutoff, ct);
                var total = await ScalarAsync($"SELECT COUNT(*) FROM {t.Table}", null, ct);
                rows.Add(new PurgePreviewRow(t.Table, t.Label, toDelete, total));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Preview purge échoué pour {Table}", t.Table);
            }
        }
        return rows;
    }

    /// <summary>Purge par lots. Retourne le total de lignes supprimées par table.</summary>
    public async Task<Dictionary<string, long>> PurgeAsync(int months, IEnumerable<string> tables, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddMonths(-months);
        var selected = PurgeableTables.Where(t => tables.Contains(t.Table)).ToList();
        var deleted = new Dictionary<string, long>();
        const int batch = 50_000;

        foreach (var t in selected)
        {
            long total = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // ctid IN (...) : suppression par lots, évite un lock long et
                    // le bloat d'un DELETE massif unique.
                    var affected = await _context.Database.ExecuteSqlRawAsync(
                        $@"DELETE FROM {t.Table} WHERE ctid IN (
                             SELECT ctid FROM {t.Table} WHERE {t.DateColumn} < {{0}} LIMIT {batch})",
                        new object[] { cutoff }, ct);
                    total += affected;
                    if (affected < batch) break;
                }
                deleted[t.Table] = total;
                _logger.LogWarning("PURGE {Table} : {Rows} lignes < {Cutoff:yyyy-MM-dd} supprimées", t.Table, total, cutoff);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PURGE {Table} échouée après {Rows} lignes", t.Table, total);
                deleted[t.Table] = total;
            }
        }
        return deleted;
    }

    private async Task<long> ScalarAsync(string sql, DateTime? cutoff, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(Conn().ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (cutoff.HasValue) cmd.Parameters.AddWithValue("cutoff", cutoff.Value);
        var r = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(r);
    }
}
