using GisAPI.Application.Common.Interfaces;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using GisAPI.Domain.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Features.Admin.Companies.Commands.SetDataRestitution;

/// <summary>
/// Demande de restitution des données reçue à l'adresse de contact (InProgress = true), puis traitée
/// (false). Tant qu'elle est en cours, la suppression automatique attend (règle n°17). Tracé au journal d'audit.
/// </summary>
public record SetDataRestitutionCommand(int CompanyId, bool InProgress) : IRequest<DataRestitutionDto>;

public record DataRestitutionDto(DateTime? RequestedAt, DateTime? ClosedAt, bool InProgress);

public class SetDataRestitutionCommandHandler : IRequestHandler<SetDataRestitutionCommand, DataRestitutionDto>
{
    private readonly IGisDbContext _context;
    private readonly ICurrentTenantService _tenant;

    public SetDataRestitutionCommandHandler(IGisDbContext context, ICurrentTenantService tenant)
    {
        _context = context;
        _tenant = tenant;
    }

    public async Task<DataRestitutionDto> Handle(SetDataRestitutionCommand request, CancellationToken ct)
    {
        if (!_tenant.IsSystemAdmin)
            throw new ForbiddenAccessException("Seul l'administrateur système peut suivre une demande de restitution.");

        var societe = await _context.Societes.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == request.CompanyId, ct)
            ?? throw new NotFoundException("Societe", request.CompanyId);

        var inProgress = societe.DataRestitutionRequestedAt != null && societe.DataRestitutionClosedAt == null;
        if (inProgress != request.InProgress)
        {
            var now = DateTime.UtcNow;
            if (request.InProgress)
            {
                societe.DataRestitutionRequestedAt = now;
                societe.DataRestitutionClosedAt = null;
            }
            else societe.DataRestitutionClosedAt = now;
            societe.UpdatedAt = now;

            var trace = new AuditLog
            {
                UserId = _tenant.UserId,
                CompanyId = null,
                Action = "data_restitution_requested",
                EntityType = "Societe",
                EntityId = societe.Id,
                EntityName = societe.Name,
                Description = $"Demande de restitution des données de {societe.Name} enregistrée : suppression automatique en attente.",
                Timestamp = now
            };
            if (!request.InProgress)
            {
                trace.Action = "data_restitution_closed";
                trace.Description = $"Restitution des données de {societe.Name} traitée : la suppression automatique reprend.";
            }
            _context.AuditLogs.Add(trace);
            await _context.SaveChangesAsync(ct);
        }

        return new DataRestitutionDto(societe.DataRestitutionRequestedAt, societe.DataRestitutionClosedAt, request.InProgress);
    }
}
