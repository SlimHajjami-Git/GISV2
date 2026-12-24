using GisAPI.Application.Common.Interfaces;
using GisAPI.Domain.Entities;
using GisAPI.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Features.Admin.ErrorJournal;

public record ErrorListItemDto(
    long Id, string Severity, string Service, string Origin, string Code, string? Component,
    string Message, string? HttpMethod, string? HttpPath, int? HttpStatus,
    int? CompanyId, string? CompanyName, int? DeviceId, string? DeviceUid, string? Mat, string? Plate,
    string Responsible, int AffectedDevices, long Occurrences, DateTime FirstSeenAt, DateTime LastSeenAt,
    bool Resolved, int ReopenedCount);

public record ErrorListDto(List<ErrorListItemDto> Items, int Total, int Page, int PageSize);

public record ErrorDetailDto(
    ErrorListItemDto Summary, ErrorDiagnosisDto Diagnosis, string? Location, string? Detail,
    string? Page, List<string> TraceIds, int? UserId, string? UserName, int? VehicleId, string? Context,
    DateTime? ResolvedAt);

public record ErrorSummaryDto(int Critical, int Errors, int Warnings, int Devices);

/// <param name="Severity">null ou « grave » = critique + erreur ; « all » = tout ; sinon une gravité.</param>
/// <param name="Hours">Problèmes vus dans les N dernières heures ; 0 = depuis toujours.</param>
/// <param name="Search">Message, code, endroit, chemin, IMEI, MAT, ou référence de requête exacte.</param>
public record ErrorFilter(string? Severity, string? Origin, string? Service, string? Search, int Hours, bool Resolved);

public record GetSystemErrorsQuery(ErrorFilter Filter, int Page, int PageSize) : IRequest<ErrorListDto>;
public record GetSystemErrorSummaryQuery(int Hours) : IRequest<ErrorSummaryDto>;
public record GetSystemErrorDetailQuery(long Id) : IRequest<ErrorDetailDto>;
public record SetSystemErrorResolvedCommand(long Id, bool Resolved, int? UserId) : IRequest;

