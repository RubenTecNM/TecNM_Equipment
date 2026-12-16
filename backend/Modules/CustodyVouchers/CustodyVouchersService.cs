using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Pdf;
using TecnmInventario.Api.Common.Persistence;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Common.Storage;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Documents;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>
/// Vale de resguardo: listar, generar para asignaciones viejas, firmar dibujando (cuenta propia o en
/// persona), subir el escaneo físico y descargar el PDF. specs/vale-resguardo.design.md
/// </summary>
public class CustodyVouchersService
{
    public const string ManagePermission = "assignments.manage";
    private const string ViewPermission = "assets.view";

    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IRolePermissionService _permissions;
    private readonly IFileStorageService _fileStorage;
    private readonly ITransactionHooks _hooks;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public CustodyVouchersService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IRolePermissionService permissions,
        IFileStorageService fileStorage,
        ITransactionHooks hooks,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _permissions = permissions;
        _fileStorage = fileStorage;
        _hooks = hooks;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    public async Task<IReadOnlyList<CustodyVoucherResponse>> GetAssignmentVouchersAsync(
        GetAssignmentVouchersQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        await EnsureAssignmentOfAssetAsync(query.AssetId, query.AssetAssignmentId, cancellationToken);
        return await ListAsync(v => v.AssetAssignmentId == query.AssetAssignmentId, cancellationToken);
    }

    /// <summary>Vales vigentes (pendientes primero) de las asignaciones del usuario actual.</summary>
    public async Task<IReadOnlyList<CustodyVoucherResponse>> GetMyVouchersAsync(
        GetMyCustodyVouchersQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new ForbiddenAccessException("Sesión no válida.");
        var list = await ListAsync(
            v => v.AssetAssignment.AssignedTo == userId && v.AssetAssignment.ReturnedAt == null
                 && (v.Status == CustodyVoucherStatusCodes.Pendiente || v.Status == CustodyVoucherStatusCodes.Firmado),
            cancellationToken);
        return list.OrderBy(v => v.Status == CustodyVoucherStatusCodes.Pendiente ? 0 : 1).ThenBy(v => v.InventoryCode).ToList();
    }

    /// <summary>Equipos que tiene asignados un usuario, con sus vales, y lo que ya devolvió (más reciente primero).</summary>
    public async Task<UserCustodyResponse> GetUserCustodyAsync(GetUserCustodyQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // Usuarios dados de baja también: su historial de resguardo sigue importando.
        var user = await _context.AppUsers.AsNoTracking().IgnoreQueryFilters(["SoftDelete"])
            .Where(u => u.UserId == query.UserId)
            .Select(u => new { u.UserId, u.Username, FullName = u.FirstName + " " + u.LastName, u.Email, RoleName = u.Role.Name, u.Status })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("El usuario no existe.");

        var assignments = await _context.AssetAssignments.AsNoTracking()
            .Where(a => a.AssignedTo == query.UserId && !a.Asset.IsDeleted)
            .Select(a => new
            {
                a.AssetAssignmentId, a.AssetId, a.Asset.InventoryCode, TypeName = a.Asset.Model.AssetType.Name,
                ManufacturerName = a.Asset.Model.Manufacturer != null ? a.Asset.Model.Manufacturer.Name : null,
                a.Asset.Model.ModelName, a.Asset.SerialNumber, StatusName = a.Asset.AssetStatus.Name,
                LocationName = a.Asset.CurrentLocation != null ? a.Asset.CurrentLocation.Name : null,
                AssignmentTypeName = a.AssignmentType.Name, a.AssignedAt, a.ReturnedAt,
            })
            .ToListAsync(cancellationToken);

        var currentIds = assignments.Where(a => a.ReturnedAt == null).Select(a => a.AssetAssignmentId).ToList();
        var vouchers = (await ListAsync(v => currentIds.Contains(v.AssetAssignmentId), cancellationToken))
            .ToLookup(v => v.AssetAssignmentId);

        return new UserCustodyResponse(
            user.UserId, user.Username, user.FullName, user.Email, user.RoleName, user.Status,
            assignments.Where(a => a.ReturnedAt == null).OrderBy(a => a.InventoryCode)
                .Select(a => new UserCustodyAsset(a.AssetId, a.InventoryCode, a.TypeName, a.ManufacturerName, a.ModelName,
                    a.SerialNumber, a.StatusName, a.LocationName, a.AssetAssignmentId, a.AssignmentTypeName, a.AssignedAt,
                    vouchers[a.AssetAssignmentId].OrderByDescending(v => v.GeneratedAt).ToList()))
                .ToList(),
            assignments.Where(a => a.ReturnedAt != null).OrderByDescending(a => a.ReturnedAt)
                .Select(a => new UserCustodyPastAssignment(a.AssetId, a.InventoryCode, a.ModelName, a.AssignedAt, a.ReturnedAt!.Value))
                .ToList());
    }

