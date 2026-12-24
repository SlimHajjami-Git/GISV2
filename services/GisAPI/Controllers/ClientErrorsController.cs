using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using GisAPI.Diagnostics;
using GisAPI.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GisAPI.Controllers;

public record ClientErrorDto(
    [Required] string Kind, [Required] string Message, string? Stack, string? Page,
    string? Method, string? Path, int? Status, DateTime? OccurredAt);

public record ClientErrorsRequest([Required, MaxLength(10)] List<ClientErrorDto> Errors);

/// <summary>
/// Erreurs constatées par le navigateur (migration 070) : écrans qui plantent, et appels auxquels
/// l'API n'a JAMAIS répondu — que le serveur, par définition, ne peut pas voir. Ouvert sans session :
/// l'écran de connexion plante aussi. Débit plafonné (RateLimitPolicies), tailles bornées, société et
/// utilisateur lus dans le jeton et jamais dans le corps. Sans session, RIEN de ce qui est envoyé ne
/// distingue deux lignes : une seule par type d'erreur, sinon n'importe qui remplirait la table.
/// </summary>
[ApiController]
[Route("api/client-errors")]
[AllowAnonymous]
public class ClientErrorsController : ControllerBase
{
    private readonly ErrorJournal _journal;

    public ClientErrorsController(ErrorJournal journal) => _journal = journal;

    [HttpPost]
    [RequestSizeLimit(64 * 1024)]
    public IActionResult Report([FromBody] ClientErrorsRequest request)
    {
        foreach (var error in request.Errors) _journal.Record(ToEntry(error));
        return Accepted();
    }

    private ErrorEntry ToEntry(ClientErrorDto e)
    {
        // Liste fermée : la gravité et l'origine se décident ici, pas chez un client anonyme.
        var (origin, code, severity) = e.Kind switch
        {
            "api_unreachable" => (SystemErrorOrigins.Network, "api_unreachable", SystemErrorSeverities.Error),
            "offline" => (SystemErrorOrigins.Network, "browser_offline", SystemErrorSeverities.Warning),
            "gateway_error" => (SystemErrorOrigins.Network, "gateway_error", SystemErrorSeverities.Critical),
            "chunk_load" => (SystemErrorOrigins.Frontend, "chunk_load", SystemErrorSeverities.Warning),
            _ => (SystemErrorOrigins.Frontend, "javascript", SystemErrorSeverities.Error)
        };
        // Sans session, n'importe qui peut écrire ici : jamais une alerte critique sur sa seule parole.
        var anonymous = User.Identity?.IsAuthenticated != true;
        if (severity == SystemErrorSeverities.Critical && anonymous) severity = SystemErrorSeverities.Error;

        var now = DateTimeOffset.UtcNow;
        var at = e.OccurredAt is { } t ? new DateTimeOffset(t.ToUniversalTime()) : now;
        if (at > now || at < now.AddDays(-1)) at = now;

        var page = ErrorSanitizer.PagePath(e.Page);
        var path = ErrorSanitizer.PagePath(e.Path);
        // Un appel sans réponse est UN problème, quels que soient l'adresse et l'écran.
        var grouped = anonymous || origin == SystemErrorOrigins.Network;
        var key = grouped ? "" : $"{ErrorSanitizer.Normalize(e.Message)}|{ErrorSanitizer.Normalize(page)}";

        return new ErrorEntry
        {
            Severity = severity,
            Service = "frontend",
            Origin = origin,
            Code = code,
            // Component, HttpMethod et HttpStatus entrent dans l'empreinte (ErrorEntry.WithKey).
            Component = anonymous ? "Visiteur non connecté" : grouped ? "Appel de l'API" : page,
            Message = ErrorSanitizer.Clean(e.Message, 1000)!,
            Detail = ErrorSanitizer.Clean(e.Stack, 6000),
            HttpMethod = grouped ? null : Short(e.Method, 10),
            HttpPath = path,
            HttpStatus = !anonymous && e.Status is > 0 ? e.Status : null,
            Page = page,
            CompanyId = ErrorJournalLoggerProvider.Claim(HttpContext, "companyId"),
            UserId = ErrorJournalLoggerProvider.Claim(HttpContext, ClaimTypes.NameIdentifier),
            Context = new()
            {
                ["navigateur"] = Short(Request.Headers.UserAgent.ToString(), 300),
                ["methode"] = Short(e.Method, 10),
                ["statut"] = anonymous && e.Status is > 0 ? e.Status.ToString() : null
            }
        }.WithKey(key).SeenAt(at);
    }

    private static string? Short(string? s, int max) => s is { Length: > 0 } ? s[..Math.Min(s.Length, max)] : null;
}
