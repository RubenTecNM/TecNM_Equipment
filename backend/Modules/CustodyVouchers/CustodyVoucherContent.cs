namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>Pieza agregada o retirada desde el vale anterior del mismo equipo.</summary>
public sealed record CustodyVoucherChange(
    string ComponentTypeName,
    string? Description,
    string? SerialNumber,
    string Kind, // "AGREGADO" | "RETIRADO"
    DateTime At);

/// <summary>Lo que dice el vale, congelado al generarlo (custody_vouchers.content_snapshot).</summary>
public sealed record CustodyVoucherContent(
    string InventoryCode,
    string TypeName,
    string? ManufacturerName,
    string? ModelName,
    string? SerialNumber,
    string StatusName,
    string? LocationName,
    string AssigneeName,
    string AssignmentTypeName,
    DateTime AssignedAt,
    IReadOnlyList<CustodyVoucherChange> Changes);