    /// <summary>"Generar vale" para una asignación activa que no tiene vale vigente (anteriores a los vales).</summary>
    public async Task<CustodyVoucherResponse> IssueForAssignmentAsync(
        IssueCustodyVoucherCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var id = await _transactions.RunAsync(async () =>
        {
            // Regla 19: el activo es siempre el primer lock.
            await AssetRowLock.LockForCheckAsync(_context, command.AssetId, cancellationToken);
            var assignment = await EnsureAssignmentOfAssetAsync(command.AssetId, command.AssetAssignmentId, cancellationToken);
            if (assignment.ReturnedAt is not null)
            {
                throw new BusinessRuleViolationException("La asignación ya fue devuelta; no se le genera vale.");
            }

            var hasCurrent = await _context.CustodyVouchers.AnyAsync(
                v => v.AssetAssignmentId == command.AssetAssignmentId
                     && (v.Status == CustodyVoucherStatusCodes.Pendiente || v.Status == CustodyVoucherStatusCodes.Firmado),
                cancellationToken);
            if (hasCurrent)
            {
                throw new BusinessRuleViolationException("La asignación ya tiene un vale vigente.");
            }

            var voucher = await CustodyVoucherIssuer.IssueAsync(
                _context, _auditLog, command.AssetAssignmentId, CustodyVoucherReasonCodes.Asignacion,
                _currentUser.UserId, cancellationToken);

            if (_notifier is not null)
                await _notifier.AddVoucherPendingAsync(voucher.CustodyVoucherId, _currentUser.UserId, cancellationToken);

            return voucher.CustodyVoucherId;
        }, cancellationToken);

        return await OneAsync(id, cancellationToken);
    }

    public async Task<GeneratedFile> GetPdfAsync(GetCustodyVoucherPdfQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var v = await _context.CustodyVouchers.AsNoTracking()
            .Where(x => x.CustodyVoucherId == query.CustodyVoucherId)
            .Select(x => new { Voucher = x, x.AssetAssignment.AssignedTo })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("El vale solicitado no existe.");

        if (v.AssignedTo != _currentUser.UserId && !await HasPermissionAsync(ViewPermission, cancellationToken))
        {
            throw new ForbiddenAccessException("No tienes permiso para ver este vale.");
        }

        var fileName = $"vale-resguardo-{v.Voucher.CustodyVoucherId}.pdf";
        if (v.Voucher.DocumentId is { } documentId)
        {
            var doc = await _context.Documents.AsNoTracking().IgnoreQueryFilters()
                .FirstAsync(d => d.DocumentId == documentId, cancellationToken);
            await using var stream = await _fileStorage.OpenReadAsync(doc.StorageKey, cancellationToken);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            return new GeneratedFile(ms.ToArray(), doc.MimeType,
                doc.MimeType == GeneratedFile.Pdf ? fileName : $"vale-resguardo-{v.Voucher.CustodyVoucherId}{Path.GetExtension(doc.StorageKey)}");
        }

        // Sin firma: se genera desde el contenido congelado, con línea para firmar a mano.
        var pdf = CustodyVoucherPdf.Render(CustodyVoucherIssuer.ReadContent(v.Voucher), v.Voucher.CustodyVoucherId, null, null, null, null);
        return new GeneratedFile(pdf, GeneratedFile.Pdf, fileName);
    }

