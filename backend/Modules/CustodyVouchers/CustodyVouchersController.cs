using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TecnmInventario.Api.Modules.Documents;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>
/// Vales de resguardo. Firmar y descargar no llevan política fija: el resguardante puede hacerlo
/// sin permisos; el service exige assignments.manage (o assets.view para ver) a cualquier otro.
/// </summary>
[ApiController]
[Authorize]
public class CustodyVouchersController : ControllerBase
{
    private const long MaxSignRequestBytes = 2L * 1024 * 1024; // PNG ≤ 1 MB en base64 + margen

    private readonly CustodyVouchersService _service;

    public CustodyVouchersController(CustodyVouchersService service)
    {
        _service = service;
    }

    [HttpGet("api/assets/{assetId:long}/assignments/{assignmentId:long}/vouchers")]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<IReadOnlyList<CustodyVoucherResponse>>> GetAssignmentVouchers(
        long assetId, long assignmentId, CancellationToken cancellationToken)
        => Ok(await _service.GetAssignmentVouchersAsync(new GetAssignmentVouchersQuery(assetId, assignmentId), cancellationToken));

    [HttpPost("api/assets/{assetId:long}/assignments/{assignmentId:long}/vouchers")]
    [Authorize(Policy = CustodyVouchersService.ManagePermission)]
    public async Task<ActionResult<CustodyVoucherResponse>> IssueVoucher(
        long assetId, long assignmentId, CancellationToken cancellationToken)
        => Ok(await _service.IssueForAssignmentAsync(new IssueCustodyVoucherCommand(assetId, assignmentId), cancellationToken));

    [HttpGet("api/users/{userId:long}/custody")]
    [Authorize(Policy = "assets.view")]
    public async Task<ActionResult<UserCustodyResponse>> GetUserCustody(long userId, CancellationToken cancellationToken)
        => Ok(await _service.GetUserCustodyAsync(new GetUserCustodyQuery(userId), cancellationToken));

    [HttpGet("api/custody-vouchers/mine")]
    public async Task<ActionResult<IReadOnlyList<CustodyVoucherResponse>>> GetMine(CancellationToken cancellationToken)
        => Ok(await _service.GetMyVouchersAsync(new GetMyCustodyVouchersQuery(), cancellationToken));

    [HttpGet("api/custody-vouchers/{voucherId:long}/pdf")]
    public async Task<IActionResult> GetPdf(long voucherId, CancellationToken cancellationToken)
    {
        var file = await _service.GetPdfAsync(new GetCustodyVoucherPdfQuery(voucherId), cancellationToken);
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpPost("api/custody-vouchers/{voucherId:long}/sign")]
    [RequestSizeLimit(MaxSignRequestBytes)]
    public async Task<ActionResult<CustodyVoucherResponse>> Sign(
        long voucherId, [FromBody] SignCustodyVoucherRequest request, CancellationToken cancellationToken)
        => Ok(await _service.SignAsync(
            new SignCustodyVoucherCommand(voucherId, request.ExpectedVersion, request.SignaturePngBase64), cancellationToken));

    [HttpPost("api/custody-vouchers/{voucherId:long}/scan")]
    [Authorize(Policy = CustodyVouchersService.ManagePermission)]
    [DocumentUploadSizeLimit]
    [RequestSizeLimit(DocumentUploadLimits.MaxRequestBodyBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = DocumentUploadLimits.MaxRequestBodyBytes)]
    public async Task<ActionResult<CustodyVoucherResponse>> UploadScan(
        long voucherId, [FromForm] UploadCustodyVoucherScanRequest request, CancellationToken cancellationToken)
        => Ok(await _service.UploadScanAsync(
            new UploadCustodyVoucherScanCommand(voucherId, request.ExpectedVersion, request.File), cancellationToken));
}
