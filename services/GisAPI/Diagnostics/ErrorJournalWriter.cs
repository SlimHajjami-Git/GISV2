using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace GisAPI.Diagnostics;

/// <summary>
/// Écrit le journal d'erreurs dans PostgreSQL, en arrière-plan et par lots : mille occurrences du même
/// problème dans la fenêtre font UN SEUL ordre SQL. Base injoignable : les erreurs restent en mémoire
/// (bornées) et sont écrites à son retour — c'est ainsi que la panne de la base elle-même se retrouve
/// dans le journal.
///
/// Connexion Npgsql directe et non GisDbContext : EF journaliserait son propre échec, qui reviendrait
/// ici, en boucle.
/// </summary>
public sealed class ErrorJournalWriter : BackgroundService
{
    private const int MaxPending = 500;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ErrorJournal _journal;
    private readonly ILogger<ErrorJournalWriter> _logger;
    private readonly string? _connectionString;
    private readonly Dictionary<string, ErrorEntry> _pending = new();
    private bool _missingReported;

    public ErrorJournalWriter(ErrorJournal journal, IConfiguration configuration, ILogger<ErrorJournalWriter> logger)
    {
        _journal = journal;
        _logger = logger;
        _connectionString = configuration.GetConnectionString("DefaultConnection");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = Window;
        try
        {
            while (_pending.Count > 0 || await _journal.Reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(backoff, stoppingToken);
                Drain();
                backoff = await FlushAsync(stoppingToken)
                    ? Window
                    : TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }

        // Arrêt du pod : la dernière erreur est souvent celle qui l'explique.
        using var last = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Drain();
        await FlushAsync(last.Token);
    }

    private void Drain()
    {
        while (_journal.Reader.TryRead(out var entry)) Merge(entry);
    }

    private void Merge(ErrorEntry entry)
    {
        if (_pending.TryGetValue(entry.Fingerprint, out var older)) entry.Absorb(older);
        else if (_pending.Count >= MaxPending) return;
        _pending[entry.Fingerprint] = entry;
    }

    /// <summary>false = base injoignable, à retenter ; ce qui n'est pas écrit reste en attente.</summary>
    private async Task<bool> FlushAsync(CancellationToken ct)
    {
        var dropped = _journal.TakeDropped();
        if (dropped > 0) _logger.LogWarning("Journal d'erreurs saturé : {Dropped} erreur(s) non enregistrée(s)", dropped);
        if (_pending.Count == 0) return true;

        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(ct);
            foreach (var entry in _pending.Values.ToList())
            {
                try
                {
                    await using var command = new NpgsqlCommand("SELECT record_system_error($1)", connection) { CommandTimeout = 5 };
                    command.Parameters.Add(new NpgsqlParameter
                    {
                        Value = JsonSerializer.Serialize(entry, Json),
                        NpgsqlDbType = NpgsqlDbType.Jsonb
                    });
                    await command.ExecuteNonQueryAsync(ct);
                }
                catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedFunction or PostgresErrorCodes.UndefinedTable)
                {
                    if (!_missingReported)
                        _logger.LogError("Journal d'erreurs inactif : jouez migrations/070_journal_erreurs.sql");
                    _missingReported = true;
                    _pending.Clear();
                    return true;
                }
                catch (PostgresException ex) when (!ex.IsTransient)
                {
                    // Entrée refusée par la base : la garder bloquerait toutes les suivantes.
                    _logger.LogWarning(ex, "Erreur {Code} non enregistrée dans le journal", entry.Code);
                }
                _pending.Remove(entry.Fingerprint);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Journal d'erreurs : base injoignable, {Count} problème(s) en attente ({Reason})", _pending.Count, ex.Message);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
