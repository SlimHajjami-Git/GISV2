using GisAPI.Application.Common.Interfaces;

namespace GisAPI.Application.Features.Admin.Users.Queries.GetAdminUserLogins;

/// <summary>Historique des connexions d'un utilisateur, pour l'écran Users de la console admin.</summary>
public record GetAdminUserLoginsQuery(int UserId, int Limit = 200) : IQuery<AdminUserLoginHistoryDto>;
