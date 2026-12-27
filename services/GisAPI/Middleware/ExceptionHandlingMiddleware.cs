using System.Net;
using System.Text.Json;
using FluentValidation;
using GisAPI.Application.Features.AiCredits;
using GisAPI.Diagnostics;
using GisAPI.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GisAPI.Middleware;

public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Le navigateur a quitté la page ou annulé l'appel : personne n'attend la réponse, et ce
            // n'est pas une erreur du serveur (elle sortait en 500 dans les logs).
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        catch (Exception ex)
        {
            // Réponse déjà partie : son statut ne se change plus. On rend l'exception d'origine, que
            // « The response has already started » masquait.
            if (context.Response.HasStarted) throw;
            context.Items[ErrorJournal.ExceptionItem] = ex;
            await HandleExceptionAsync(context, ex);
        }
    }

    /// <summary>
    /// Contraintes d'unicité de la base traduites en phrase utile. Une contrainte absente
    /// de cette table reste un doublon : message générique, mais jamais un 500.
    /// </summary>
    private static readonly Dictionary<string, string> MessagesParContrainte = new()
    {
        ["idx_users_email"] = "Cet email est déjà utilisé",
        // Migration 062 : deux créations simultanées de la même plaque (double clic, n°16).
        ["ux_vehicles_societe_plaque"] = "Ce matricule est déjà utilisé par un autre véhicule de la société."
    };

    /// <summary>Message d'un doublon PostgreSQL (23505), ou null si ce n'en est pas un.</summary>
    public static string? MessageDeDoublon(Exception exception)
    {
        for (Exception? e = exception; e != null; e = e.InnerException)
        {
            if (e is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation)
                return MessagesParContrainte.TryGetValue(pg.ConstraintName ?? string.Empty, out var m)
                    ? m
                    : "Cette valeur est déjà utilisée";
        }
        return null;
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        // Crédit IA refusé (22/09/2026) : ni une erreur ni un simple 400. L'écran lit le
        // code (AI_CREDIT_DISABLED / AI_CREDIT_EXHAUSTED), affiche le message et redessine sa
        // barre avec le crédit joint — contrat { code, message, credit } en 403 ou 429.
        // Journalisé en Information : un crédit épuisé est un fonctionnement normal.
        if (exception is AiCreditException aiCredit)
        {
            _logger.LogInformation("Crédit IA refusé ({Code}) : {Message}", aiCredit.Code, aiCredit.Message);
            context.Response.ContentType = "application/json";
            context.Items[ErrorJournal.ExpectedRefusalItem] = true;
            context.Response.StatusCode = aiCredit.StatusCode;
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                code = aiCredit.Code,
                message = aiCredit.Message,
                credit = aiCredit.Credit
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return;
        }

        // Doublon refusé par la base (23505). Les handlers contrôlent en amont ; ceci
        // rattrape la course entre deux enregistrements simultanés et tout chemin qui
        // aurait oublié le contrôle. Sans cela l'utilisateur lisait « An unexpected error
        // occurred » là où il avait seulement saisi une valeur déjà prise (HERTZ, 03/10/2026).
        var doublon = exception is DbUpdateException ? MessageDeDoublon(exception) : null;
        if (doublon != null)
        {
            _logger.LogWarning(exception, "Doublon refusé par la base : {Message}", doublon);
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                status = HttpStatusCode.Conflict,
                message = doublon,
                errors = (object?)null
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return;
        }

        var (statusCode, message, errors) = exception switch
        {
            // Le premier message de la règle violée (en français) : les écrans l'affichent tel quel,
            // « Validation failed » ne disait rien à l'utilisateur.
            ValidationException validationEx => (
                HttpStatusCode.BadRequest,
                validationEx.Errors.FirstOrDefault()?.ErrorMessage ?? "Saisie invalide.",
                validationEx.Errors.Select(e => new { e.PropertyName, e.ErrorMessage })
            ),
            NotFoundException notFoundEx => (
                HttpStatusCode.NotFound,
                notFoundEx.Message,
                (object?)null
            ),
            ForbiddenAccessException forbiddenEx => (
                HttpStatusCode.Forbidden,
                forbiddenEx.Message,
                (object?)null
            ),
            ConflictException conflictEx => (
                HttpStatusCode.Conflict,
                conflictEx.Message,
                (object?)null
            ),
            DomainException domainEx => (
                HttpStatusCode.BadRequest,
                domainEx.Message,
                (object?)null
            ),
            _ => (
                HttpStatusCode.InternalServerError,
                "An unexpected error occurred",
                (object?)null
            )
        };

        // Seule une vraie panne est une erreur : une saisie refusée (400), une donnée absente (404) ou un
        // droit manquant (403) sont des réponses normales, qui noyaient les 500 dans les logs.
        var level = (int)statusCode >= 500 ? LogLevel.Error : LogLevel.Warning;
        _logger.Log(level, exception, "Exception occurred: {Message} [{TraceId}]", exception.Message, context.TraceIdentifier);

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;

        var response = new
        {
            status = statusCode,
            message,
            errors,
            // Référence affichée dans le détail du « Journal d'erreurs » et dans les logs.
            traceId = context.TraceIdentifier
        };

        await context.Response.WriteAsync(JsonSerializer.Serialize(response, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));
    }
}

public static class ExceptionHandlingMiddlewareExtensions
{
    public static IApplicationBuilder UseExceptionHandling(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<ExceptionHandlingMiddleware>();
    }
}
