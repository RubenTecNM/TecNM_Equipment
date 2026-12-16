using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>
/// Crea y cierra vales de resguardo DENTRO de la transacción de quien llama (asignar, devolver,
/// completar mantenimiento). No abre transacción propia. specs/vale-resguardo.design.md
/// </summary>
public static class CustodyVoucherIssuer
{
    public const string ChangeAdded = "AGREGADO";
    public const string ChangeRemoved = "RETIRADO";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Vale PENDIENTE con el contenido congelado. El anterior es el último vale del mismo activo (de
    /// cualquier asignación); los cambios son componentes instalados o retirados después de él.
    /// </summary>
    public static async Task<CustodyVoucher> IssueAsync(
        TecnmInventarioDbContext context, IAuditLogService auditLog, long assetAssignmentId, string reason,
        long? actorUserId, CancellationToken ct)
    {
        var a = await context.AssetAssignments.AsNoTracking()
            .Where(x => x.AssetAssignmentId == assetAssignmentId)
            .Select(x => new
            {
                x.AssetId,
                x.Asset.InventoryCode,
                TypeName = x.Asset.Model.AssetType.Name,
                ManufacturerName = x.Asset.Model.Manufacturer != null ? x.Asset.Model.Manufacturer.Name : null,
                ModelName = x.Asset.Model.ModelName,
                x.Asset.SerialNumber,
                StatusName = x.Asset.AssetStatus.Name,
                LocationName = x.Location != null ? x.Location.Name
                    : x.Asset.CurrentLocation != null ? x.Asset.CurrentLocation.Name : null,
                AssigneeName = x.AssignedToNavigation.FirstName + " " + x.AssignedToNavigation.LastName,
                AssignmentTypeName = x.AssignmentType.Name,
                x.AssignedAt,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("La asignación solicitada no existe.");

        var previous = await context.CustodyVouchers.AsNoTracking()
            .Where(v => v.AssetAssignment.AssetId == a.AssetId)
            .OrderByDescending(v => v.GeneratedAt).ThenByDescending(v => v.CustodyVoucherId)
            .Select(v => new { v.CustodyVoucherId, v.GeneratedAt })
            .FirstOrDefaultAsync(ct);

        var changes = previous is null
            ? []
            : await ChangesSinceAsync(context, a.AssetId, previous.GeneratedAt, ct);

        var content = new CustodyVoucherContent(
            a.InventoryCode, a.TypeName, a.ManufacturerName, a.ModelName, a.SerialNumber, a.StatusName,
            a.LocationName, a.AssigneeName, a.AssignmentTypeName, a.AssignedAt, changes);

        var now = DateTime.UtcNow;
        var voucher = new CustodyVoucher
        {
            AssetAssignmentId = assetAssignmentId,
            Reason = reason,
            Status = CustodyVoucherStatusCodes.Pendiente,
            ContentSnapshot = JsonSerializer.Serialize(content, Json),
            PreviousVoucherId = previous?.CustodyVoucherId,
            GeneratedAt = now,
            CreatedAt = now,
            CreatedBy = actorUserId,
            UpdatedAt = now,
            UpdatedBy = actorUserId,
            Version = 1,
        };
        context.CustodyVouchers.Add(voucher);
        await context.SaveChangesAsync(ct);

        await auditLog.LogAsync("custody_vouchers", voucher.CustodyVoucherId, "INSERT", null, Snapshot(voucher), ct);
        return voucher;
    }

    /// <summary>Vale vigente de la asignación: FIRMADO → CERRADO, PENDIENTE → CANCELADO. Null si no hay.</summary>
    public static async Task<CustodyVoucher?> CloseCurrentAsync(
        TecnmInventarioDbContext context, IAuditLogService auditLog, long assetAssignmentId,
        long? actorUserId, CancellationToken ct)
    {
        var voucher = await context.CustodyVouchers
            .Where(v => v.AssetAssignmentId == assetAssignmentId
                        && (v.Status == CustodyVoucherStatusCodes.Pendiente || v.Status == CustodyVoucherStatusCodes.Firmado))
            .FirstOrDefaultAsync(ct);
        if (voucher is null)
        {
            return null;
        }

        var before = Snapshot(voucher);
        var now = DateTime.UtcNow;
        voucher.Status = voucher.Status == CustodyVoucherStatusCodes.Firmado
            ? CustodyVoucherStatusCodes.Cerrado
            : CustodyVoucherStatusCodes.Cancelado;
        voucher.ClosedAt = now;
        voucher.UpdatedAt = now;
        voucher.UpdatedBy = actorUserId;
        await context.SaveChangesAsync(ct);

        await auditLog.LogAsync("custody_vouchers", voucher.CustodyVoucherId, "UPDATE", before, Snapshot(voucher), ct);
        return voucher;
    }

    /// <summary>¿Se instalaron o retiraron componentes del activo después del vale vigente de la asignación?</summary>
    public static async Task<bool> HasComponentChangesSinceCurrentAsync(
        TecnmInventarioDbContext context, long assetAssignmentId, CancellationToken ct)
    {
        var current = await context.CustodyVouchers.AsNoTracking()
            .Where(v => v.AssetAssignmentId == assetAssignmentId
                        && (v.Status == CustodyVoucherStatusCodes.Pendiente || v.Status == CustodyVoucherStatusCodes.Firmado))
            .Select(v => new { v.GeneratedAt, v.AssetAssignment.AssetId })
            .FirstOrDefaultAsync(ct);

        // Sin vale vigente (asignación anterior a los vales) no se emite uno automático: la pantalla ofrece "Generar vale".
        return current is not null
            && (await ChangesSinceAsync(context, current.AssetId, current.GeneratedAt, ct)).Count > 0;
    }

    public static CustodyVoucherContent ReadContent(CustodyVoucher voucher)
        => JsonSerializer.Deserialize<CustodyVoucherContent>(voucher.ContentSnapshot, Json)
           ?? throw new InvalidOperationException($"Vale {voucher.CustodyVoucherId} sin contenido.");

    /// <summary>Snapshot de auditoría: sin la imagen de la firma ni el contenido (regla 16).</summary>
    public static object Snapshot(CustodyVoucher v) => new
    {
        v.AssetAssignmentId,
        v.Reason,
        v.Status,
        v.PreviousVoucherId,
        v.SignMethod,
        v.SignChannel,
        v.WitnessedBy,
        v.SignedAt,
        v.DocumentId,
        v.FileSha256,
        v.ClosedAt,
    };

    private static async Task<List<CustodyVoucherChange>> ChangesSinceAsync(
        TecnmInventarioDbContext context, long assetId, DateTime since, CancellationToken ct)
    {
        // El filtro SoftDelete deja fuera las capturas erróneas borradas.
        var rows = await context.AssetComponents.AsNoTracking()
            .Where(c => c.AssetId == assetId && (c.InstalledAt > since || (c.RemovedAt != null && c.RemovedAt > since)))
            .Select(c => new { TypeName = c.ComponentType.Name, c.Description, c.SerialNumber, c.InstalledAt, c.RemovedAt })
            .ToListAsync(ct);

        var changes = new List<CustodyVoucherChange>();
        foreach (var c in rows)
        {
            if (c.InstalledAt > since)
            {
                changes.Add(new CustodyVoucherChange(c.TypeName, c.Description, c.SerialNumber, ChangeAdded, c.InstalledAt));
            }

            if (c.RemovedAt is { } removed && removed > since)
            {
                changes.Add(new CustodyVoucherChange(c.TypeName, c.Description, c.SerialNumber, ChangeRemoved, removed));
            }
        }

        return changes.OrderBy(c => c.At).ToList();
    }
}
