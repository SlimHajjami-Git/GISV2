using System.Globalization;
using System.Security.Claims;
using GisAPI.Domain.Entities;

namespace GisAPI.Diagnostics;

/// <summary>
/// Branche le journal d'erreurs sur ILogger : les LogError/LogCritical DÉJÀ écrits dans l'application
/// (contrôleurs, handlers, tâches d'arrière-plan, consommateurs RabbitMQ/Redis, ASP.NET lui-même) sont
/// enregistrés sans toucher un seul de ces fichiers. Un middleware seul n'en verrait aucun hors HTTP.
/// </summary>
[ProviderAlias("ErrorJournal")]
public sealed class ErrorJournalLoggerProvider : ILoggerProvider
{
    // Déjà couverts par RequestJournalMiddleware, avec plus de contexte ; et le journal lui-même.
    private static readonly string[] Ignored = { "GisAPI.Diagnostics.", "GisAPI.Middleware." };

    // Un avertissement sans exception est presque toujours un événement métier (purge lancée,
    // connexion refusée). Pour ces services, il signale au contraire un prestataire en panne.
    private static readonly string[] WarningCategories =
    {
        "ValhallaService", "FcmService", "GroqLlmService", "EmailService",
        "GpsTelemetryConsumer", "RedisPubSubConsumer", "DeviceEventConsumer", "RedisCacheService"
    };

    private readonly ErrorJournal _journal;
    private readonly IHttpContextAccessor _http = new HttpContextAccessor();

    public ErrorJournalLoggerProvider(ErrorJournal journal) => _journal = journal;

    public ILogger CreateLogger(string categoryName) => new JournalLogger(this, categoryName);

    public void Dispose() { }

    private sealed class JournalLogger : ILogger
    {
        private readonly ErrorJournalLoggerProvider _provider;
        private readonly string _category;
        private readonly string _shortName;
        private readonly bool _ignored, _ours, _warnings, _entityFramework;

        public JournalLogger(ErrorJournalLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
            _shortName = category[(category.LastIndexOf('.') + 1)..];
            _ignored = Ignored.Any(p => category.StartsWith(p, StringComparison.Ordinal));
            _ours = category.StartsWith("GisAPI.", StringComparison.Ordinal);
            _warnings = WarningCategories.Contains(_shortName);
            _entityFramework = category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) =>
            !_ignored && level != LogLevel.None && (level >= LogLevel.Error || (level == LogLevel.Warning && _ours));

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            if (level == LogLevel.Warning && exception == null && !_warnings) return;
            // Annulation (client parti, arrêt du pod) : pas une erreur. Un délai dépassé, si.
            if (exception is OperationCanceledException && exception.InnerException is not TimeoutException) return;

            // Journaliser ne doit jamais faire échouer ce qui journalise.
            try
            {
                var entry = Build(level, state, exception, formatter(state, exception));
                if (_entityFramework && _provider._http.HttpContext is { } http)
                {
                    // Le second signalement porte l'exception : il remplace le premier.
                    if (exception != null || !http.Items.ContainsKey(ErrorJournal.HeldSqlItem))
                        http.Items[ErrorJournal.HeldSqlItem] = entry;
                    return;
                }
                _provider._journal.Record(entry);
            }
            catch { /* best-effort */ }
        }

        private ErrorEntry Build<TState>(LogLevel level, TState state, Exception? exception, string message)
        {
            var values = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? new();
            var template = values.FirstOrDefault(v => v.Key == "{OriginalFormat}").Value?.ToString();
            var verdict = ErrorClassifier.Classify(exception, _category);
            if (_entityFramework && exception == null)
                verdict = new ErrorVerdict(SystemErrorOrigins.Database, "db_error", SystemErrorSeverities.Error);

            var context = _provider._http.HttpContext;
            var severity = level switch
            {
                LogLevel.Critical => SystemErrorSeverities.Critical,
                // EF signale toute requête SQL en échec, même quand notre code la rattrape et la journalise
                // lui-même : dans une tâche de fond, simple avertissement pour ne pas compter double.
                LogLevel.Error when _entityFramework && (context == null || verdict.Severity != SystemErrorSeverities.Critical) => SystemErrorSeverities.Warning,
                LogLevel.Error => verdict.Severity == SystemErrorSeverities.Warning ? SystemErrorSeverities.Error : verdict.Severity,
                // Un service d'infrastructure injoignable reste grave même noté « avertissement ».
                _ => verdict.Severity == SystemErrorSeverities.Critical ? SystemErrorSeverities.Critical : SystemErrorSeverities.Warning
            };

            var (component, location) = ErrorClassifier.FindSource(exception);
            if (context != null && level >= LogLevel.Error && !_entityFramework) context.Items[ErrorJournal.LoggedItem] = true;

            var details = new Dictionary<string, string?> { ["logger"] = _category };
            foreach (var (key, value) in values.Take(20))
                if (key != "{OriginalFormat}" && value != null)
                    details[key] = ErrorSanitizer.Clean(Convert.ToString(value, CultureInfo.InvariantCulture), 500);

            return new ErrorEntry
            {
                Severity = severity,
                Service = "api",
                Origin = verdict.Origin,
                Code = verdict.Code,
                Component = component ?? _shortName,
                Location = location,
                Message = ErrorSanitizer.Clean(exception == null ? message : $"{message} — {exception.GetBaseException().Message}", 2000)!,
                Detail = ErrorSanitizer.Clean(exception?.ToString(), 12000),
                HttpMethod = context?.Request.Method,
                HttpPath = ErrorSanitizer.Clean(context?.Request.Path.Value, 300),
                Page = ErrorSanitizer.PagePath(context?.Request.Headers.Referer),
                TraceId = context?.TraceIdentifier,
                CompanyId = Int("CompanyId") ?? Claim(context, "companyId"),
                UserId = Claim(context, ClaimTypes.NameIdentifier) ?? Claim(context, "sub"),
                VehicleId = Int("VehicleId"),
                DeviceId = Int("DeviceId"),
                DeviceUid = Text("DeviceUid") ?? Text("Imei"),
                Context = details
            }.WithKey(ErrorSanitizer.Normalize(template ?? message));

            object? Raw(string key) => values.FirstOrDefault(v => string.Equals(v.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            int? Int(string key) => int.TryParse(Raw(key)?.ToString(), out var i) && i > 0 ? i : null;
            string? Text(string key) => Raw(key)?.ToString();
        }
    }

    internal static int? Claim(HttpContext? context, string type) =>
        int.TryParse(context?.User.FindFirst(type)?.Value, out var id) ? id : null;
}
