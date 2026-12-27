using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using FluentValidation;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using Npgsql;

namespace GisAPI.Diagnostics;

/// <summary>Verdict : d'où vient l'erreur, sous quel code, et si elle paralyse le service.</summary>
public readonly record struct ErrorVerdict(string Origin, string Code, string Severity);

/// <summary>
/// Dit d'où vient une erreur — la question que l'on se pose en premier : notre code, la base,
/// RabbitMQ, Redis, l'ingestion, un prestataire, ou la saisie de l'utilisateur ?
/// </summary>
public static partial class ErrorClassifier
{
    // Une exception réseau ne dit pas QUI ne répond pas ; le service qui l'a journalisée, si.
    private static readonly (string Part, string Origin, string Code)[] Callees =
    {
        ("RustCommandPusher", SystemErrorOrigins.Ingest, "ingest_unreachable"),
        ("Groq", SystemErrorOrigins.External, "groq"),
        ("Assistant", SystemErrorOrigins.External, "groq"),
        ("AiChat", SystemErrorOrigins.External, "groq"),
        ("InvoiceExtraction", SystemErrorOrigins.External, "groq"),
        ("Valhalla", SystemErrorOrigins.External, "valhalla"),
        ("Routing", SystemErrorOrigins.External, "valhalla"),
        ("Email", SystemErrorOrigins.External, "smtp"),
        ("Fcm", SystemErrorOrigins.External, "firebase"),
        ("Redis", SystemErrorOrigins.Redis, "redis_unavailable"),
        ("OnlinePayment", SystemErrorOrigins.External, "clictopay"),
    };

