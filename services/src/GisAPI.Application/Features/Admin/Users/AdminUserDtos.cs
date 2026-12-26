namespace GisAPI.Application.Features.Admin.Users;

public class AdminUserDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? CIN { get; set; }
    public int CompanyId { get; set; }
    public string? CompanyName { get; set; }
    public int? RoleId { get; set; }
    public string? RoleName { get; set; }
    public string[] Roles { get; set; } = [];
    public string[] Permissions { get; set; } = [];
    public int[] AssignedVehicleIds { get; set; } = [];
    public string Status { get; set; } = "active";
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsOnline { get; set; }
}

public class UserStatsDto
{
    public int TotalUsers { get; set; }
    public int ActiveUsers { get; set; }
    public int SuspendedUsers { get; set; }
    public int OnlineUsers { get; set; }
    public List<CompanyUserCount> UsersByCompany { get; set; } = new();
}

public class CompanyUserCount
{
    public int CompanyId { get; set; }
    public string CompanyName { get; set; } = string.Empty;
    public int UserCount { get; set; }
}

/// <summary>Historique des connexions d'un utilisateur (console admin, écran Users).</summary>
public class AdminUserLoginHistoryDto
{
    public int UserId { get; set; }
    public int Logins30Days { get; set; }
    public int Sessions30Days { get; set; }
    public int Failures30Days { get; set; }
    public int DistinctIps30Days { get; set; }
    public List<AdminUserLoginDto> Events { get; set; } = new();
}

public class AdminUserLoginDto
{
    public DateTime Timestamp { get; set; }
    /// <summary>login, session, logout, login_failed ou impersonate.</summary>
    public string Action { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}
