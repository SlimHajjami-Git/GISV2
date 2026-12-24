using System.Security.Claims;
using GisAPI.Application.Features.Admin.ErrorJournal;
using GisAPI.Attributes;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GisAPI.Controllers;

/// <summary>Écran admin « Journal d'erreurs » (migration 070) : administrateur système uniquement.</summary>
[ApiController]
[Route("api/admin/errors")]
[Authorize]
[RequireAdmin]
public class AdminErrorsController : ControllerBase
{
    private readonly IMediator _mediator;

    public AdminErrorsController(IMediator mediator) => _mediator = mediator;

    [HttpGet]
    public async Task<ActionResult<ErrorListDto>> List(
        [FromQuery] string? severity, [FromQuery] string? origin, [FromQuery] string? service, [FromQuery] string? search,
        [FromQuery] int hours = 24, [FromQuery] bool resolved = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken ct = default) =>
        Ok(await _mediator.Send(new GetSystemErrorsQuery(
            new ErrorFilter(severity, origin, service, search, hours, resolved), page, pageSize), ct));

    [HttpGet("summary")]
    public async Task<ActionResult<ErrorSummaryDto>> Summary([FromQuery] int hours = 24, CancellationToken ct = default) =>
        Ok(await _mediator.Send(new GetSystemErrorSummaryQuery(hours), ct));

    [HttpGet("{id:long}")]
    public async Task<ActionResult<ErrorDetailDto>> Detail(long id, CancellationToken ct) =>
        Ok(await _mediator.Send(new GetSystemErrorDetailQuery(id), ct));

    /// <summary>Marque le problème résolu ; il se rouvre seul s'il revient.</summary>
    [HttpPost("{id:long}/resolve")]
    public Task<IActionResult> Resolve(long id, CancellationToken ct) => SetResolved(id, true, ct);

    [HttpPost("{id:long}/reopen")]
    public Task<IActionResult> Reopen(long id, CancellationToken ct) => SetResolved(id, false, ct);

    private async Task<IActionResult> SetResolved(long id, bool resolved, CancellationToken ct)
    {
        int? userId = int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var u) ? u : null;
        await _mediator.Send(new SetSystemErrorResolvedCommand(id, resolved, userId), ct);
        return NoContent();
    }
}
