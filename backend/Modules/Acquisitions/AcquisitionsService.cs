using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Deletion;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.Acquisitions;

public sealed class AcquisitionsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly ISoftDeleteAuditor _softDeleteAuditor;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public AcquisitionsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        ISoftDeleteAuditor softDeleteAuditor,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _softDeleteAuditor = softDeleteAuditor;
        _validation = validation;
        _transactions = transactions;
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    
    public async Task<CreateAcquisitionResponse> CreateAcquisitionAsync(
        CreateAcquisitionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CreateAcquisitionResponse>(async () =>
        {
            var now = DateTime.UtcNow;

            var acquisition = new Acquisition
            {
                SupplierId = command.SupplierId,
                PurchaseOrder = NullIfBlank(command.PurchaseOrder),
                InvoiceNumber = NullIfBlank(command.InvoiceNumber),
                AcquiredAt = command.AcquiredAt,
                Subtotal = command.Subtotal,
                TaxAmount = command.TaxAmount,
                CurrencyCode = command.CurrencyCode.ToUpperInvariant(),
                Notes = command.Notes,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                IsDeleted = false,
                Version = 1
            };

            foreach (var assetInput in command.Assets)
            {
                acquisition.AcquisitionAssets.Add(new AcquisitionAsset
                {
                    AssetId = assetInput.AssetId,
                    UnitCost = assetInput.UnitCost
                });
            }

            // Un solo SaveChangesAsync inserta el padre (Acquisition) y los hijos
            // (AcquisitionAssets). La transacción explícita la abre
            // TransactionRunner, que también confirma la fila de audit_log.
            _context.Acquisitions.Add(acquisition);
            await _context.SaveChangesAsync(cancellationToken);

            // El INSERT se audita después del SaveChanges para tener el id. El
            // snapshot incluye las líneas de acquisition_assets (activo + costo)
            // porque son parte del hecho registrado, no una tabla aparte.
            await _auditLog.LogAsync(
                tableName: "acquisitions",
                recordId: acquisition.AcquisitionId,
                action: "INSERT",
                oldData: null,
                newData: new
                {
                    acquisition.SupplierId,
                    acquisition.PurchaseOrder,
                    acquisition.InvoiceNumber,
                    acquisition.AcquiredAt,
                    acquisition.Subtotal,
                    acquisition.TaxAmount,
                    acquisition.CurrencyCode,
                    acquisition.Notes,
                    acquisition.Version,
                    Assets = acquisition.AcquisitionAssets
                        .Select(a => new { a.AssetId, a.UnitCost })
                        .ToList()
                },
                cancellationToken);

            return new CreateAcquisitionResponse(
                acquisition.AcquisitionId, acquisition.AcquisitionAssets.Count, acquisition.Version);

        }, cancellationToken);
    }

    
    public async Task<DeleteAcquisitionResponse> DeleteAcquisitionAsync(
        DeleteAcquisitionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var acquisition = await _context.Acquisitions
            .Include(a => a.AcquisitionAssets)
            .FirstOrDefaultAsync(a => a.AcquisitionId == command.AcquisitionId, cancellationToken);

        if (acquisition is null)
        {
            throw new KeyNotFoundException("La adquisición solicitada no existe.");
        }

        // E3/E1: acquisition_assets no tiene is_deleted (tabla puente pura),
        // así que cualquier fila ya cuenta como "en uso" sin necesitar
        // IgnoreQueryFilters. Consecuencia aceptada: hoy toda adquisición con
        // al menos un activo asociado devuelve 409.
        if (acquisition.AcquisitionAssets.Count > 0)
        {
            throw new ReferenceInUseException(
                "No se puede eliminar la adquisición: tiene activos asociados.");
        }

        // Snapshot incluye los AcquisitionAssets: acquisition_assets no tiene
        // columnas de auditoría propias (es una tabla puente pura), así que
        // esta es la única forma de conservar en audit_log qué activos y
        // costos formaban parte de la compra que se dio de baja.
        var beforeSnapshot = new
        {
            acquisition.AcquisitionId,
            acquisition.SupplierId,
            acquisition.PurchaseOrder,
            acquisition.InvoiceNumber,
            acquisition.Subtotal,
            acquisition.TaxAmount,
            acquisition.CurrencyCode,
            acquisition.CreatedAt,
            acquisition.CreatedBy,
            acquisition.Version,
            Assets = acquisition.AcquisitionAssets.Select(aa => new { aa.AssetId, aa.UnitCost }).ToList()
        };

        await _softDeleteAuditor.DeleteAsync(
            acquisition,
            recordId: acquisition.AcquisitionId,
            expectedVersion: command.ExpectedVersion,
            tableName: "acquisitions",
            snapshotBeforeDelete: beforeSnapshot,
            cancellationToken);

        return new DeleteAcquisitionResponse(acquisition.AcquisitionId, true);
    
    }

    
    public async Task<GetAcquisitionByIdResponse> GetAcquisitionByIdAsync(
        GetAcquisitionByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // D3: la adquisición es historial y no debe perder líneas de compra
        // porque el activo esté borrado lógicamente (AcquisitionAsset.Asset
        // es una navegación requerida). IgnoreQueryFilters quita el filtro
        // "SoftDelete" de TODA la consulta (D2, sin excepción): también deja
        // de aplicarse al propio Acquisition y a Supplier, por eso el Where
        // explícito sobre la raíz. Efecto visible: Supplier se sigue
        // mostrando aunque esté borrado lógicamente (antes salía null).
        var acquisition = await _context.Acquisitions
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(a => !a.IsDeleted)
            .Include(a => a.Supplier)
            .Include(a => a.AcquisitionAssets)
                .ThenInclude(aa => aa.Asset)
            .FirstOrDefaultAsync(a => a.AcquisitionId == query.AcquisitionId, cancellationToken);

        if (acquisition is null)
        {
            throw new KeyNotFoundException("La adquisición solicitada no existe.");
        }

        var assetLines = acquisition.AcquisitionAssets
            .Select(aa => new AcquisitionAssetLine(aa.AssetId, aa.Asset.InventoryCode, aa.UnitCost))
            .ToList();

        return new GetAcquisitionByIdResponse(
            acquisition.AcquisitionId,
            acquisition.SupplierId,
            acquisition.Supplier?.Name,
            acquisition.PurchaseOrder,
            acquisition.InvoiceNumber,
            acquisition.AcquiredAt,
            acquisition.Subtotal,
            acquisition.TaxAmount,
            AcquisitionTotals.Of(acquisition.Subtotal, acquisition.TaxAmount),
            acquisition.CurrencyCode,
            acquisition.Notes,
            acquisition.Version,
            assetLines);
    
    }

    
    public async Task<PagedResult<GetAcquisitionsResponse>> GetAcquisitionsAsync(
        GetAcquisitionsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var baseQuery = _context.Acquisitions.OrderByDescending(a => a.AcquiredAt);

        var totalCount = await baseQuery.CountAsync(cancellationToken);

        var items = await baseQuery
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(a => new GetAcquisitionsResponse(
                a.AcquisitionId,
                a.SupplierId,
                a.Supplier != null ? a.Supplier.Name : null,
                a.PurchaseOrder,
                a.InvoiceNumber,
                a.AcquiredAt,
                a.Subtotal == null && a.TaxAmount == null ? null : (a.Subtotal ?? 0) + (a.TaxAmount ?? 0),
                a.CurrencyCode,
                a.AcquisitionAssets.Count,
                a.Version))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetAcquisitionsResponse>(items, query.PageNumber, query.PageSize, totalCount);
    
    }

}