    public static ErrorVerdict Classify(Exception? exception, string? category = null)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            var known = ClassifyOne(e, category);
            if (known != null) return known.Value;
        }

        if (exception == null && Callee(category) is { } callee)
            return new(callee.Origin, callee.Code, SystemErrorSeverities.Error);

        return new(SystemErrorOrigins.Api, exception?.GetType().Name ?? "logged_error", SystemErrorSeverities.Error);
    }

    private static ErrorVerdict? ClassifyOne(Exception e, string? category)
    {
        const string critical = SystemErrorSeverities.Critical, error = SystemErrorSeverities.Error,
            warning = SystemErrorSeverities.Warning;

        switch (e)
        {
            case PostgresException pg:
                return pg.SqlState switch
                {
                    // Colonne, table ou fonction absente : la migration SQL n'a pas été jouée avant le pod.
                    PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedTable
                        or PostgresErrorCodes.UndefinedFunction => new(SystemErrorOrigins.Database, "schema_mismatch", critical),
                    PostgresErrorCodes.TooManyConnections => new(SystemErrorOrigins.Database, "too_many_connections", critical),
                    PostgresErrorCodes.DiskFull or PostgresErrorCodes.OutOfMemory => new(SystemErrorOrigins.Database, "resources_exhausted", critical),
                    PostgresErrorCodes.QueryCanceled => new(SystemErrorOrigins.Database, "db_timeout", error),
                    PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure => new(SystemErrorOrigins.Database, "db_deadlock", error),
                    { } s when s.StartsWith("28") => new(SystemErrorOrigins.Database, "db_authentication", critical),
                    { } s when s.StartsWith("57P") || s.StartsWith("08") => new(SystemErrorOrigins.Database, "db_unreachable", critical),
                    // Contrainte violée, valeur trop longue : la base a raison, c'est notre code qui a écrit faux.
                    { } s when s.StartsWith("23") || s.StartsWith("22") => new(SystemErrorOrigins.Api, "db_constraint", error),
                    _ => new(SystemErrorOrigins.Database, "db_error", error)
                };
            case NpgsqlException npg when HasInner<TimeoutException>(npg):
                return new(SystemErrorOrigins.Database, "db_timeout", error);
            case NpgsqlException:
                return new(SystemErrorOrigins.Database, "db_unreachable", critical);
            case ValidationException:
                return new(SystemErrorOrigins.Request, "validation", warning);
            case NotFoundException:
                return new(SystemErrorOrigins.Request, "not_found", warning);
            case ForbiddenAccessException:
                return new(SystemErrorOrigins.Request, "forbidden", warning);
            case ConflictException:
                return new(SystemErrorOrigins.Request, "conflict", warning);
            case DomainException:
                return new(SystemErrorOrigins.Request, "business_rule", warning);
            case OutOfMemoryException:
                return new(SystemErrorOrigins.Api, "out_of_memory", critical);
        }

        // Nos consommateurs abandonnent après dix essais avec une Exception nue : le temps réel est arrêté
        // jusqu'au redémarrage de l'API, et la cause est bien RabbitMQ.
        if (e.GetType() == typeof(Exception) && e.Message.Contains("connect to RabbitMQ", StringComparison.OrdinalIgnoreCase))
            return new(SystemErrorOrigins.RabbitMq, "rabbitmq_unreachable", critical);

        var ns = e.GetType().Namespace ?? "";
        if (ns.StartsWith("RabbitMQ.Client")) return new(SystemErrorOrigins.RabbitMq, "rabbitmq_unreachable", critical);
        if (ns.StartsWith("StackExchange.Redis")) return new(SystemErrorOrigins.Redis, "redis_unreachable", error);
        if (ns.StartsWith("MailKit") || ns.StartsWith("System.Net.Mail")) return new(SystemErrorOrigins.External, "smtp", error);
        if (ns.StartsWith("Firebase") || ns.StartsWith("Google.Apis")) return new(SystemErrorOrigins.External, "firebase", error);

        if (e is HttpRequestException or SocketException || (e is OperationCanceledException && HasInner<TimeoutException>(e)))
        {
            // La cause profonde (Npgsql, RabbitMQ) prime si l'exception réseau l'enveloppe.
            var callee = Callee(category);
            return callee is { } c
                ? new(c.Origin, c.Code, error)
                : new(SystemErrorOrigins.External, "http_call_failed", error);
        }
        return null;
    }

    private static (string Origin, string Code)? Callee(string? category)
    {
        if (category == null) return null;
        var name = category[(category.LastIndexOf('.') + 1)..];
        foreach (var (part, origin, code) in Callees)
            if (name.Contains(part, StringComparison.Ordinal)) return (origin, code);
        return null;
    }

    private static bool HasInner<T>(Exception e) where T : Exception
    {
        for (var i = e.InnerException; i != null; i = i.InnerException)
            if (i is T) return true;
        return false;
    }

    [GeneratedRegex(@"^<(?<m>[^>]+)>")]
    private static partial Regex GeneratedName();

    /// <summary>
    /// Le premier endroit de NOTRE code dans la pile : classe.méthode, et fichier:ligne. C'est là
    /// qu'on regarde, pas dans les dix niveaux d'EF Core au-dessus.
    /// </summary>
    public static (string? Component, string? Location) FindSource(Exception? exception)
    {
        // La plus profonde qui a une trame à nous : l'enveloppe ne dit que où l'on a rattrapé.
        (string?, string?) found = (null, null);
        for (var e = exception; e != null; e = e.InnerException)
        {
            foreach (var frame in new StackTrace(e, true).GetFrames())
            {
                var method = frame.GetMethod();
                var type = method?.DeclaringType;
                if (type?.FullName?.StartsWith("GisAPI.", StringComparison.Ordinal) != true) continue;
                if (type.FullName.StartsWith("GisAPI.Middleware.") || type.FullName.StartsWith("GisAPI.Application.Common.Behaviours.")) continue;

                // Méthode async ou lambda : le compilateur range « Handle » dans un type « <Handle>d__5 ».
                var name = method!.Name;
                while (type.DeclaringType != null && GeneratedName().Match(type.Name) is { Success: true } m)
                {
                    name = m.Groups["m"].Value;
                    type = type.DeclaringType;
                }
                if (type.Name.StartsWith('<') && type.DeclaringType != null) type = type.DeclaringType;
                if (GeneratedName().Match(name) is { Success: true } g) name = g.Groups["m"].Value;

                var file = frame.GetFileName();
                found = ($"{type.Name}.{name}", file == null ? null : $"{Path.GetFileName(file.Replace('\\', '/'))}:{frame.GetFileLineNumber()}");
                break;
            }
        }
        return found;
    }
}