public class ErrorJournalHandlers :
    IRequestHandler<GetSystemErrorsQuery, ErrorListDto>,
    IRequestHandler<GetSystemErrorSummaryQuery, ErrorSummaryDto>,
    IRequestHandler<GetSystemErrorDetailQuery, ErrorDetailDto>,
    IRequestHandler<SetSystemErrorResolvedCommand>
{
    private readonly IGisDbContext _context;

    public ErrorJournalHandlers(IGisDbContext context) => _context = context;

    public async Task<ErrorListDto> Handle(GetSystemErrorsQuery request, CancellationToken ct)
    {
        var page = Math.Max(1, request.Page);
        var size = Math.Clamp(request.PageSize, 1, 200);
        var query = Filter(request.Filter);

        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(e => e.LastSeenAt).ThenByDescending(e => e.Id)
            .Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new ErrorListDto(await ToItems(rows, ct), total, page, size);
    }

    public async Task<ErrorSummaryDto> Handle(GetSystemErrorSummaryQuery request, CancellationToken ct)
    {
        var open = Filter(new ErrorFilter("all", null, null, null, request.Hours, false));
        var severities = await open.GroupBy(e => e.Severity)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);

        var serious = open.Where(e => e.Severity != SystemErrorSeverities.Warning);
        var devices = await serious.Where(e => e.DeviceUid != null).Select(e => e.DeviceUid).Distinct().CountAsync(ct);

        int Of(string severity) => severities.FirstOrDefault(s => s.Key == severity)?.Count ?? 0;
        return new ErrorSummaryDto(
            Of(SystemErrorSeverities.Critical), Of(SystemErrorSeverities.Error), Of(SystemErrorSeverities.Warning), devices);
    }

    public async Task<ErrorDetailDto> Handle(GetSystemErrorDetailQuery request, CancellationToken ct)
    {
        var e = await _context.SystemErrors.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.Id, ct)
            ?? throw new NotFoundException("Cette erreur n'existe plus dans le journal.");

        var item = (await ToItems(new List<SystemError> { e }, ct))[0];
        var user = e.UserId == null ? null : await _context.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == e.UserId).Select(u => new { u.FirstName, u.LastName }).FirstOrDefaultAsync(ct);

        return new ErrorDetailDto(item, ErrorDiagnosis.Explain(e.Origin, e.Code, item.AffectedDevices),
            e.Location, e.Detail, e.Page, e.TraceIds, e.UserId,
            user == null ? null : $"{user.FirstName} {user.LastName}".Trim(), e.VehicleId, e.Context, e.ResolvedAt);
    }

    public async Task Handle(SetSystemErrorResolvedCommand request, CancellationToken ct)
    {
        var e = await _context.SystemErrors.FirstOrDefaultAsync(x => x.Id == request.Id, ct)
            ?? throw new NotFoundException("Cette erreur n'existe plus dans le journal.");
        e.ResolvedAt = request.Resolved ? DateTime.UtcNow : null;
        e.ResolvedByUserId = request.Resolved ? request.UserId : null;
        await _context.SaveChangesAsync(ct);
    }

    private IQueryable<SystemError> Filter(ErrorFilter f)
    {
        var query = _context.SystemErrors.AsNoTracking()
            .Where(e => f.Resolved ? e.ResolvedAt != null : e.ResolvedAt == null);

        query = f.Severity switch
        {
            null or "" or "grave" => query.Where(e => e.Severity != SystemErrorSeverities.Warning),
            "all" => query,
            _ => query.Where(e => e.Severity == f.Severity)
        };
        if (!string.IsNullOrWhiteSpace(f.Origin)) query = query.Where(e => e.Origin == f.Origin);
        if (!string.IsNullOrWhiteSpace(f.Service)) query = query.Where(e => e.Service == f.Service);
        if (f.Hours > 0)
        {
            var since = DateTime.UtcNow.AddHours(-f.Hours);
            query = query.Where(e => e.LastSeenAt >= since);
        }
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var exact = f.Search.Trim();
            var s = exact.ToLower();
            query = query.Where(e => e.Message.ToLower().Contains(s) || e.Code.ToLower().Contains(s)
                || (e.Component != null && e.Component.ToLower().Contains(s))
                || (e.HttpPath != null && e.HttpPath.ToLower().Contains(s))
                || (e.DeviceUid != null && e.DeviceUid.Contains(exact))
                || (e.Mat != null && e.Mat.ToLower().Contains(s))
                || e.TraceIds.Contains(exact));
        }
        return query;
    }

    private async Task<List<ErrorListItemDto>> ToItems(List<SystemError> rows, CancellationToken ct)
    {
        var companyIds = rows.Where(r => r.CompanyId != null).Select(r => r.CompanyId!.Value).Distinct().ToList();
        var companies = await _context.Societes.IgnoreQueryFilters().AsNoTracking()
            .Where(c => companyIds.Contains(c.Id)).Select(c => new { c.Id, c.Name }).ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var vehicleIds = rows.Where(r => r.VehicleId != null).Select(r => r.VehicleId!.Value).Distinct().ToList();
        var plates = await _context.Vehicles.IgnoreQueryFilters().AsNoTracking()
            .Where(v => vehicleIds.Contains(v.Id)).Select(v => new { v.Id, Plate = v.Plate ?? v.Name }).ToDictionaryAsync(v => v.Id, v => v.Plate, ct);

        // Le même problème sur combien de boîtiers ? C'est ce qui départage « le boîtier » et « notre code ».
        var groups = rows.Where(r => r.DeviceUid != null).Select(r => r.GroupKey).Distinct().ToList();
        var affected = await _context.SystemErrors.AsNoTracking()
            .Where(e => groups.Contains(e.GroupKey) && e.DeviceUid != null)
            .GroupBy(e => e.GroupKey)
            .Select(g => new { g.Key, Count = g.Select(x => x.DeviceUid).Distinct().Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        return rows.Select(e =>
        {
            var devices = e.DeviceUid != null ? affected.GetValueOrDefault(e.GroupKey, 1) : 0;
            return new ErrorListItemDto(
                e.Id, e.Severity, e.Service, e.Origin, e.Code, e.Component, e.Message, e.HttpMethod, e.HttpPath, e.HttpStatus,
                e.CompanyId, e.CompanyId is { } c ? companies.GetValueOrDefault(c) : null,
                e.DeviceId, e.DeviceUid, e.Mat, e.VehicleId is { } v ? plates.GetValueOrDefault(v) : null,
                ErrorDiagnosis.Explain(e.Origin, e.Code, devices).Responsible, devices,
                e.Occurrences, e.FirstSeenAt, e.LastSeenAt, e.ResolvedAt != null, e.ReopenedCount);
        }).ToList();
    }
}
