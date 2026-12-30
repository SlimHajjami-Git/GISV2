using GisAPI.Application.Common.Interfaces;
using GisAPI.Domain.Exceptions;
using GisAPI.Domain.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace GisAPI.Application.Features.Admin.Subscriptions.Queries.GetSubscriptionMessages;

/// <summary>Historique des messages d'abonnement, consultation seule (règle n°15).</summary>
public record GetSubscriptionMessagesQuery(int? CompanyId, string? Status, string? Search, int Page = 1, int PageSize = 50)
    : IRequest<SubscriptionMessagePage>;

public record SubscriptionMessagePage(IReadOnlyList<SubscriptionMessageDto> Items, int Total, int Page, int PageSize);

public record SubscriptionMessageDto(
    int Id, int CompanyId, string CompanyName, string RecipientEmail, string Kind, string Status, int Attempts,
    DateTime CreatedAt, DateTime? SentAt, DateTime? LastAttemptAt, string? SubscriptionStatus, string? LastError);

public class GetSubscriptionMessagesQueryHandler : IRequestHandler<GetSubscriptionMessagesQuery, SubscriptionMessagePage>
{
    private readonly IGisDbContext _context;
    private readonly ICurrentTenantService _tenant;

    public GetSubscriptionMessagesQueryHandler(IGisDbContext context, ICurrentTenantService tenant)
    {
        _context = context;
        _tenant = tenant;
    }

    public async Task<SubscriptionMessagePage> Handle(GetSubscriptionMessagesQuery request, CancellationToken ct)
    {
        if (!_tenant.IsSystemAdmin)
            throw new ForbiddenAccessException("Historique réservé à l'administrateur système.");

        var page = Math.Max(1, request.Page);
        var size = Math.Clamp(request.PageSize, 1, 200);

        var query = _context.SubscriptionMessages.AsNoTracking().IgnoreQueryFilters();
        if (request.CompanyId is int companyId) query = query.Where(m => m.CompanyId == companyId);
        if (!string.IsNullOrWhiteSpace(request.Status)) query = query.Where(m => m.Status == request.Status);
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var text = request.Search.Trim().ToLower();
            query = query.Where(m => m.CompanyName.ToLower().Contains(text) || m.RecipientEmail.ToLower().Contains(text));
        }

        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(m => new SubscriptionMessageDto(
                m.Id, m.CompanyId, m.CompanyName, m.RecipientEmail, m.Kind, m.Status, m.Attempts,
                m.CreatedAt, m.SentAt, m.Attempts > 0 ? m.UpdatedAt : (DateTime?)null, m.SubscriptionStatus, m.LastError))
            .ToListAsync(ct);
        return new SubscriptionMessagePage(items, total, page, size);
    }
}
