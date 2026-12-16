using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Warranties;
using TecnmInventario.Api.Modules.Incidents;


namespace TecnmInventario.Api.Modules.Assets;

[ApiController]
[Route("api/[controller]")]
public class AssetsController : ControllerBase
{
    private readonly AssetsService _service;
    private readonly WarrantiesService _warranties;
    private readonly IncidentsService _incidents;

    public AssetsController(AssetsService service, WarrantiesService warranties, IncidentsService incidents)
    {
        _service = service;
        _warranties = warranties;
        _incidents = incidents;
    }

    // Equipos asignados al usuario que pregunta. Sin assets.view: cada quien ve solo lo suyo.
    [HttpGet("mine")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<MyAssetResponse>>> GetMyAssets(CancellationToken cancellationToken)
        => Ok(await _service.GetMyAssetsAsync(new GetMyAssetsQuery(), cancellationToken));

    public sealed record AssetFilters(
        string? Search, string? Status, long? AssetTypeId, long? LocationId, bool IncludeDisposed = false);

    [HttpGet]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<PagedResult<GetAssetsResponse>>> GetAssets(
        [FromQuery] PagedRequest pagination,
        [FromQuery] AssetFilters filters,
        CancellationToken cancellationToken)
    {
        var query = new GetAssetsQuery(
            pagination.PageNumber, pagination.PageSize,
            filters.Search, filters.Status, filters.AssetTypeId, filters.LocationId, filters.IncludeDisposed);
        var result = await _service.GetAssetsAsync(query, cancellationToken);
        return Ok(result);
    }

    // Etiquetas con QR en hoja carta: ?ids=1&ids=2 (máximo 90).
    [HttpGet("labels.pdf")]
    [Authorize(Policy = "assets.view")]
    public async Task<IActionResult> GetLabels([FromQuery] long[] ids, CancellationToken cancellationToken)
    {
        var file = await _service.GetAssetLabelsAsync(new GetAssetLabelsQuery(ids), cancellationToken);
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpGet("{assetId:long}")]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<GetAssetByIdResponse>> GetAssetById(
        long assetId,
        CancellationToken cancellationToken)
    {
        var result = await _service.GetAssetByIdAsync(new GetAssetByIdQuery(assetId), cancellationToken);
        return Ok(result);
    }

    [HttpPost]
    [Authorize(Policy = "assets.create")]
    public async Task<ActionResult<CreateAssetResponse>> CreateAsset(
        CreateAssetCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _service.CreateAssetAsync(command, cancellationToken);
        return CreatedAtAction(nameof(GetAssetById), new { assetId = result.AssetId }, result);
    }

    public sealed record UpdateAssetBody(
        long? ManufacturerId, long? ModelId,
        string? SerialNumber, string? Hostname, string? Notes);

    [HttpPut("{assetId:long}")]
    [Authorize(Policy = "assets.update")]
    public async Task<ActionResult<UpdateAssetResponse>> UpdateAsset(
        long assetId,
        [FromQuery] int expectedVersion,
        UpdateAssetBody body,
        CancellationToken cancellationToken)
    {
        var command = new UpdateAssetCommand(
            assetId, expectedVersion, body.ManufacturerId, body.ModelId,
            body.SerialNumber, body.Hostname, body.Notes);

        var result = await _service.UpdateAssetAsync(command, cancellationToken);
        return Ok(result);
    }

    public sealed record UpdateAssetStatusBody(string NewStatusCode, string Reason);

    [HttpPatch("{assetId:long}/status")]
    [Authorize(Policy = "assets.update")]
    public async Task<ActionResult<UpdateAssetStatusResponse>> UpdateAssetStatus(
        long assetId,
        [FromQuery] int expectedVersion,
        UpdateAssetStatusBody body,
        CancellationToken cancellationToken)
    {
        var command = new UpdateAssetStatusCommand(assetId, expectedVersion, body.NewStatusCode, body.Reason);
        var result = await _service.UpdateAssetStatusAsync(command, cancellationToken);
        return Ok(result);
    }

    [HttpGet("{assetId:long}/warranties")]
    [Authorize(Policy = "procurement.manage")]
    public async Task<ActionResult<IReadOnlyList<GetWarrantiesByAssetResponse>>> GetWarrantiesByAsset(
        long assetId,
        CancellationToken cancellationToken)
    {
        var result = await _warranties.GetWarrantiesByAssetAsync(new GetWarrantiesByAssetQuery(assetId), cancellationToken);
        return Ok(result);
    }

    [HttpGet("{assetId:long}/incidents")]
    [Authorize(Policy = "incidents.view")]
    public async Task<ActionResult<PagedResult<GetIncidentsResponse>>> GetIncidentsByAsset(
        long assetId,
        [FromQuery] PagedRequest pagination,
        CancellationToken cancellationToken)
    {
        var query = new GetIncidentsQuery(
            pagination.PageNumber, pagination.PageSize,
            AssetId: assetId, StatusCode: null, PriorityCode: null,
            IncidentTypeId: null, AssignedTo: null, OnlyOpen: null, Search: null);

        var result = await _incidents.GetIncidentsAsync(query, cancellationToken);
        return Ok(result);
    }

    public sealed record CreateAssetMovementBody(
        long ToLocationId, long MovementReasonId, DateTime? MovedAt, string? Notes);

    [HttpPost("{assetId:long}/movements")]
    [Authorize(Policy = "assets.move")]
    public async Task<ActionResult<CreateAssetMovementResponse>> CreateAssetMovement(
        long assetId,
        [FromQuery] int expectedVersion,
        CreateAssetMovementBody body,
        CancellationToken cancellationToken)
    {
        var command = new CreateAssetMovementCommand(
            assetId, expectedVersion, body.ToLocationId, body.MovementReasonId, body.MovedAt, body.Notes);

        var result = await _service.CreateAssetMovementAsync(command, cancellationToken);
        return CreatedAtAction(nameof(GetAssetById), new { assetId = result.AssetId }, result);
    }

    [HttpGet("{assetId:long}/movements")]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<PagedResult<GetAssetMovementsResponse>>> GetAssetMovements(
        long assetId,
        [FromQuery] PagedRequest pagination,
        CancellationToken cancellationToken)
    {
        var query = new GetAssetMovementsQuery(assetId, pagination.PageNumber, pagination.PageSize);
        var result = await _service.GetAssetMovementsAsync(query, cancellationToken);
        return Ok(result);
    }

    public sealed record CreateAssetAssignmentBody(
        long AssignedTo, long AssignmentTypeId, long? LocationId, DateTime? AssignedAt, string? Notes);

    [HttpPost("{assetId:long}/assignments")]
    [Authorize(Policy = "assignments.manage")]
    public async Task<ActionResult<CreateAssetAssignmentResponse>> CreateAssetAssignment(
        long assetId,
        [FromQuery] int expectedVersion,
        CreateAssetAssignmentBody body,
        CancellationToken cancellationToken)
    {
        var command = new CreateAssetAssignmentCommand(
            assetId, expectedVersion, body.AssignedTo, body.AssignmentTypeId,
            body.LocationId, body.AssignedAt, body.Notes);

        var result = await _service.CreateAssetAssignmentAsync(command, cancellationToken);
        return CreatedAtAction(nameof(GetAssetById), new { assetId = result.AssetId }, result);
    }

    [HttpGet("{assetId:long}/assignments")]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<IReadOnlyList<GetAssetAssignmentsResponse>>> GetAssetAssignments(
        long assetId,
        CancellationToken cancellationToken)
    {
        var query = new GetAssetAssignmentsQuery(assetId);
        var result = await _service.GetAssetAssignmentsAsync(query, cancellationToken);
        return Ok(result);
    }

    [HttpPost("{assetId:long}/assignments/{assignmentId:long}/return")]
    [Authorize(Policy = "assignments.manage")]
    public async Task<ActionResult<EndAssetAssignmentResponse>> ReturnAssetAssignment(
        long assetId,
        long assignmentId,
        [FromQuery] int expectedVersion,
        CancellationToken cancellationToken)
    {
        var command = new EndAssetAssignmentCommand(assetId, expectedVersion, assignmentId);
        var result = await _service.EndAssetAssignmentAsync(command, cancellationToken);
        return Ok(result);
    }
}
