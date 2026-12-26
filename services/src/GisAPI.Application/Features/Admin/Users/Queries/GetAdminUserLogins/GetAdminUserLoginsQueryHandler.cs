using GisAPI.Application.Common.Interfaces;
using GisAPI.Application.Features.Auth.Commands.Login;
using GisAPI.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Features.Admin.Users.Queries.GetAdminUserLogins;

/// <summary>
/// Historique des connexions d'un compte (demande du 25/12/2026, écran Users).
///
/// <para>Constat : chaque connexion était déjà inscrite dans audit_logs (connexion, reprise de
/// session une fois par jour, déconnexion, refus, prise de POV), mais le seul accès était le
/// bouton « Voir l'activité ». Il ouvre la page Activité, qui ne charge que les 100 derniers
/// événements de TOUTE la plateforme puis filtre dans le navigateur : pour un utilisateur donné,
/// presque toujours une liste vide.</para>
///
/// <para>Rattachement : toutes ces lignes portent EntityType « User » et EntityId = le compte visé.
/// On ne filtre PAS sur UserId : un refus de connexion l'a vide (voir RecordFailedLoginAsync),
/// et une prise de POV y met l'administrateur qui agit. Mesuré sur TN : 27 ms pour le compte
/// le plus actif (lecture de toute la table, 32 Mo), sans index dédié.</para>
/// </summary>
public class GetAdminUserLoginsQueryHandler : IRequestHandler<GetAdminUserLoginsQuery, AdminUserLoginHistoryDto>
{
    public const string ImpersonateAction = "impersonate";

    /// <summary>Événements de connexion affichés dans l'historique.</summary>
    public static readonly string[] LoginActions =
    {
        "login", "session", "logout", LoginCommandHandler.FailedLoginAction, ImpersonateAction
    };

    private const int MaxLimit = 500;
    private readonly IGisDbContext _context;

    public GetAdminUserLoginsQueryHandler(IGisDbContext context) => _context = context;

    public async Task<AdminUserLoginHistoryDto> Handle(GetAdminUserLoginsQuery request, CancellationToken ct)
    {
        var exists = await _context.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == request.UserId, ct);
        if (!exists) throw new NotFoundException("Utilisateur", request.UserId);

        var limit = Math.Clamp(request.Limit, 1, MaxLimit);
        var userId = request.UserId;

        var lignes = _context.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.EntityType == "User" && a.EntityId == userId && LoginActions.Contains(a.Action));

        var events = await lignes
            .OrderByDescending(a => a.Timestamp)
            .Take(limit)
            .Select(a => new AdminUserLoginDto
            {
                Timestamp = a.Timestamp,
                Action = a.Action,
                Description = a.Description,
                IpAddress = a.IpAddress,
                UserAgent = a.UserAgent
            })
            .ToListAsync(ct);

        // Synthèse sur 30 jours, calculée en base : elle ne dépend pas du nombre de lignes affichées.
        var depuis = DateTime.UtcNow.AddDays(-30);
        var recent = await lignes
            .Where(a => a.Timestamp >= depuis)
            .Select(a => new { a.Action, a.IpAddress })
            .ToListAsync(ct);

        return new AdminUserLoginHistoryDto
        {
            UserId = userId,
            Events = events,
            Logins30Days = recent.Count(a => a.Action == "login"),
            Sessions30Days = recent.Count(a => a.Action == "session"),
            Failures30Days = recent.Count(a => a.Action == LoginCommandHandler.FailedLoginAction),
            // Adresses des connexions réussies seulement : un refus peut venir de n'importe qui.
            DistinctIps30Days = recent
                .Where(a => (a.Action == "login" || a.Action == "session") && !string.IsNullOrWhiteSpace(a.IpAddress))
                .Select(a => a.IpAddress!)
                .Distinct()
                .Count()
        };
    }
}