    public async Task<CustodyVoucherResponse> SignAsync(SignCustodyVoucherCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        CustodyVoucherSignature.Validate(command.SignaturePngBase64, out var signaturePng);

        await _transactions.RunAsync(async () =>
        {
            var (voucher, assignedTo) = await LoadPendingAsync(command.CustodyVoucherId, command.ExpectedVersion, allowAssignee: true, cancellationToken);
            var ownAccount = assignedTo == _currentUser.UserId;
            var channel = ownAccount ? CustodyVoucherSignChannels.CuentaPropia : CustodyVoucherSignChannels.Presencial;
            long? witness = ownAccount ? null : _currentUser.UserId;
            var witnessName = witness is null ? null : await UserNameAsync(witness.Value, cancellationToken);
            var signedAt = DateTime.UtcNow;

            var pdf = CustodyVoucherPdf.Render(
                CustodyVoucherIssuer.ReadContent(voucher), voucher.CustodyVoucherId, signaturePng, channel, witnessName, signedAt);
            await SaveSignedAsync(voucher, pdf, DocumentFileTypes.Pdf, $"vale-resguardo-{voucher.CustodyVoucherId}.pdf",
                CustodyVoucherSignMethods.Digital, channel, witness, signedAt, cancellationToken);
        }, cancellationToken);

        return await OneAsync(command.CustodyVoucherId, cancellationToken);
    }

    public async Task<CustodyVoucherResponse> UploadScanAsync(UploadCustodyVoucherScanCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        if (!await HasPermissionAsync(ManagePermission, cancellationToken))
        {
            throw new ForbiddenAccessException("No tienes permiso para subir vales firmados.");
        }

        var fileType = DocumentFileTypes.Detect(command.File)
            ?? throw new BusinessRuleViolationException(
                $"Tipo de archivo no permitido. Formatos aceptados: {DocumentFileTypes.AcceptedFormatsDescription}.");

        byte[] bytes;
        await using (var s = command.File.OpenReadStream())
        using (var ms = new MemoryStream())
        {
            await s.CopyToAsync(ms, cancellationToken);
            bytes = ms.ToArray();
        }

        await _transactions.RunAsync(async () =>
        {
            var (voucher, _) = await LoadPendingAsync(command.CustodyVoucherId, command.ExpectedVersion, allowAssignee: false, cancellationToken);
            await SaveSignedAsync(voucher, bytes, fileType, DocumentFileNames.Sanitize(command.File.FileName, fileType.Extension),
                CustodyVoucherSignMethods.Fisico, null, _currentUser.UserId, DateTime.UtcNow, cancellationToken);
        }, cancellationToken);

        return await OneAsync(command.CustodyVoucherId, cancellationToken);
    }

    /// <summary>Permiso → versión (409) → estado PENDIENTE (400), en ese orden.</summary>
    private async Task<(CustodyVoucher Voucher, long AssignedTo)> LoadPendingAsync(
        long voucherId, int expectedVersion, bool allowAssignee, CancellationToken ct)
    {
        var voucher = await _context.CustodyVouchers.Include(v => v.AssetAssignment)
            .FirstOrDefaultAsync(v => v.CustodyVoucherId == voucherId, ct)
            ?? throw new KeyNotFoundException("El vale solicitado no existe.");
        var assignedTo = voucher.AssetAssignment.AssignedTo;

        var isAssignee = allowAssignee && assignedTo == _currentUser.UserId;
        if (!isAssignee && !await HasPermissionAsync(ManagePermission, ct))
        {
            throw new ForbiddenAccessException("No tienes permiso para firmar este vale.");
        }

        if (voucher.Version != expectedVersion)
        {
            throw new DbUpdateConcurrencyException("El vale fue modificado por otro usuario mientras tanto.");
        }

        _context.Entry(voucher).Property(v => v.Version).OriginalValue = expectedVersion;

        if (voucher.Status != CustodyVoucherStatusCodes.Pendiente)
        {
            throw new BusinessRuleViolationException(
                $"Solo se firma un vale pendiente (estado actual: {voucher.Status}). Un vale firmado no se modifica.");
        }

        return (voucher, assignedTo);
    }

