using Microsoft.EntityFrameworkCore;
using QRCoder;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Pdf;
using TecnmInventario.Api.Common.Persistence;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.CustodyVouchers;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Locations;
using TecnmInventario.Api.Modules.Maintenance;
using Unit = QuestPDF.Infrastructure.Unit;

namespace TecnmInventario.Api.Modules.Assets;

public sealed class AssetsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IAssetStatusChanger _statusChanger;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public AssetsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IAssetStatusChanger statusChanger,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _statusChanger = statusChanger;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    // Tickets recientes por equipo en la tarjeta; el resto está en "Tickets".
    private const int TicketsPerAsset = 5;

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();


    public async Task<CreateAssetAssignmentResponse> CreateAssetAssignmentAsync(
        CreateAssetAssignmentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(
                a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken);

        if (asset is null)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        // Concurrencia optimista: la versión que el cliente vio debe
        // coincidir con la actual ANTES de abrir la transacción; así un
        // 409 no deja filas parciales ni transacción abierta.
        if (asset.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El activo fue modificado por otro usuario mientras tanto.");
        }

        // Máquina de estados: solo un activo DISPONIBLE puede asignarse.
        if (asset.AssetStatus.Code != AssetStatusCodes.Disponible)
        {
            throw new BusinessRuleViolationException(
                $"Solo se puede asignar un activo {AssetStatusCodes.Disponible}. " +
                $"Estado actual: {asset.AssetStatus.Code}.");
        }

        var hasActiveAssignment = await _context.AssetAssignments
            .AnyAsync(
                a => a.AssetId == command.AssetId && a.ReturnedAt == null,
                cancellationToken);

        if (hasActiveAssignment)
        {
            throw new BusinessRuleViolationException(
                "El activo ya tiene una asignación activa. Debe devolverse antes de asignarlo.");
        }

        var now = DateTime.UtcNow;

        var assignment = new AssetAssignment
        {
            AssetId = asset.AssetId,
            AssignedTo = command.AssignedTo,
            AssignmentTypeId = command.AssignmentTypeId,
            LocationId = command.LocationId,
            AssignedAt = command.AssignedAt ?? now,
            Notes = command.Notes,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _currentUser.UserId,
            Version = 1
        };

        // Transacción explícita: la asignación, el paso del activo a ASIGNADO
        // y el rastro en audit_log son atómicos (todo o nada).
        // IAssetStatusChanger exige una transacción activa del llamador y él
        // mismo registra el cambio de estado en audit_log.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        _context.AssetAssignments.Add(assignment);

        await _statusChanger.ChangeAsync(
            asset, AssetStatusCodes.Asignado, "Asignación de resguardo", cancellationToken);

        await _auditLog.LogAsync(
            tableName: "asset_assignments",
            recordId: assignment.AssetAssignmentId,
            action: "INSERT",
            oldData: null,
            newData: new
            {
                assignment.AssetId,
                assignment.AssignedTo,
                assignment.AssignmentTypeId,
                assignment.LocationId,
                assignment.AssignedAt,
            },
            cancellationToken);

        // Toda asignación nace con su vale de resguardo pendiente de firma.
        var voucher = await CustodyVoucherIssuer.IssueAsync(
            _context, _auditLog, assignment.AssetAssignmentId, CustodyVoucherReasonCodes.Asignacion,
            _currentUser.UserId, cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.AssetAssigned,
            new NotificationContext(_currentUser.UserId, AssetId: assignment.AssetId),
            "Se te asignó un equipo",
            asset.InventoryCode,
            $"/assets/{asset.AssetId}",
            cancellationToken,
            ownTransaction: true);
        if (_notifier is not null)
            await _notifier.AddVoucherPendingAsync(voucher.CustodyVoucherId, _currentUser.UserId, cancellationToken, ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        // El vale es de la misma persona: un solo toque lleva el total de los dos avisos.
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        // El trigger touch_version subió version en la BD: releer con
        // AsNoTracking para devolver la versión nueva (el contexto
        // trackeado conserva la de carga).
        var assetVersion = await _context.Assets
            .AsNoTracking()
            .Where(a => a.AssetId == asset.AssetId)
            .Select(a => a.Version)
            .FirstAsync(cancellationToken);

        return new CreateAssetAssignmentResponse(
            assignment.AssetAssignmentId,
            assignment.AssetId,
            assignment.AssignedTo,
            assignment.AssignedAt,
            assetVersion);

    }


    public async Task<EndAssetAssignmentResponse> EndAssetAssignmentAsync(
        EndAssetAssignmentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var assignment = await _context.AssetAssignments
            .FirstOrDefaultAsync(
                a => a.AssetAssignmentId == command.AssetAssignmentId &&
                     a.AssetId == command.AssetId,
                cancellationToken);

        if (assignment is null)
        {
            throw new KeyNotFoundException("La asignación solicitada no existe.");
        }

        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(
                a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken);

        if (asset is null)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        // Transacción explícita: la devolución, la posible liberación del
        // activo y el rastro en audit_log son atómicos (todo o nada).
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // El activo es SIEMPRE el primer lock, antes de actualizar la
        // asignación y antes de contar incidentes abiertos.
        var lockedAsset = await AssetRowLock.LockAsync(_context, asset.AssetId, cancellationToken);
        await _context.Entry(asset).ReloadAsync(cancellationToken);

        // La versión que el cliente vio debe coincidir con la fresca. Se
        // compara tras el lock (no se sobrescribe el token sin comparar).
        // Va antes que "ya fue devuelta" para que un reintento con versión
        // vieja sea 409 (conflicto), no un falso 400 de negocio.
        if (asset.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El activo fue modificado por otro usuario mientras tanto.");
        }

        if (assignment.ReturnedAt is not null)
        {
            throw new BusinessRuleViolationException("La asignación ya fue devuelta.");
        }

        assignment.ReturnedAt = DateTime.UtcNow;
        assignment.UpdatedAt = DateTime.UtcNow;
        assignment.UpdatedBy = _currentUser.UserId;

        await _context.SaveChangesAsync(cancellationToken);

        // Devolver cierra el vale firmado o cancela el pendiente: el próximo resguardante firma otro.
        await CustodyVoucherIssuer.CloseCurrentAsync(
            _context, _auditLog, assignment.AssetAssignmentId, _currentUser.UserId, cancellationToken);

        // Solo un activo ASIGNADO sin incidentes abiertos vuelve a DISPONIBLE.
        // En cualquier otro estado (CON_FALLA, EN_MANTENIMIENTO, DADO_DE_BAJA)
        // conserva su estado. Se evalúa con el estado ya bloqueado.
        if (lockedAsset.AssetStatusCode == AssetStatusCodes.Asignado)
        {
            var openCodes = IncidentStatusCodes.Open.ToArray();
            var hasOpenIncidents = await _context.Incidents.AnyAsync(
                i => i.AssetId == asset.AssetId && openCodes.Contains(i.IncidentStatus.Code),
                cancellationToken);

            if (!hasOpenIncidents)
            {
                await _statusChanger.ChangeAsync(
                    asset, AssetStatusCodes.Disponible, "Devolución de asignación", cancellationToken);
            }
        }

        await _auditLog.LogAsync(
            tableName: "asset_assignments",
            recordId: assignment.AssetAssignmentId,
            action: "UPDATE",
            oldData: new { ReturnedAt = (DateTime?)null },
            newData: new { assignment.ReturnedAt },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.AssetReturned,
            new NotificationContext(_currentUser.UserId, AssetId: asset.AssetId),
            "Equipo devuelto",
            asset.InventoryCode,
            $"/assets/{asset.AssetId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        // El trigger touch_version subió version en la BD: releer con
        // AsNoTracking para devolver la versión nueva (el contexto
        // trackeado conserva la de carga).
        var assetVersion = await _context.Assets
            .AsNoTracking()
            .Where(a => a.AssetId == asset.AssetId)
            .Select(a => a.Version)
            .FirstAsync(cancellationToken);

        return new EndAssetAssignmentResponse(
            assignment.AssetAssignmentId,
            assignment.ReturnedAt.Value,
            assetVersion);

    }


    public async Task<IReadOnlyList<GetAssetAssignmentsResponse>> GetAssetAssignmentsAsync(
        GetAssetAssignmentsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // A6: el historial se devuelve aunque el activo esté borrado lógicamente.
        var assetExists = await _context.Assets
            .IgnoreQueryFilters(["SoftDelete"])
            .AnyAsync(a => a.AssetId == query.AssetId, cancellationToken);

        if (!assetExists)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        // D3: el historial de asignaciones es inmutable; la ubicación borrada
        // lógicamente debe seguir apareciendo con su nombre original.
        // IgnoreQueryFilters aplica a toda la query, incluidas las navegaciones.
        // Sin paginar a propósito: el historial de un activo es corto; las últimas 50 alcanzan.
        return await _context.AssetAssignments
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(a => a.AssetId == query.AssetId)
            .OrderByDescending(a => a.AssignedAt)
            .Take(50)
            .Select(a => new GetAssetAssignmentsResponse(
                a.AssetAssignmentId,
                a.AssignedTo,
                a.AssignedToNavigation.Username,
                a.AssignmentTypeId,
                a.AssignmentType.Code,
                a.AssignmentType.Name,
                a.LocationId,
                a.Location != null ? a.Location.Name : null,
                a.AssignedAt,
                a.ReturnedAt,
                a.ReturnedAt == null,
                a.Notes))
            .ToListAsync(cancellationToken);

    }


    public async Task<CreateAssetResponse> CreateAssetAsync(
        CreateAssetCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CreateAssetResponse>(async () =>
        {
            var assetType = await _context.AssetTypes
                .FirstAsync(t => t.AssetTypeId == command.AssetTypeId && !t.IsDeleted, cancellationToken);

            var initialStatus = await _context.AssetStatuses
                .FirstAsync(s => s.Code == AssetStatusCodes.Disponible && !s.IsDeleted, cancellationToken);

            // 3FN: tipo y fabricante los define el modelo; sin modelo, el "Genérico" de (fabricante, tipo).
            var model = await AssetModelResolver.ResolveAsync(_context, _auditLog,
                assetType.AssetTypeId, command.ManufacturerId, command.ModelId, _currentUser.UserId, cancellationToken);

            var now = DateTime.UtcNow;

            var asset = new Asset
            {
                InventoryCode = command.InventoryCode,
                AssetStatusId = initialStatus.AssetStatusId,
                ModelId = model.ModelId,
                CurrentLocationId = command.CurrentLocationId,
                SerialNumber = command.SerialNumber,
                Hostname = command.Hostname,
                Notes = command.Notes,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                IsDeleted = false,
                Version = 1
            };

            _context.Assets.Add(asset);
            await _context.SaveChangesAsync(cancellationToken);

            // El INSERT se audita después del SaveChanges para tener el id
            // generado por la base de datos.
            await _auditLog.LogAsync(
                tableName: "assets",
                recordId: asset.AssetId,
                action: "INSERT",
                oldData: null,
                newData: new
                {
                    asset.InventoryCode,
                    assetType.AssetTypeId,
                    asset.AssetStatusId,
                    model.ManufacturerId,
                    asset.ModelId,
                    asset.CurrentLocationId,
                    asset.SerialNumber,
                    asset.Hostname,
                    asset.Notes,
                    asset.Version
                },
                cancellationToken);

            return new CreateAssetResponse(asset.AssetId, asset.InventoryCode, assetType.Code, initialStatus.Code);

        }, cancellationToken);
    }


    public async Task<GetAssetByIdResponse> GetAssetByIdAsync(
        GetAssetByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // D5: el nombre de Manufacturer/Model es un dato real del activo y se
        // muestra aunque el fabricante o el modelo estén borrados lógicamente.
        // IgnoreQueryFilters quita el filtro "SoftDelete" de TODA la consulta
        // (D2), incluido el del propio Asset, por eso el Where explícito.
        var asset = await _context.Assets
            .IgnoreQueryFilters(["SoftDelete"])
            .Include(a => a.AssetStatus)
            .Include(a => a.Model).ThenInclude(m => m.AssetType)
            .Include(a => a.Model).ThenInclude(m => m.Manufacturer)
            .FirstOrDefaultAsync(a => a.AssetId == query.AssetId && !a.IsDeleted, cancellationToken);

        if (asset is null)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        return new GetAssetByIdResponse(
            asset.AssetId,
            asset.InventoryCode,
            asset.Model.AssetType.Code,
            asset.AssetStatus.Code,
            asset.Model.Manufacturer?.Name,
            asset.Model.ModelName,
            asset.CurrentLocationId,
            asset.SerialNumber,
            asset.Hostname,
            asset.Notes,
            asset.Version);

    }


    public async Task<GeneratedFile> GetAssetLabelsAsync(
        GetAssetLabelsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var ids = query.AssetIds.Distinct().ToList();
        var assets = await _context.Assets.AsNoTracking()
            .Where(a => ids.Contains(a.AssetId) && !a.IsDeleted)
            .OrderBy(a => a.InventoryCode)
            .Select(a => new { a.InventoryCode, Type = a.Model.AssetType.Name, a.SerialNumber })
            .ToListAsync(cancellationToken);

        if (assets.Count == 0)
        {
            throw new KeyNotFoundException("Ninguno de los activos elegidos existe.");
        }

        using var generator = new QRCodeGenerator();
        var labels = assets.Select(a =>
        {
            using var data = generator.CreateQrCode(a.InventoryCode, QRCodeGenerator.ECCLevel.M);
            return (a.InventoryCode, a.Type, a.SerialNumber, Qr: new PngByteQRCode(data).GetGraphic(10));
        }).ToList();

        var pdf = QuestPDF.Fluent.Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.MarginVertical(1.27f, Unit.Centimetre);
            page.MarginHorizontal(0.48f, Unit.Centimetre);
            page.Content().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn();
                    c.ConstantColumn(0.32f, Unit.Centimetre);
                    c.RelativeColumn();
                    c.ConstantColumn(0.32f, Unit.Centimetre);
                    c.RelativeColumn();
                });

                for (var i = 0; i < labels.Count; i++)
                {
                    var l = labels[i];
                    table.Cell().Height(2.54f, Unit.Centimetre).Padding(4).Row(row =>
                    {
                        row.ConstantItem(1.9f, Unit.Centimetre).AlignMiddle().Image(l.Qr);
                        row.RelativeItem().PaddingLeft(5).AlignMiddle().Column(col =>
                        {
                            col.Item().Text(PdfLayout.Institution).FontSize(5.5f).FontColor(Colors.Grey.Darken2);
                            col.Item().Text(l.InventoryCode).FontSize(10).Bold().FontColor(PdfLayout.Navy);
                            col.Item().Text(l.Type).FontSize(7);
                            if (!string.IsNullOrWhiteSpace(l.SerialNumber))
                                col.Item().Text($"S/N {l.SerialNumber}").FontSize(6).FontColor(Colors.Grey.Darken2);
                        });
                    });
                    // Separadores entre columnas (formato de hoja de etiquetas).
                    if (i % 3 != 2) table.Cell();
                }
            });
        })).GeneratePdf();

        return new GeneratedFile(pdf, GeneratedFile.Pdf, $"etiquetas-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf");

    }


    public async Task<PagedResult<GetAssetsResponse>> GetAssetsAsync(
        GetAssetsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var assets = _context.Assets.AsNoTracking().Where(a => !a.IsDeleted);

        var statusCode = string.IsNullOrWhiteSpace(query.StatusCode) ? null : query.StatusCode.Trim().ToUpperInvariant();
        if (statusCode is not null)
            assets = assets.Where(a => a.AssetStatus.Code == statusCode);
        else if (!query.IncludeDisposed)
            assets = assets.Where(a => a.AssetStatus.Code != AssetStatusCodes.DadoDeBaja);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            assets = assets.Where(a =>
                a.InventoryCode.ToLower().Contains(term)
                || (a.SerialNumber != null && a.SerialNumber.ToLower().Contains(term))
                || (a.Hostname != null && a.Hostname.ToLower().Contains(term))
                // Serie de un componente instalado (RAM, disco…): encuentra el equipo que lo lleva.
                || a.AssetComponents.Any(c => c.RemovedAt == null && c.SerialNumber != null
                                              && c.SerialNumber.ToLower().Contains(term)));
        }

        if (query.AssetTypeId.HasValue)
        {
            var typeId = query.AssetTypeId.Value;
            assets = assets.Where(a => a.Model.AssetTypeId == typeId);
        }

        if (query.ManufacturerId.HasValue)
        {
            var manufacturerId = query.ManufacturerId.Value;
            assets = assets.Where(a => a.Model.ManufacturerId == manufacturerId);
        }

        if (query.LocationId.HasValue)
        {
            var locationIds = await LocationTree.DescendantsAndSelfAsync(_context, query.LocationId.Value, cancellationToken);
            assets = assets.Where(a => a.CurrentLocationId != null && locationIds.Contains(a.CurrentLocationId.Value));
        }

        var totalCount = await assets.CountAsync(cancellationToken);

        var items = await assets
            .OrderBy(a => a.InventoryCode)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(a => new GetAssetsResponse(
                a.AssetId,
                a.InventoryCode,
                a.SerialNumber,
                a.Hostname,
                a.Version,
                a.Model.AssetType.Name,
                a.AssetStatus.Code,
                a.AssetStatus.Name,
                a.CurrentLocationId,
                a.CurrentLocation != null ? a.CurrentLocation.Name : null,
                a.Model.Manufacturer != null ? a.Model.Manufacturer.Name : null,
                a.Model.ModelName))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetAssetsResponse>(items, query.PageNumber, query.PageSize, totalCount);

    }


    public async Task<IReadOnlyList<MyAssetResponse>> GetMyAssetsAsync(
        GetMyAssetsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new ForbiddenAccessException("Sesión no válida.");

        var assets = await _context.AssetAssignments.AsNoTracking()
            .Where(a => a.AssignedTo == userId && a.ReturnedAt == null && !a.Asset.IsDeleted)
            .OrderBy(a => a.Asset.InventoryCode)
            .Select(a => new
            {
                a.AssetId,
                a.Asset.InventoryCode,
                TypeName = a.Asset.Model.AssetType.Name,
                ManufacturerName = a.Asset.Model.Manufacturer != null ? a.Asset.Model.Manufacturer.Name : null,
                ModelName = a.Asset.Model.ModelName,
                a.Asset.SerialNumber,
                StatusCode = a.Asset.AssetStatus.Code,
                StatusName = a.Asset.AssetStatus.Name,
                LocationName = a.Asset.CurrentLocation != null ? a.Asset.CurrentLocation.Name : null,
                AssignmentTypeName = a.AssignmentType.Name,
                a.AssignedAt,
            })
            .ToListAsync(cancellationToken);

        var ids = assets.Select(a => a.AssetId).ToList();
        var tickets = await _context.Tickets.AsNoTracking()
            .Where(t => t.RequesterId == userId && t.AssetId != null && ids.Contains(t.AssetId.Value))
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new { AssetId = t.AssetId!.Value, t.TicketId, t.Title, t.Status, t.CreatedAt })
            .ToListAsync(cancellationToken);
        var byAsset = tickets.GroupBy(t => t.AssetId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyList<MyAssetTicket>)g.Take(TicketsPerAsset).Select(t => new MyAssetTicket(t.TicketId, t.Title, t.Status, t.CreatedAt)).ToList());

        return assets.Select(a => new MyAssetResponse(a.AssetId, a.InventoryCode, a.TypeName, a.ManufacturerName, a.ModelName,
                a.SerialNumber, a.StatusCode, a.StatusName, a.LocationName, a.AssignmentTypeName, a.AssignedAt,
                byAsset.GetValueOrDefault(a.AssetId, [])))
            .ToList();

    }


    public async Task<CreateAssetMovementResponse> CreateAssetMovementAsync(
        CreateAssetMovementCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(
                a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken);

        if (asset is null)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        // Concurrencia optimista: la versión que el cliente vio debe
        // coincidir con la actual ANTES de abrir la transacción; así un
        // 409 no deja filas parciales ni transacción abierta.
        if (asset.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El activo fue modificado por otro usuario mientras tanto.");
        }

        // Máquina de estados: solo DISPONIBLE o ASIGNADO pueden reubicarse.
        // Mover no cambia el estado del activo (no se usa AssetStatusTransitions).
        if (asset.AssetStatus.Code is not (AssetStatusCodes.Disponible or AssetStatusCodes.Asignado))
        {
            throw new BusinessRuleViolationException(
                $"No se puede mover un activo en estado {asset.AssetStatus.Code}. " +
                $"Solo {AssetStatusCodes.Disponible} o {AssetStatusCodes.Asignado} pueden reubicarse.");
        }

        if (asset.CurrentLocationId == command.ToLocationId)
        {
            throw new BusinessRuleViolationException(
                "El destino coincide con la ubicación actual del activo.");
        }

        var movedBy = _currentUser.UserId
            ?? throw new ForbiddenAccessException("Se requiere usuario autenticado.");

        var now = DateTime.UtcNow;
        var previousLocationId = asset.CurrentLocationId;

        // El movimiento es el historial: registra origen (ubicación actual
        // desnormalizada) y destino, y actualiza la ubicación del activo.
        var movement = new AssetMovement
        {
            AssetId = asset.AssetId,
            FromLocationId = previousLocationId,
            ToLocationId = command.ToLocationId,
            MovementReasonId = command.MovementReasonId,
            MovedBy = movedBy,
            MovedAt = command.MovedAt ?? now,
            Notes = command.Notes,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _currentUser.UserId,
            Version = 1
        };

        asset.CurrentLocationId = command.ToLocationId;
        asset.UpdatedAt = now;
        asset.UpdatedBy = _currentUser.UserId;

        // Transacción explícita: el movimiento, el cambio de ubicación del
        // activo y el rastro en audit_log son atómicos (todo o nada).
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        _context.AssetMovements.Add(movement);
        await _context.SaveChangesAsync(cancellationToken);

        // action debe ser INSERT/UPDATE/DELETE (CHECK de audit_log);
        // el detalle va en new_data.
        await _auditLog.LogAsync(
            tableName: "asset_movements",
            recordId: movement.AssetMovementId,
            action: "INSERT",
            oldData: null,
            newData: new
            {
                movement.AssetId,
                FromLocationId = previousLocationId,
                movement.ToLocationId,
                movement.MovementReasonId,
                movement.MovedAt,
            },
            cancellationToken);

        await _auditLog.LogAsync(
            tableName: "assets",
            recordId: asset.AssetId,
            action: "UPDATE",
            oldData: new { LocationId = previousLocationId },
            newData: new { LocationId = command.ToLocationId },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        // El trigger touch_version subió version en la BD: releer con
        // AsNoTracking para devolver la versión nueva (el contexto
        // trackeado conserva la de carga).
        var assetVersion = await _context.Assets
            .AsNoTracking()
            .Where(a => a.AssetId == asset.AssetId)
            .Select(a => a.Version)
            .FirstAsync(cancellationToken);

        return new CreateAssetMovementResponse(
            movement.AssetMovementId,
            movement.AssetId,
            movement.FromLocationId,
            movement.ToLocationId,
            movement.MovedAt,
            assetVersion);

    }


    public async Task<PagedResult<GetAssetMovementsResponse>> GetAssetMovementsAsync(
        GetAssetMovementsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // A6: el historial se devuelve aunque el activo esté borrado lógicamente;
        // el filtro global de Asset se omite intencionalmente aquí.
        var assetExists = await _context.Assets
            .IgnoreQueryFilters(["SoftDelete"])
            .AnyAsync(a => a.AssetId == query.AssetId, cancellationToken);

        if (!assetExists)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        var baseQuery = _context.AssetMovements
            .Where(m => m.AssetId == query.AssetId)
            .OrderByDescending(m => m.MovedAt)
            .ThenByDescending(m => m.AssetMovementId);

        var totalCount = await baseQuery.CountAsync(cancellationToken);

        // D3: el historial de movimientos es inmutable; las ubicaciones borradas
        // lógicamente deben seguir apareciendo con su nombre original.
        // IgnoreQueryFilters aplica a toda la query, incluidas las navegaciones.
        var items = await baseQuery
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => m.AssetId == query.AssetId)
            .OrderByDescending(m => m.MovedAt)
            .ThenByDescending(m => m.AssetMovementId)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(m => new GetAssetMovementsResponse(
                m.AssetMovementId,
                m.FromLocationId,
                m.FromLocation != null ? m.FromLocation.Name : null,
                m.ToLocationId,
                m.ToLocation.Name,
                m.MovementReasonId,
                m.MovementReason.Code,
                m.MovementReason.Name,
                m.MovedBy,
                m.MovedByNavigation.Username,
                m.MovedAt,
                m.Notes))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetAssetMovementsResponse>(
            items, query.PageNumber, query.PageSize, totalCount);

    }


    public async Task<UpdateAssetStatusResponse> UpdateAssetStatusAsync(
        UpdateAssetStatusCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken);

        if (asset is null)
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        var newStatus = await _context.AssetStatuses
            .FirstAsync(s => s.Code == command.NewStatusCode && !s.IsDeleted, cancellationToken);

        // Transacción explícita: el cambio de estado y su registro en
        // audit_log deben ser atómicos (todo o nada). Sin esto, si el
        // INSERT en audit_log falla por cualquier razón, el UPDATE del
        // activo ya quedaría confirmado en la BD sin dejar rastro de
        // auditoría -- justo lo que esto existe para evitar.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // El activo es SIEMPRE el primer lock. La comprobación de incidentes
        // abiertos se hace DESPUÉS del lock: antes se hacía fuera de la
        // transacción y una alta concurrente de incidente podía colarse.
        var lockedAsset = await AssetRowLock.LockAsync(_context, asset.AssetId, cancellationToken);
        await _context.Entry(asset).ReloadAsync(cancellationToken);

        // Concurrencia optimista contra la versión fresca, tras el lock.
        if (asset.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El activo fue modificado por otro usuario mientras tanto.");
        }

        // M.3 (I3): con un mantenimiento EN_CURSO el activo no puede salir de
        // EN_MANTENIMIENTO hacia DISPONIBLE/ASIGNADO por aquí; hay que cerrar o
        // cancelar el mantenimiento. Va DESPUÉS del lock (regla 19). Sin registro
        // EN_CURSO (EN_MANTENIMIENTO por un incidente o a mano) sigue permitido.
        var maintenanceInProgress = await _context.MaintenanceRecords.AnyAsync(
            m => m.AssetId == asset.AssetId && m.Status == MaintenanceStatusCodes.EnCurso && !m.IsDeleted,
            cancellationToken);

        if (maintenanceInProgress
            && lockedAsset.AssetStatusCode == AssetStatusCodes.EnMantenimiento
            && command.NewStatusCode is AssetStatusCodes.Disponible or AssetStatusCodes.Asignado)
        {
            throw new BusinessRuleViolationException(
                "El activo tiene un mantenimiento en curso. Ciérralo o cancélalo primero.");
        }

        // Un activo con incidentes abiertos no puede volver a circular. Sin esta
        // regla se podría pasar a DISPONIBLE/ASIGNADO por este endpoint (via
        // EN_MANTENIMIENTO) con una falla todavía sin resolver. DADO_DE_BAJA queda
        // exento: un equipo robado o irreparable debe poder darse de baja igual.
        if (command.NewStatusCode is AssetStatusCodes.Disponible or AssetStatusCodes.Asignado)
        {
            var openCodes = IncidentStatusCodes.Open.ToArray();
            var hasOpenIncidents = await _context.Incidents.AnyAsync(
                i => i.AssetId == asset.AssetId && openCodes.Contains(i.IncidentStatus.Code),
                cancellationToken);

            if (hasOpenIncidents)
            {
                throw new BusinessRuleViolationException(
                    "No se puede liberar el activo: tiene incidentes abiertos. Resuélvalos primero.");
            }
        }

        asset.AssetStatusId = newStatus.AssetStatusId;
        asset.UpdatedBy = _currentUser.UserId;

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(asset).ReloadAsync(cancellationToken);

        // action debe ser uno de los valores que acepta el CHECK constraint
        // de audit_log (INSERT/UPDATE/DELETE); el detalle real del cambio
        // (a qué estado, por qué) va en new_data, no en el nombre de la acción.
        await _auditLog.LogAsync(
            tableName: "assets",
            recordId: asset.AssetId,
            action: "UPDATE",
            oldData: new { Status = lockedAsset.AssetStatusCode },
            newData: new { Status = command.NewStatusCode, command.Reason },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new UpdateAssetStatusResponse(asset.AssetId, command.NewStatusCode, asset.Version);

    }


    public async Task<UpdateAssetResponse> UpdateAssetAsync(
        UpdateAssetCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<UpdateAssetResponse>(async () =>
        {
            // Asset no tiene query filter global (Lote 4): el filtro por IsDeleted
            // se hace explícito para no editar registros ya dados de baja lógica.
            var asset = await _context.Assets
                .Include(a => a.AssetStatus)
                .FirstOrDefaultAsync(
                    a => a.AssetId == command.AssetId && !a.IsDeleted,
                    cancellationToken);

            if (asset is null)
            {
                throw new KeyNotFoundException("El activo solicitado no existe.");
            }

            // Concurrencia optimista: la versión que vio el cliente debe coincidir
            // con la actual, incluso si los datos enviados son idénticos a los
            // almacenados. Se reutiliza el mecanismo ya mapeado a 409 en el
            // middleware (DbUpdateConcurrencyException), igual que en movimientos.
            if (asset.Version != command.ExpectedVersion)
            {
                throw new DbUpdateConcurrencyException(
                    "El activo fue modificado por otro usuario mientras tanto.");
            }

            if (asset.AssetStatus.Code == AssetStatusCodes.DadoDeBaja)
            {
                throw new BusinessRuleViolationException(
                    "El activo está dado de baja. Ese estado es terminal y el activo ya no puede editarse.");
            }

            var serialNumber = Normalize(command.SerialNumber);
            var hostname = Normalize(command.Hostname);

            // Un PUT idéntico no debe generar UPDATE, ni subir Version, ni dejar
            // fila en audit_log. Se compara el estado normalizado antes de mutar.
            // 3FN: el tipo no cambia aquí; fabricante/modelo se resuelven a un modelo de ese tipo.
            var typeId = await _context.Models.IgnoreQueryFilters()
                .Where(m => m.ModelId == asset.ModelId).Select(m => m.AssetTypeId).FirstAsync(cancellationToken);
            var model = await AssetModelResolver.ResolveAsync(_context, _auditLog,
                typeId, command.ManufacturerId, command.ModelId, _currentUser.UserId, cancellationToken);

            var current = (
                asset.ModelId,
                Normalize(asset.SerialNumber),
                Normalize(asset.Hostname),
                asset.Notes);
            var requested = (
                model.ModelId,
                serialNumber,
                hostname,
                command.Notes);

            if (current == requested)
            {
                return new UpdateAssetResponse(asset.AssetId, asset.Version);
            }

            // Snapshot "antes" ANTES de mutar la entidad.
            var before = new
            {
                asset.ModelId,
                asset.SerialNumber,
                asset.Hostname,
                asset.Notes,
                asset.Version
            };

            _context.Entry(asset).Property(a => a.Version).OriginalValue = command.ExpectedVersion;

            // La ubicación NO se edita aquí: solo cambia con asset_movements.
            asset.ModelId = model.ModelId;
            asset.SerialNumber = serialNumber;
            asset.Hostname = hostname;
            asset.Notes = command.Notes;
            asset.UpdatedBy = _currentUser.UserId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(asset).ReloadAsync(cancellationToken);

            // Después del ReloadAsync para que el snapshot lleve la Version real
            // que dejó el trigger touch_version.
            var after = new
            {
                asset.ModelId,
                asset.SerialNumber,
                asset.Hostname,
                asset.Notes,
                asset.Version
            };

            await _auditLog.LogAsync(
                tableName: "assets",
                recordId: asset.AssetId,
                action: "UPDATE",
                oldData: before,
                newData: after,
                cancellationToken);

            return new UpdateAssetResponse(asset.AssetId, asset.Version);

        }, cancellationToken);
    }

}
