using System.Diagnostics;
using System.Security.Claims;
using System.Text.RegularExpressions;
using GisAPI.Diagnostics;
using GisAPI.Domain.Entities;

namespace GisAPI.Middleware;

/// <summary>
/// Journalise chaque requête HTTP en échec, avec l'origine probable de l'erreur (migration 070).
///
/// <para>Placé AVANT ExceptionHandlingMiddleware dans la chaîne : il voit donc le code de statut
/// définitif de toutes les réponses, y compris les refus 403 et 429 que les middlewares suivants
/// rendent sans jamais atteindre un contrôleur.</para>
///
/// <para>Chaque réponse porte l'en-tête <see cref="HeaderName"/> : c'est la référence affichée dans
/// le détail du « Journal d'erreurs » et dans les logs du pod. Ni corps ni paramètres d'adresse ne sont
/// gardés — ils contiennent des mots de passe et des jetons, et la journalisation des corps a déjà
/// saturé la production.</para>
/// </summary>
public partial class RequestJournalMiddleware
{
    public const string HeaderName = "X-Correlation-Id";

    private readonly RequestDelegate _next;
    private readonly ErrorJournal _journal;
    private readonly ILogger<RequestJournalMiddleware> _logger;

    public RequestJournalMiddleware(RequestDelegate next, ErrorJournal journal, ILogger<RequestJournalMiddleware> logger)
    {
        _next = next;
        _journal = journal;
        _logger = logger;
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]{8,64}\z")]
    private static partial Regex ValidId();

    public async Task InvokeAsync(HttpContext context)
    {
        // Référence fournie par l'appelant si elle est saine (elle finit dans les logs), sinon la nôtre.
        var supplied = context.Request.Headers[HeaderName].ToString();
        context.TraceIdentifier = ValidId().IsMatch(supplied) ? supplied : Guid.NewGuid().ToString("N")[..16];
        context.Response.Headers[HeaderName] = context.TraceIdentifier;

        var started = Stopwatch.GetTimestamp();
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            // Réponse déjà partie (flux, téléchargement) : ExceptionHandlingMiddleware n'a rien pu répondre.
            if (!context.RequestAborted.IsCancellationRequested) Record(context, started, ex, 500);
            throw;
        }

        if (context.Response.StatusCode >= 400 && !context.RequestAborted.IsCancellationRequested)
            Record(context, started, context.Items[ErrorJournal.ExceptionItem] as Exception, context.Response.StatusCode);

        // Erreur SQL avalée par un catch muet : la réponse semble bonne, mais une donnée manque.
        if (context.Items[ErrorJournal.HeldSqlItem] is ErrorEntry held
            && !context.Items.ContainsKey(ErrorJournal.ExceptionItem) && !context.Items.ContainsKey(ErrorJournal.LoggedItem))
            _journal.Record(held);
    }

    private void Record(HttpContext context, long started, Exception? exception, int status)
    {
        try
        {
            var elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var method = context.Request.Method;
            var path = ErrorSanitizer.Clean(context.Request.Path.Value, 300) ?? "";
            _logger.LogWarning("HTTP {Method} {Path} → {Status} en {ElapsedMs} ms [{TraceId}]",
                method, path, status, elapsedMs, context.TraceIdentifier);

            // 401 : jeton expiré, que le front renouvelle seul ; sans intérêt et très fréquent.
            if (status == StatusCodes.Status401Unauthorized) return;
            if (status < 500 && context.Items.ContainsKey(ErrorJournal.ExpectedRefusalItem)) return;
            // Le contrôleur a rattrapé l'erreur ET l'a déjà journalisée, avec son exception.
            if (exception == null && status >= 500 && context.Items.ContainsKey(ErrorJournal.LoggedItem)) return;

            // Le MODÈLE de route (« api/vehicles/{id} ») : /vehicles/12 et /vehicles/13 = un problème.
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            var verdict = status >= 500
                ? ErrorClassifier.Classify(exception)
                : new ErrorVerdict(SystemErrorOrigins.Request, RequestCode(status, exception), SystemErrorSeverities.Warning);
            if (status >= 500 && verdict.Severity == SystemErrorSeverities.Warning)
                verdict = verdict with { Severity = SystemErrorSeverities.Error };

            var (component, location) = ErrorClassifier.FindSource(exception);
            _journal.Record(new ErrorEntry
            {
                Severity = verdict.Severity,
                Service = "api",
                Origin = verdict.Origin,
                Code = exception == null && status >= 500 ? $"http_{status}" : verdict.Code,
                Component = component ?? route ?? "(aucune route)",
                Location = location,
                Message = ErrorSanitizer.Clean(exception?.GetBaseException().Message, 2000) ?? RequestMessage(status),
                Detail = status >= 500 ? ErrorSanitizer.Clean(exception?.ToString(), 12000) : null,
                HttpMethod = method,
                HttpPath = path,
                HttpStatus = status,
                Page = ErrorSanitizer.PagePath(context.Request.Headers.Referer),
                TraceId = context.TraceIdentifier,
                CompanyId = ErrorJournalLoggerProvider.Claim(context, "companyId"),
                UserId = ErrorJournalLoggerProvider.Claim(context, ClaimTypes.NameIdentifier) ?? ErrorJournalLoggerProvider.Claim(context, "sub"),
                Context = new() { ["route"] = route, ["duree_ms"] = elapsedMs.ToString() }
            }.WithKey($"{route ?? UnknownPath(context, path)}|{exception?.GetType().Name}"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Requête en échec non journalisée");
        }
    }

    /// <summary>
    /// Adresse inconnue : une ligne par adresse pour un utilisateur connecté (un écran appelle une route
    /// qui n'existe pas), une seule pour les anonymes (robots, qui en essaient des milliers).
    /// </summary>
    private static string? UnknownPath(HttpContext context, string path) =>
        context.User.Identity?.IsAuthenticated == true ? ErrorSanitizer.Normalize(path) : null;

    private static string RequestCode(int status, Exception? exception) =>
        exception != null && ErrorClassifier.Classify(exception) is { Origin: SystemErrorOrigins.Request } v ? v.Code : $"http_{status}";

    private static string RequestMessage(int status) => status switch
    {
        400 => "Requête refusée : données envoyées invalides",
        403 => "Accès refusé : permission ou abonnement",
        404 => "Adresse ou donnée introuvable",
        405 => "Méthode HTTP non prise en charge par cette adresse",
        409 => "Conflit avec une donnée existante",
        413 => "Fichier ou requête trop volumineux",
        415 => "Format de requête non pris en charge",
        429 => "Trop de requêtes : limite de débit atteinte",
        >= 500 => $"Erreur serveur {status} renvoyée sans exception",
        _ => $"Requête refusée ({status})"
    };
}