    private async Task SaveSignedAsync(
        CustodyVoucher voucher, byte[] bytes, DocumentFileType fileType, string fileName,
        string method, string? channel, long? witness, DateTime signedAt, CancellationToken ct)
    {
        string storageKey;
        using (var ms = new MemoryStream(bytes))
        {
            storageKey = await _fileStorage.SaveAsync(ms, fileType.Extension, ct);
        }

        // El archivo ya está fuera de la BD: si la transacción no se confirma, se borra.
        _hooks.OnRollback(() => _fileStorage.DeleteAsync(storageKey, CancellationToken.None));

        var now = DateTime.UtcNow;
        var document = new Document
        {
            OwnerType = DocumentOwnerTypes.CustodyVoucher,
            OwnerId = voucher.CustodyVoucherId,
            FileName = fileName,
            StorageKey = storageKey,
            MimeType = fileType.MimeType,
            SizeBytes = bytes.Length,
            Description = "Vale de resguardo firmado",
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _currentUser.UserId,
            Version = 1,
        };
        _context.Documents.Add(document);
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch
        {
            await _fileStorage.DeleteAsync(storageKey, CancellationToken.None);
            throw;
        }

        await _auditLog.LogAsync("documents", document.DocumentId, "INSERT", null, new
        {
            document.OwnerType, document.OwnerId, document.FileName, document.StorageKey, document.MimeType, document.SizeBytes,
        }, ct);

        var before = CustodyVoucherIssuer.Snapshot(voucher);
        voucher.Status = CustodyVoucherStatusCodes.Firmado;
        voucher.SignMethod = method;
        voucher.SignChannel = channel;
        voucher.WitnessedBy = witness;
        voucher.SignedAt = signedAt;
        voucher.DocumentId = document.DocumentId;
        voucher.FileSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        voucher.UpdatedAt = now;
        voucher.UpdatedBy = _currentUser.UserId;
        await _context.SaveChangesAsync(ct);
        await _context.Entry(voucher).ReloadAsync(ct); // touch_version subió la versión

        await _auditLog.LogAsync("custody_vouchers", voucher.CustodyVoucherId, "UPDATE", before, CustodyVoucherIssuer.Snapshot(voucher), ct);

        if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.VoucherSigned,
                new NotificationContext(_currentUser.UserId, VoucherId: voucher.CustodyVoucherId),
                "Vale de resguardo firmado",
                "El vale de resguardo quedó firmado.",
                $"/assets/{voucher.AssetAssignment.AssetId}",
                ct);
    }

    private async Task<AssetAssignment> EnsureAssignmentOfAssetAsync(long assetId, long assignmentId, CancellationToken ct)
        => await _context.AssetAssignments.AsNoTracking()
               .FirstOrDefaultAsync(a => a.AssetAssignmentId == assignmentId && a.AssetId == assetId && !a.Asset.IsDeleted, ct)
           ?? throw new KeyNotFoundException("La asignación solicitada no existe en este activo.");

    private Task<bool> HasPermissionAsync(string permission, CancellationToken ct)
        => _currentUser.RoleCode is { } role
            ? _permissions.UserHasPermissionAsync(_currentUser.UserId, role, permission, ct)
            : Task.FromResult(false);

    private Task<string> UserNameAsync(long userId, CancellationToken ct)
        => _context.AppUsers.AsNoTracking().Where(u => u.UserId == userId)
            .Select(u => u.FirstName + " " + u.LastName).FirstAsync(ct);

    private async Task<CustodyVoucherResponse> OneAsync(long voucherId, CancellationToken ct)
        => (await ListAsync(v => v.CustodyVoucherId == voucherId, ct)).Single();

    private async Task<List<CustodyVoucherResponse>> ListAsync(
        System.Linq.Expressions.Expression<Func<CustodyVoucher, bool>> filter, CancellationToken ct)
    {
        var rows = await _context.CustodyVouchers.AsNoTracking()
            .Where(filter)
            .OrderBy(v => v.CustodyVoucherId)
            .Select(v => new
            {
                Voucher = v,
                v.AssetAssignment.AssetId,
                v.AssetAssignment.Asset.InventoryCode,
                WitnessedByName = v.WitnessedByNavigation != null
                    ? v.WitnessedByNavigation.FirstName + " " + v.WitnessedByNavigation.LastName : null,
            })
            .ToListAsync(ct);

        return rows.Select(r => new CustodyVoucherResponse(
            r.Voucher.CustodyVoucherId, r.Voucher.AssetAssignmentId, r.AssetId, r.InventoryCode, r.Voucher.Reason,
            r.Voucher.Status, r.Voucher.GeneratedAt, r.Voucher.SignMethod, r.Voucher.SignChannel, r.WitnessedByName,
            r.Voucher.SignedAt, r.Voucher.FileSha256, r.Voucher.ClosedAt,
            CustodyVoucherIssuer.ReadContent(r.Voucher).Changes.Count, r.Voucher.Version)).ToList();
    }
}
