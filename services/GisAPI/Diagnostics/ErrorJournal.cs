using System.Threading.Channels;

namespace GisAPI.Diagnostics;

/// <summary>
/// File d'attente en mémoire du journal d'erreurs. <see cref="Record"/> ne bloque jamais et ne lève
/// jamais : une requête en échec n'attend pas la base, surtout quand c'est la base qui est en panne.
/// Pleine, elle abandonne les nouvelles erreurs et les compte.
/// </summary>
public sealed class ErrorJournal
{
    /// <summary>Marque (HttpContext.Items) : l'erreur de cette requête a déjà été journalisée.</summary>
    public const string LoggedItem = "ErrorJournal.Logged";

    /// <summary>
    /// Erreur SQL signalée par EF pendant la requête, en attente : EF la signale jusqu'à deux fois avant
    /// que l'exception n'atteigne notre code. RequestJournalMiddleware ne l'enregistre que si personne
    /// d'autre ne l'a fait (exception avalée sans un mot) — sinon une panne donnait trois lignes.
    /// </summary>
    public const string HeldSqlItem = "ErrorJournal.HeldSql";

    /// <summary>Exception de la requête, posée par ExceptionHandlingMiddleware pour RequestJournalMiddleware.</summary>
    public const string ExceptionItem = "ErrorJournal.Exception";

    /// <summary>
    /// Refus voulu par l'offre du client (module hors abonnement, abonnement expiré, crédit IA épuisé) :
    /// l'application fonctionne comme prévu, rien à corriger, donc rien à journaliser.
    /// </summary>
    public const string ExpectedRefusalItem = "ErrorJournal.ExpectedRefusal";

    private readonly Channel<ErrorEntry> _queue;
    private long _dropped;

    public ErrorJournal(int capacity = 2000)
    {
        _queue = Channel.CreateBounded<ErrorEntry>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
    }

    public ChannelReader<ErrorEntry> Reader => _queue.Reader;

    public void Record(ErrorEntry entry) => _queue.Writer.TryWrite(entry);

    /// <summary>Erreurs abandonnées depuis le dernier appel.</summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
}
