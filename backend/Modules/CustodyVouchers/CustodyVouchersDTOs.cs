using Microsoft.AspNetCore.Http;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

public sealed record CustodyVoucherResponse(
    long CustodyVoucherId,
    long AssetAssignmentId,
    long AssetId,
    string InventoryCode,
    string Reason,
    string Status,
    DateTime GeneratedAt,
    string? SignMethod,
    string? SignChannel,
    string? WitnessedByName,
    DateTime? SignedAt,
    string? FileSha256,
    DateTime? ClosedAt,
    int ChangesCount,
    int Version);

public sealed record GetAssignmentVouchersQuery(long AssetId, long AssetAssignmentId);

public sealed record GetMyCustodyVouchersQuery;

/// <summary>Vista del admin: todo lo de un usuario con relación a equipos (GET /api/users/{id}/custody).</summary>
public sealed record GetUserCustodyQuery(long UserId);

public sealed record UserCustodyAsset(
    long AssetId, string InventoryCode, string AssetTypeName, string? ManufacturerName, string ModelName,
    string? SerialNumber, string StatusName, string? LocationName, long AssetAssignmentId, string AssignmentTypeName,
    DateTime AssignedAt, IReadOnlyList<CustodyVoucherResponse> Vouchers);

public sealed record UserCustodyPastAssignment(
    long AssetId, string InventoryCode, string ModelName, DateTime AssignedAt, DateTime ReturnedAt);

public sealed record UserCustodyResponse(
    long UserId, string Username, string FullName, string Email, string RoleName, string Status,
    IReadOnlyList<UserCustodyAsset> Assets, IReadOnlyList<UserCustodyPastAssignment> Returned);

public sealed record IssueCustodyVoucherCommand(long AssetId, long AssetAssignmentId);

public sealed record GetCustodyVoucherPdfQuery(long CustodyVoucherId);

public sealed record SignCustodyVoucherCommand(long CustodyVoucherId, int ExpectedVersion, string SignaturePngBase64);

public sealed record UploadCustodyVoucherScanCommand(long CustodyVoucherId, int ExpectedVersion, IFormFile File);

/// <summary>Cuerpo de POST /api/custody-vouchers/{id}/sign.</summary>
public sealed record SignCustodyVoucherRequest(int ExpectedVersion, string SignaturePngBase64);

/// <summary>Formulario de POST /api/custody-vouchers/{id}/scan.</summary>
public sealed class UploadCustodyVoucherScanRequest
{
    public int ExpectedVersion { get; set; }
    public IFormFile File { get; set; } = null!;
}
